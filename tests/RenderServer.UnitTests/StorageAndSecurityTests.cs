using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RenderServer.Application.Options;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Execution.Storage;
using RenderServer.Infrastructure.Security;
using RenderServer.Infrastructure.Storage;
using ZstdSharp;

namespace RenderServer.UnitTests;

public sealed class StorageAndSecurityTests : IDisposable
{
    private readonly string _tempDir;

    public StorageAndSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RenderServer_UnitTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task BlendFileValidator_AcceptsPlainGzipAndZstd_AndRejectsInvalid()
    {
        var payload = Encoding.ASCII.GetBytes("BLENDER-v503_dummy_payload_data");

        var plainPath = Path.Combine(_tempDir, "plain.blend");
        await File.WriteAllBytesAsync(plainPath, payload);
        Assert.True((await BlendFileValidator.ValidateBlendFileAsync(plainPath)).IsValid);

        var gzipPath = Path.Combine(_tempDir, "gzip.blend");
        await using (var fs = File.Create(gzipPath))
        await using (var gz = new GZipStream(fs, CompressionMode.Compress))
        {
            await gz.WriteAsync(payload);
        }
        Assert.True((await BlendFileValidator.ValidateBlendFileAsync(gzipPath)).IsValid);

        var zstdPath = Path.Combine(_tempDir, "zstd.blend");
        await using (var fs = File.Create(zstdPath))
        await using (var zs = new CompressionStream(fs))
        {
            await zs.WriteAsync(payload);
        }
        Assert.True((await BlendFileValidator.ValidateBlendFileAsync(zstdPath)).IsValid);

        var invalidPath = Path.Combine(_tempDir, "bad.blend");
        await File.WriteAllTextAsync(invalidPath, "NOT_A_BLEND_FILE");
        Assert.False((await BlendFileValidator.ValidateBlendFileAsync(invalidPath)).IsValid);
    }

    [Theory]
    [InlineData("../escape.blend")]
    [InlineData("sub/../../escape.blend")]
    [InlineData("/etc/passwd")]
    [InlineData(@"\\server\share\scene.blend")]
    [InlineData("C:/temp/scene.blend")]
    [InlineData("scene.blend:ads")]
    [InlineData("CON.blend")]
    [InlineData("sub/nul.txt")]
    public void SafeZipExtractor_RejectsDangerousRelativePaths(string badPath)
    {
        Assert.Throws<DomainValidationException>(() => SafeZipExtractor.ValidateAndNormalizeRelativePath(badPath));
    }

    [Fact]
    public async Task SafeZipExtractor_RejectsCaseCollision_AndExtractsValidMultiBlendArchive()
    {
        var blendBytes = Encoding.ASCII.GetBytes("BLENDER-v503_test");

        var collisionZip = Path.Combine(_tempDir, "collision.zip");
        using (var archive = ZipFile.Open(collisionZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "Scene.blend", blendBytes);
            WriteZipEntry(archive, "scene.blend", blendBytes);
        }

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            SafeZipExtractor.ExtractAsync(collisionZip, Path.Combine(_tempDir, "out_col"), 100, 10_000_000));

        var validZip = Path.Combine(_tempDir, "valid.zip");
        using (var archive = ZipFile.Open(validZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(archive, "main.blend", blendBytes);
            WriteZipEntry(archive, "shots/shot01.blend", blendBytes);
            WriteZipEntry(archive, "textures/albedo.png", [1, 2, 3]);
        }

        var result = await SafeZipExtractor.ExtractAsync(validZip, Path.Combine(_tempDir, "out_ok"), 100, 10_000_000);
        Assert.Equal(["main.blend", "shots/shot01.blend"], result.BlendCandidates);
        Assert.Equal(3, result.EntryCount);
    }

