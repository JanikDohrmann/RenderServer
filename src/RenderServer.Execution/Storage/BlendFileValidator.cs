using System.IO.Compression;
using System.Text;
using ZstdSharp;

namespace RenderServer.Execution.Storage;

public static class BlendFileValidator
{
    private static readonly byte[] BlenderMagic = Encoding.ASCII.GetBytes("BLENDER");
    private const int MaxHeaderProbeBytes = 1024;

    public static async Task<(bool IsValid, string? ErrorMessage)> ValidateBlendFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                useAsync: true);

            var prefix = new byte[7];
            var read = await ReadExactUpToAsync(fs, prefix, cancellationToken);
            if (read < 4)
            {
                return (false, "Die Datei ist zu klein für eine gültige .blend-Datei.");
            }

            // Uncompressed .blend
            if (read >= 7 && prefix.AsSpan(0, 7).SequenceEqual(BlenderMagic))
            {
                return (true, null);
            }

            // Gzip-compressed .blend (1F 8B)
            if (prefix[0] == 0x1F && prefix[1] == 0x8B)
            {
                fs.Position = 0;
                await using var gzip = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
                var inner = new byte[7];
                var innerRead = await ReadLimitedAsync(gzip, inner, MaxHeaderProbeBytes, cancellationToken);
                if (innerRead >= 7 && inner.AsSpan(0, 7).SequenceEqual(BlenderMagic))
                {
                    return (true, null);
                }

                return (false, "Die Gzip-komprimierte Datei enthält keinen gültigen BLENDER-Header.");
            }

            // Zstd-compressed .blend (28 B5 2F FD)
            if (prefix[0] == 0x28 && prefix[1] == 0xB5 && prefix[2] == 0x2F && prefix[3] == 0xFD)
            {
                fs.Position = 0;
                await using var zstd = new DecompressionStream(fs);
                var inner = new byte[7];
                var innerRead = await ReadLimitedAsync(zstd, inner, MaxHeaderProbeBytes, cancellationToken);
                if (innerRead >= 7 && inner.AsSpan(0, 7).SequenceEqual(BlenderMagic))
                {
                    return (true, null);
                }

                return (false, "Die Zstd-komprimierte Datei enthält keinen gültigen BLENDER-Header.");
            }

            return (false, "Ungültiger .blend-Header (weder unkomprimiertes BLENDER noch Gzip/Zstd-komprimiertes BLENDER).");
        }
        catch (Exception ex) when (ex is InvalidDataException or ZstdException or IOException)
        {
            return (false, $"Fehler beim Prüfen der .blend-Datei: {ex.Message}");
        }
    }

    private static async Task<int> ReadExactUpToAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    private static async Task<int> ReadLimitedAsync(
        Stream stream,
        byte[] destination,
        int maxTotalBytes,
        CancellationToken cancellationToken)
    {
        var total = 0;
        var limit = Math.Min(destination.Length, maxTotalBytes);
        while (total < limit)
        {
            var n = await stream.ReadAsync(destination.AsMemory(total, limit - total), cancellationToken);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