    [Fact]
    public async Task ImageHeaderInspector_ValidatesCompletePngAndExr_AndRejectsTruncatedFiles()
    {
        var pngBytes = BuildValidCompletePng(320, 180, payloadSeed: 1);
        var pngPath = Path.Combine(_tempDir, "valid.png");
        await File.WriteAllBytesAsync(pngPath, pngBytes);
        var pngRes = await ImageHeaderInspector.InspectAsync(pngPath, RenderOutputFormat.Png);
        Assert.True(pngRes.IsValid, pngRes.ErrorMessage);
        Assert.Equal(320, pngRes.Width);
        Assert.Equal(180, pngRes.Height);

        // Truncated PNG (only 24 header bytes) MUST be rejected
        var truncatedPngPath = Path.Combine(_tempDir, "truncated.png");
        await File.WriteAllBytesAsync(truncatedPngPath, pngBytes[..24]);
        Assert.False((await ImageHeaderInspector.InspectAsync(truncatedPngPath, RenderOutputFormat.Png)).IsValid);

        // Corrupted CRC PNG MUST be rejected
        var corruptPng = (byte[])pngBytes.Clone();
        corruptPng[^1] ^= 0xFF;
        var corruptPngPath = Path.Combine(_tempDir, "corrupt.png");
        await File.WriteAllBytesAsync(corruptPngPath, corruptPng);
        Assert.False((await ImageHeaderInspector.InspectAsync(corruptPngPath, RenderOutputFormat.Png)).IsValid);

        // Complete OpenEXR (with header, compression, offset table, scanline chunk)
        var exrBytes = BuildValidCompleteExr(640, 4);
        var exrPath = Path.Combine(_tempDir, "valid.exr");
        await File.WriteAllBytesAsync(exrPath, exrBytes);
        var exrRes = await ImageHeaderInspector.InspectAsync(exrPath, RenderOutputFormat.OpenExr);
        Assert.True(exrRes.IsValid, exrRes.ErrorMessage);
        Assert.Equal(640, exrRes.Width);
        Assert.Equal(4, exrRes.Height);

        // Truncated OpenEXR MUST be rejected
        var truncatedExrPath = Path.Combine(_tempDir, "truncated.exr");
        await File.WriteAllBytesAsync(truncatedExrPath, exrBytes[..^4]);
        Assert.False((await ImageHeaderInspector.InspectAsync(truncatedExrPath, RenderOutputFormat.OpenExr)).IsValid);
    }

    [Fact]
    public async Task ImageHeaderInspector_ValidatesLargeHeaderAndMultiPartOpenExr_AndRejectsTruncatedLargeHeader()
    {
        // Regression test: real Blender 5.3 production EXRs (e.g. with large Cryptomatte manifests or previews)
        // can exceed the legacy 128 KiB probe buffer. Streaming header inspection MUST validate them cleanly.
        var largeExrBytes = BuildValidCompleteExr(1920, 1200, largeMetadataBytes: 262_144);
        var largeExrPath = Path.Combine(_tempDir, "large_header.exr");
        await File.WriteAllBytesAsync(largeExrPath, largeExrBytes);

        var largeRes = await ImageHeaderInspector.InspectAsync(largeExrPath, RenderOutputFormat.OpenExr);
        Assert.True(largeRes.IsValid, largeRes.ErrorMessage);
        Assert.Equal(1920, largeRes.Width);
        Assert.Equal(1200, largeRes.Height);

        // Truncating a large-header EXR inside the large attribute MUST still be rejected
        var truncatedHeaderPath = Path.Combine(_tempDir, "truncated_large_header.exr");
        await File.WriteAllBytesAsync(truncatedHeaderPath, largeExrBytes[..150_000]);
        Assert.False((await ImageHeaderInspector.InspectAsync(truncatedHeaderPath, RenderOutputFormat.OpenExr)).IsValid);

        // Truncating the final scanline chunk of a large-header EXR MUST still be rejected
        var truncatedBodyPath = Path.Combine(_tempDir, "truncated_large_body.exr");
        await File.WriteAllBytesAsync(truncatedBodyPath, largeExrBytes[..^4]);
        Assert.False((await ImageHeaderInspector.InspectAsync(truncatedBodyPath, RenderOutputFormat.OpenExr)).IsValid);

        // Multi-part EXR (bit 0x1000) with two headers and large attribute
        var multiPartExrBytes = BuildValidMultiPartExr(1280, 720, largeMetadataBytes: 200_000);
        var multiPartPath = Path.Combine(_tempDir, "multipart.exr");
        await File.WriteAllBytesAsync(multiPartPath, multiPartExrBytes);

        var multiPartRes = await ImageHeaderInspector.InspectAsync(multiPartPath, RenderOutputFormat.OpenExr);
        Assert.True(multiPartRes.IsValid, multiPartRes.ErrorMessage);
        Assert.Equal(1280, multiPartRes.Width);
        Assert.Equal(720, multiPartRes.Height);
    }

    [Fact]
    public async Task LocalJobStorage_VerifyAndPublishFrame_UsesImmutableUploadScopedPaths_AndPreventsCrossAttemptContamination()
    {
        var storage = new LocalJobStorage(
            Options.Create(new StorageOptions { RootPath = _tempDir, MinFreeBytes = 1024 * 1024 }),
            NullLogger<LocalJobStorage>.Instance);

        var jobDir = "job_sha_test";
        var publishedDir = Path.Combine(_tempDir, jobDir, "published");
        var attemptDir = Path.Combine(_tempDir, jobDir, "attempts", "a1");
        Directory.CreateDirectory(publishedDir);
        Directory.CreateDirectory(attemptDir);

        // Even if a rogue/legacy file exists at published/frame_0001.png, a new attempt publishes to its own
        // immutable upload-scoped path and NEVER adopts the rogue file's bytes or SHA-256.
        var rogueBytes = BuildValidCompletePng(64, 64, payloadSeed: 10);
        var genuineBytes = BuildValidCompletePng(64, 64, payloadSeed: 99);
        await File.WriteAllBytesAsync(Path.Combine(publishedDir, "frame_0001.png"), rogueBytes);

        var attemptA = Guid.NewGuid();
        var srcA = Path.Combine(attemptDir, "frame_0001_a.png");
        await File.WriteAllBytesAsync(srcA, genuineBytes);

        var expectedGenuineSha = Convert.ToHexStringLower(SHA256.HashData(genuineBytes));
        var pubA = await storage.VerifyAndPublishFrameAsync(
            jobDir, attemptA, 1, RenderOutputFormat.Png, srcA, null, 64, 64, CancellationToken.None);

        Assert.NotNull(pubA);
        Assert.Equal(expectedGenuineSha, pubA.Sha256);
        Assert.Equal(genuineBytes.Length, pubA.SizeBytes);
        Assert.StartsWith($"output/attempts/{attemptA:N}/", pubA.RelativePath);

        // Retrying an upload for the SAME attempt with a fresh uploadId never collides on File.Move!
        var srcRetry = Path.Combine(attemptDir, "frame_0001_retry.png");
        await File.WriteAllBytesAsync(srcRetry, genuineBytes);
        var pubRetry = await storage.VerifyAndPublishFrameAsync(
            jobDir, attemptA, 1, RenderOutputFormat.Png, srcRetry, null, 64, 64, CancellationToken.None);

        Assert.NotNull(pubRetry);
        Assert.Equal(expectedGenuineSha, pubRetry.Sha256);
        Assert.NotEqual(pubA.RelativePath, pubRetry.RelativePath);
    }

    [Fact]
    public async Task LocalJobStorage_VerifyAndPublishFrame_UsesImmutablePreviewPath_AndIgnoresLockedLegacyPreview()
    {
        var storage = new LocalJobStorage(
            Options.Create(new StorageOptions { RootPath = _tempDir, MinFreeBytes = 1024 * 1024 }),
            NullLogger<LocalJobStorage>.Instance);

        var jobDir = "job_preview_test";
        var previewsDir = Path.Combine(_tempDir, jobDir, "previews");
        var attemptDir = Path.Combine(_tempDir, jobDir, "attempts", "a1");
        Directory.CreateDirectory(previewsDir);
        Directory.CreateDirectory(attemptDir);

        var stalePreviewBytes = BuildValidCompletePng(32, 32, payloadSeed: 11);
        var freshPreviewBytes = BuildValidCompletePng(32, 32, payloadSeed: 33);
        var freshOriginalBytes = BuildValidCompletePng(64, 64, payloadSeed: 33);

        // Even if a legacy preview_0003.png is locked on disk, the new immutable upload-scoped preview
        // publishes cleanly without adopting or colliding with the stale locked file!
        var stalePreviewPath = Path.Combine(previewsDir, "preview_0003.png");
        await File.WriteAllBytesAsync(stalePreviewPath, stalePreviewBytes);

        var srcOrig3 = Path.Combine(attemptDir, "frame_0003.png");
        var srcPrev3 = Path.Combine(attemptDir, "preview_0003.png");
        await File.WriteAllBytesAsync(srcOrig3, freshOriginalBytes);
        await File.WriteAllBytesAsync(srcPrev3, freshPreviewBytes);

        var attemptId = Guid.NewGuid();
        await using (new FileStream(stalePreviewPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var pub3 = await storage.VerifyAndPublishFrameAsync(
                jobDir, attemptId, 3, RenderOutputFormat.Png, srcOrig3, srcPrev3, 64, 64, CancellationToken.None);

            Assert.NotNull(pub3);
            Assert.Equal(ArtifactPreviewStatus.Available, pub3.PreviewStatus);
            Assert.NotNull(pub3.PreviewRelativePath);
            Assert.StartsWith($"previews/attempts/{attemptId:N}/", pub3.PreviewRelativePath);

            var actualPreviewAbs = Path.Combine(_tempDir, jobDir, pub3.PreviewRelativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(freshPreviewBytes, await File.ReadAllBytesAsync(actualPreviewAbs));
        }
    }

    [Fact]
    public async Task FileSecretStore_HashesPasswordAndReloadsExternalApiKeyRevocationImmediately()
    {
        var secretsPath = Path.Combine(_tempDir, "auth.json");
        var serverStore = new FileSecretStore(Options.Create(new SecurityOptions { SecretsFilePath = secretsPath }));
        var cliStore = new FileSecretStore(Options.Create(new SecurityOptions { SecretsFilePath = secretsPath }));

        Assert.False(serverStore.HasDashboardPassword());
        await cliStore.SetDashboardPasswordAsync("SuperSecret123!");
        Assert.True(serverStore.HasDashboardPassword());
        Assert.True(serverStore.VerifyDashboardPassword("SuperSecret123!"));

        var rawJson = await File.ReadAllTextAsync(secretsPath);
        Assert.DoesNotContain("SuperSecret123!", rawJson);

        // Create key via CLI process store -> live server store immediately recognizes it
        var (keyId, plaintext) = await cliStore.CreateApiKeyAsync("Workstation-A");
        Assert.DoesNotContain(plaintext, await File.ReadAllTextAsync(secretsPath));
        Assert.True(serverStore.ValidateApiKey(plaintext).IsValid);

        // Revoke key via CLI process store -> live server store IMMEDIATELY rejects it without restart!
        Assert.True(await cliStore.RevokeApiKeyAsync(keyId));
        Assert.False(serverStore.ValidateApiKey(plaintext).IsValid);

        // Dedicated Blender account password stored DPAPI-encrypted (both CurrentUser and LocalMachine scopes)
        if (OperatingSystem.IsWindows())
        {
            await cliStore.SetBlenderExecutionPasswordAsync("BlenderSvc#Pass99!", useLocalMachineScope: false);
            var fileAfter = await File.ReadAllTextAsync(secretsPath);
            Assert.DoesNotContain("BlenderSvc#Pass99!", fileAfter);
            Assert.Equal("BlenderSvc#Pass99!", serverStore.GetBlenderExecutionPassword());

            await cliStore.SetBlenderExecutionPasswordAsync("MachineSvc#Pass42!", useLocalMachineScope: true);
            Assert.DoesNotContain("MachineSvc#Pass42!", await File.ReadAllTextAsync(secretsPath));
            Assert.Equal("MachineSvc#Pass42!", serverStore.GetBlenderExecutionPassword());

            await cliStore.ClearBlenderExecutionPasswordAsync();
            Assert.Null(serverStore.GetBlenderExecutionPassword());
        }
    }

    private static void WriteZipEntry(ZipArchive archive, string name, byte[] data)
    {
        var entry = archive.CreateEntry(name);
        using var s = entry.Open();
        s.Write(data);
    }

    /// <summary>
    /// Generates a genuinely decodable 8-bit RGB PNG with real ZLib-compressed scanlines.
    /// </summary>
    public static byte[] BuildValidCompletePng(int width, int height, byte payloadSeed = 1)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WritePngChunk(ms, "IHDR", ihdr);

        byte[] compressedPixels;
        using (var zlibOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibOut, CompressionLevel.Fastest, leaveOpen: true))
            {
                var rowStride = 1 + (width * 3);
                var row = new byte[rowStride];
                row[0] = 0; // Filter type None
                for (var x = 0; x < width; x++)
                {
                    row[1 + (x * 3)] = payloadSeed;
                    row[2 + (x * 3)] = (byte)((payloadSeed + x) & 0xFF);
                    row[3 + (x * 3)] = (byte)((payloadSeed * 3) & 0xFF);
                }

                for (var y = 0; y < height; y++)
                {
                    zlib.Write(row);
                }
            }

            compressedPixels = zlibOut.ToArray();
        }

        WritePngChunk(ms, "IDAT", compressedPixels);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);
        var crc = ComputeCrc32(crcInput);

        var crcBuf = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        s.Write(crcBuf);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return crc ^ 0xFFFFFFFFu;
    }

    public static byte[] BuildValidCompleteExr(int width, int height, int largeMetadataBytes = 0)
    {
        using var ms = new MemoryStream();
        ms.Write([0x76, 0x2F, 0x31, 0x01]); // Magic
        ms.Write([0x02, 0x00, 0x00, 0x00]); // Version 2, single-part scanline

        if (largeMetadataBytes > 0)
        {
            ms.Write(Encoding.ASCII.GetBytes("cryptomatte/manifest\0string\0"));
            WriteInt32Le(ms, largeMetadataBytes);
            var payload = new byte[largeMetadataBytes];
            Array.Fill(payload, (byte)'A');
            ms.Write(payload);
        }

        // compression = 0 (NO_COMPRESSION => 1 scanline per block)
        ms.Write(Encoding.ASCII.GetBytes("compression\0compression\0"));
        WriteInt32Le(ms, 1);
        ms.WriteByte(0);

        // dataWindow
        ms.Write(Encoding.ASCII.GetBytes("dataWindow\0box2i\0"));
        WriteInt32Le(ms, 16);
        WriteInt32Le(ms, 0);
        WriteInt32Le(ms, 0);
        WriteInt32Le(ms, width - 1);
        WriteInt32Le(ms, height - 1);

        // End of header
        ms.WriteByte(0);

        // Line offset table (height entries of 8 bytes each)
        var tablePos = ms.Position;
        var dataStart = tablePos + (height * 8L);
        var bytesPerChunk = 8 + 16; // y (4) + pixelDataSize (4) + 16 dummy pixel bytes

        for (var y = 0; y < height; y++)
        {
            var chunkOffset = (ulong)(dataStart + (y * bytesPerChunk));
            var offBuf = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(offBuf, chunkOffset);
            ms.Write(offBuf);
        }

        for (var y = 0; y < height; y++)
        {
            WriteInt32Le(ms, y);
            WriteInt32Le(ms, 16);
            ms.Write(new byte[16]);
        }

        return ms.ToArray();
    }

    public static byte[] BuildValidMultiPartExr(int width, int height, int largeMetadataBytes = 0)
    {
        using var ms = new MemoryStream();
        ms.Write([0x76, 0x2F, 0x31, 0x01]); // Magic
        var versionBuf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(versionBuf, 2u | 0x1000u); // Version 2, multi-part
        ms.Write(versionBuf);

        // Part 0 header
        if (largeMetadataBytes > 0)
        {
            ms.Write(Encoding.ASCII.GetBytes("cryptomatte/manifest\0string\0"));
            WriteInt32Le(ms, largeMetadataBytes);
            var payload = new byte[largeMetadataBytes];
            Array.Fill(payload, (byte)'M');
            ms.Write(payload);
        }

        ms.Write(Encoding.ASCII.GetBytes("dataWindow\0box2i\0"));
        WriteInt32Le(ms, 16);
        WriteInt32Le(ms, 0);
        WriteInt32Le(ms, 0);
        WriteInt32Le(ms, width - 1);
        WriteInt32Le(ms, height - 1);
        ms.WriteByte(0); // End of part 0 header

        // Part 1 header
        ms.Write(Encoding.ASCII.GetBytes("name\0string\0"));
        WriteInt32Le(ms, 5);
        ms.Write(Encoding.ASCII.GetBytes("part1"));
        ms.WriteByte(0); // End of part 1 header

        // End of multi-part header list
        ms.WriteByte(0);
        ms.Write(new byte[32]);
        return ms.ToArray();
    }

    private static void WriteInt32Le(Stream s, int value)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }
}
