using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.System;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Planning;
using RenderServer.Execution.Storage;

namespace RenderServer.Infrastructure.Storage;

public sealed class LocalJobStorage : IJobStorage
{
    private readonly StorageOptions _options;
    private readonly ILogger<LocalJobStorage> _logger;
    private readonly string _rootAbsolutePath;
    private readonly ConcurrentDictionary<Guid, int> _deletionLocks = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _packageLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _diskReservationLock = new();
    private long _activeReservedBytes;

    public LocalJobStorage(IOptions<StorageOptions> options, ILogger<LocalJobStorage> logger)
    {
        _options = options.Value;
        _logger = logger;
        _rootAbsolutePath = Path.GetFullPath(_options.RootPath);
        Directory.CreateDirectory(_rootAbsolutePath);
    }

    public string GetJobRootPath(string storageDirectory)
    {
        var full = Path.GetFullPath(Path.Combine(_rootAbsolutePath, storageDirectory));
        var rootWithSep = _rootAbsolutePath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootAbsolutePath
            : _rootAbsolutePath + Path.DirectorySeparatorChar;

        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainValidationException("Ungültiges Job-Speicherverzeichnis.");
        }

        return full;
    }

    public string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath)
    {
        var normalized = SafeZipExtractor.ValidateAndNormalizeRelativePath(sceneEntryRelativePath);
        var sceneRoot = Path.Combine(GetJobRootPath(storageDirectory), "scene");
        var full = Path.GetFullPath(Path.Combine(sceneRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = sceneRoot.EndsWith(Path.DirectorySeparatorChar)
            ? sceneRoot
            : sceneRoot + Path.DirectorySeparatorChar;

        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainValidationException("Szenenpfad liegt außerhalb des Job-Szenenverzeichnisses.");
        }

        return full;
    }

    public string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId)
    {
        var dir = Path.Combine(GetJobRootPath(storageDirectory), "attempts", $"{taskId:N}_{attemptId:N}");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "temp"));
        Directory.CreateDirectory(Path.Combine(dir, "previews"));
        return dir;
    }

    public string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId)
    {
        var logsDir = Path.Combine(GetJobRootPath(storageDirectory), "logs");
        Directory.CreateDirectory(logsDir);
        return Path.Combine(logsDir, $"task_{taskId:N}_attempt_{attemptId:N}.log");
    }

    public async Task<StoredUploadResult> SaveSceneUploadAsync(
        Guid jobId,
        string? existingStorageDirectory,
        string fileName,
        Stream contentStream,
        long? contentLength,
        string? requestedEntryBlend,
        CancellationToken cancellationToken,
        int sceneRevision = 1,
        bool retainExtractedTree = true)
    {
        if (contentLength.HasValue && contentLength.Value > _options.MaxUploadBytes)
        {
            throw new PayloadTooLargeException(
                $"Upload überschreitet das konfigurierte Limit von {_options.MaxUploadBytes / (1024 * 1024)} MB.");
        }

        var ext = Path.GetExtension(fileName)?.ToLowerInvariant();
        if (ext is not ".blend" and not ".zip")
        {
            throw new DomainValidationException("Es werden nur .blend-Dateien oder .zip-Archive unterstützt.");
        }

        var effectiveRevision = Math.Max(1, sceneRevision);
        var initialReservation = Math.Min(contentLength ?? (64L * 1024 * 1024), _options.MaxUploadBytes);
        using var uploadReservation = ReserveDiskSpace(initialReservation, "Szenen-Upload");

        var storageDir = string.IsNullOrWhiteSpace(existingStorageDirectory) ? jobId.ToString("N") : existingStorageDirectory;
        var jobRoot = GetJobRootPath(storageDir);
        Directory.CreateDirectory(jobRoot);

        var stagingRoot = Path.Combine(jobRoot, "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);

        try
        {
            var safeBlendFileName = ext == ".blend" ? SanitizeSingleBlendFileName(fileName) : "scene_package.zip";
            var uploadedFilePath = Path.Combine(stagingRoot, ext == ".zip" ? "scene_package.zip" : safeBlendFileName);
            long receivedBytes = 0;
            long bytesSinceDiskCheck = 0;
            const long DiskCheckInterval = 4L * 1024 * 1024;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var fs = new FileStream(uploadedFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    receivedBytes += read;
                    bytesSinceDiskCheck += read;
                    if (receivedBytes > _options.MaxUploadBytes)
                    {
                        throw new PayloadTooLargeException(
                            $"Upload überschreitet das Limit von {_options.MaxUploadBytes / (1024 * 1024)} MB.");
                    }

                    if (receivedBytes > _options.MaxJobBytes)
                    {
                        throw new PayloadTooLargeException(
                            $"Upload überschreitet die Job-Speicherquote von {_options.MaxJobBytes / (1024 * 1024)} MB.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    uploadReservation.ConsumeWrittenBytes(read);

                    if (bytesSinceDiskCheck >= DiskCheckInterval)
                    {
                        bytesSinceDiskCheck = 0;
                        EnsureEnoughFreeSpaceForOperation(0, "Szenen-Upload (laufend)");
                    }
                }
            }

            if (receivedBytes == 0)
            {
                throw new DomainValidationException("Die hochgeladene Datei ist leer.");
            }

            var packageSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            var stagedSceneDir = Path.Combine(stagingRoot, "scene");
            Directory.CreateDirectory(stagedSceneDir);

            ScenePackageType packageType;
            IReadOnlyList<string> candidates;
            string packageFileName;

            if (ext == ".blend")
            {
                var (isValid, error) = await BlendFileValidator.ValidateBlendFileAsync(uploadedFilePath, cancellationToken);
                if (!isValid)
                {
                    throw new DomainValidationException(error ?? "Ungültige .blend-Datei.");
                }

                packageFileName = safeBlendFileName;
                if (retainExtractedTree)
                {
                    var destBlend = Path.Combine(stagedSceneDir, safeBlendFileName);
                    File.Copy(uploadedFilePath, destBlend, overwrite: false);
                }

                packageType = ScenePackageType.SingleBlend;
                candidates = [safeBlendFileName];
            }
            else
            {
                var maxAllowedExtract = Math.Min(_options.MaxExtractedBytes, _options.MaxJobBytes);
                using var extractReservation = ReserveDiskSpace(Math.Min(receivedBytes, maxAllowedExtract), "ZIP-Entpackung");
                long lastReportedWritten = 0;
                var extraction = await SafeZipExtractor.ExtractAsync(
                    uploadedFilePath,
                    stagedSceneDir,
                    _options.MaxArchiveEntries,
                    maxAllowedExtract,
                    onProgressBytesWritten: written =>
                    {
                        var delta = written - lastReportedWritten;
                        if (delta > 0)
                        {
                            extractReservation.ConsumeWrittenBytes(delta);
                            lastReportedWritten = written;
                        }

                        var totalProjected = retainExtractedTree ? receivedBytes + written : Math.Max(receivedBytes, written);
                        if (totalProjected > _options.MaxJobBytes)
                        {
                            throw new PayloadTooLargeException(
                                $"Szenenpaket und entpackte Daten überschreiten das Job-Limit von {_options.MaxJobBytes / (1024 * 1024)} MB.");
                        }

                        EnsureEnoughFreeSpaceForOperation(0, "ZIP-Entpackung (laufend)");
                    },
                    cancellationToken: cancellationToken);

                if (extraction.BlendCandidates.Count == 0)
                {
                    throw new DomainValidationException("Das ZIP-Archiv enthält keine gültige .blend-Datei.");
                }

                var finalProjected = retainExtractedTree
                    ? receivedBytes + extraction.TotalExtractedBytes
                    : Math.Max(receivedBytes, extraction.TotalExtractedBytes);
                if (finalProjected > _options.MaxJobBytes)
                {
                    throw new PayloadTooLargeException(
                        $"Szenenpaket und entpackte Daten überschreiten das Job-Limit von {_options.MaxJobBytes / (1024 * 1024)} MB.");
                }

                packageFileName = "scene_package.zip";
                packageType = ScenePackageType.ZipArchive;
                candidates = extraction.BlendCandidates;
            }

            string? selectedEntry = null;
            if (!string.IsNullOrWhiteSpace(requestedEntryBlend))
            {
                var normalizedReq = SafeZipExtractor.ValidateAndNormalizeRelativePath(requestedEntryBlend);
                var match = candidates.FirstOrDefault(c => string.Equals(c, normalizedReq, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    throw new DomainValidationException(
                        $"Die angegebene Hauptszene '{requestedEntryBlend}' ist nicht in den erkannten Kandidaten enthalten.");
                }

                selectedEntry = match;
            }
            else if (candidates.Count == 1)
            {
                selectedEntry = candidates[0];
            }

            // Persist the immutable distribution package under package/rev_{N}/{packageFileName}.
            // IMPORTANT: Do NOT delete previous package/rev_* revisions or legacy scene/ here!
            // Old revisions may only be purged AFTER the database commit succeeds (CommitSceneRevisionAsync),
            // otherwise a DB error during re-upload destroys the previously committed scene.
            var packageRelativePath = $"package/rev_{effectiveRevision}/{packageFileName}";
            var packageDestPath = ResolveInsideJobRoot(storageDir, packageRelativePath);
            var packageRevisionDir = Path.GetDirectoryName(packageDestPath)!;
            var pkgLock = _packageLocks.GetOrAdd(storageDir, _ => new SemaphoreSlim(1, 1));
            await pkgLock.WaitAsync(cancellationToken);
            try
            {
                Directory.CreateDirectory(packageRevisionDir);
                File.Move(uploadedFilePath, packageDestPath, overwrite: true);
            }
            finally
            {
                pkgLock.Release();
            }

            // Atomically swap staging scene directory into active scene directory (only if local tree retained)
            var liveSceneDir = Path.Combine(jobRoot, "scene");
            var backupSceneDir = Path.Combine(jobRoot, $"scene_old_{Guid.NewGuid():N}");
            var hadOld = Directory.Exists(liveSceneDir);

            if (retainExtractedTree)
            {
                try
                {
                    if (hadOld)
                    {
                        Directory.Move(liveSceneDir, backupSceneDir);
                    }

                    Directory.Move(stagedSceneDir, liveSceneDir);

                    if (hadOld && Directory.Exists(backupSceneDir))
                    {
                        TryDeleteDirectory(backupSceneDir);
                    }
                }
                catch
                {
                    if (!Directory.Exists(liveSceneDir) && Directory.Exists(backupSceneDir))
                    {
                        Directory.Move(backupSceneDir, liveSceneDir);
                    }

                    TryDeleteDirectory(packageRevisionDir);
                    throw;
                }
            }

            return new StoredUploadResult(
                packageType,
                receivedBytes,
                storageDir,
                candidates,
                selectedEntry,
                packageRelativePath,
                packageSha256,
                receivedBytes);
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    public async Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(
        string storageDirectory,
        ScenePackageType packageType,
        int sceneRevision,
        string? existingPackageRelativePath,
        string? sceneEntryRelativePath,
        CancellationToken cancellationToken)
    {
        if (packageType == ScenePackageType.None)
        {
            throw new DomainValidationException("Für diesen Auftrag wurde noch keine Szene hochgeladen.");
        }

        var jobLock = _packageLocks.GetOrAdd(storageDirectory, _ => new SemaphoreSlim(1, 1));
        await jobLock.WaitAsync(cancellationToken);
        try
        {
            var effectiveRev = Math.Max(1, sceneRevision);
            if (!string.IsNullOrWhiteSpace(existingPackageRelativePath))
            {
                var existingFull = ResolveInsideJobRoot(storageDirectory, existingPackageRelativePath);
                if (File.Exists(existingFull))
                {
                    var existingSha = await ComputeSha256Async(existingFull, cancellationToken);
                    var existingSize = new FileInfo(existingFull).Length;
                    return new StoredScenePackageInfo(
                        packageType,
                        effectiveRev,
                        existingPackageRelativePath,
                        existingSha,
                        existingSize,
                        sceneEntryRelativePath);
                }
            }

            var jobRoot = GetJobRootPath(storageDirectory);
            var liveSceneDir = Path.Combine(jobRoot, "scene");
            if (!Directory.Exists(liveSceneDir))
            {
                throw new DomainNotFoundException("Szenenverzeichnis für die Paketierung wurde nicht gefunden.");
            }

            if (packageType == ScenePackageType.SingleBlend)
            {
                string sourceBlend;
                string safeName;
                if (!string.IsNullOrWhiteSpace(sceneEntryRelativePath))
                {
                    sourceBlend = GetSceneAbsolutePath(storageDirectory, sceneEntryRelativePath);
                    safeName = SanitizeSingleBlendFileName(sceneEntryRelativePath);
                }
                else
                {
                    var found = Directory.GetFiles(liveSceneDir, "*.blend", SearchOption.TopDirectoryOnly).FirstOrDefault()
                        ?? throw new DomainNotFoundException("Keine .blend-Datei im Szenenverzeichnis gefunden.");
                    sourceBlend = found;
                    safeName = SanitizeSingleBlendFileName(Path.GetFileName(found));
                }

                if (!File.Exists(sourceBlend))
                {
                    throw new DomainNotFoundException($"Quelldatei '{safeName}' existiert nicht mehr im Szenenverzeichnis.");
                }

                var srcLen = new FileInfo(sourceBlend).Length;
                using var copyReservation = ReserveDiskSpace(srcLen, "Szenenpaket-Migration (Blend)");

                var pkgRel = $"package/rev_{effectiveRev}/{safeName}";
                var pkgAbs = ResolveInsideJobRoot(storageDirectory, pkgRel);
                Directory.CreateDirectory(Path.GetDirectoryName(pkgAbs)!);

                var tmpPath = $"{pkgAbs}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(sourceBlend, tmpPath, overwrite: true);
                    copyReservation.ConsumeWrittenBytes(srcLen);
                    File.Move(tmpPath, pkgAbs, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }

                var sha = await ComputeSha256Async(pkgAbs, cancellationToken);
                return new StoredScenePackageInfo(
                    ScenePackageType.SingleBlend,
                    effectiveRev,
                    pkgRel,
                    sha,
                    new FileInfo(pkgAbs).Length,
                    safeName);
            }
            else
            {
                // Deterministic ZIP packaging of an existing extracted v1 scene/ tree
                var sceneBytes = CalculateDirectoryBytes(liveSceneDir);
                using var zipReservation = ReserveDiskSpace(Math.Min(sceneBytes, _options.MaxJobBytes), "Szenenpaket-Migration (ZIP)");

                var pkgRel = $"package/rev_{effectiveRev}/scene_package.zip";
                var pkgAbs = ResolveInsideJobRoot(storageDirectory, pkgRel);
                Directory.CreateDirectory(Path.GetDirectoryName(pkgAbs)!);

                var tmpZip = $"{pkgAbs}.{Guid.NewGuid():N}.tmp";
                var fixedTimestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                try
                {
                    var allFiles = Directory.EnumerateFiles(liveSceneDir, "*", SearchOption.AllDirectories)
                        .Select(abs => new
                        {
                            AbsolutePath = abs,
                            RelativePath = Path.GetRelativePath(liveSceneDir, abs).Replace('\\', '/')
                        })
                        .OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    await using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
                    {
                        foreach (var item in allFiles)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var entry = zip.CreateEntry(item.RelativePath, CompressionLevel.Fastest);
                            entry.LastWriteTime = fixedTimestamp;
                            await using var entryStream = entry.Open();
                            await using var srcStream = new FileStream(item.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                            await srcStream.CopyToAsync(entryStream, cancellationToken);
                        }
                    }

                    var zipLen = new FileInfo(tmpZip).Length;
                    zipReservation.ConsumeWrittenBytes(zipLen);
                    File.Move(tmpZip, pkgAbs, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    throw;
                }

                var sha = await ComputeSha256Async(pkgAbs, cancellationToken);
                return new StoredScenePackageInfo(
                    ScenePackageType.ZipArchive,
                    effectiveRev,
                    pkgRel,
                    sha,
                    new FileInfo(pkgAbs).Length,
                    sceneEntryRelativePath);
            }
        }
        finally
        {
            jobLock.Release();
        }
    }

    public Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath)
    {
        var full = ResolveInsideJobRoot(storageDirectory, packageRelativePath);
        if (!File.Exists(full))
        {
            throw new DomainNotFoundException("Szenenpaket existiert nicht auf dem Datenträger.");
        }

        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    public async Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(
        string storageDirectory,
        ScenePackageType packageType,
        string packageRelativePath,
        string expectedSha256,
        string sceneEntryRelativePath,
        string workDirectory,
        CancellationToken cancellationToken)
    {
        if (packageType == ScenePackageType.None ||
            string.IsNullOrWhiteSpace(packageRelativePath) ||
            string.IsNullOrWhiteSpace(expectedSha256))
        {
            throw new DomainConflictException("Unveränderliches Szenenpaket oder erwartete SHA-256-Prüfsumme fehlt.");
        }

        var pkgAbs = ResolveInsideJobRoot(storageDirectory, packageRelativePath);
        if (!File.Exists(pkgAbs))
        {
            throw new DomainConflictException($"Integritätsfehler: Das registrierte Szenenpaket '{packageRelativePath}' fehlt auf dem Datenträger.");
        }

        var actualSha = await ComputeSha256Async(pkgAbs, cancellationToken);
        if (!string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainConflictException(
                $"Integritätsfehler: Das Szenenpaket '{packageRelativePath}' weicht von der registrierten SHA-256-Prüfsumme ab.");
        }

        // Account for temporary working-copy storage BEFORE materializing into workDirectory
        var pkgSize = new FileInfo(pkgAbs).Length;
        var currentJobBytes = GetJobDiskUsageBytes(storageDirectory);
        if (currentJobBytes + pkgSize > _options.MaxJobBytes)
        {
            throw new PayloadTooLargeException(
                $"Temporäre Szenen-Arbeitskopie ({pkgSize / (1024.0 * 1024.0):F2} MB) würde die Job-Speicherquote von {_options.MaxJobBytes / (1024.0 * 1024.0):F2} MB überschreiten.");
        }

        using var tempReservation = ReserveDiskSpace(pkgSize, "Lokale Szenen-Materialisierung");
        Directory.CreateDirectory(workDirectory);

        if (packageType == ScenePackageType.SingleBlend)
        {
            var safeName = SanitizeSingleBlendFileName(
                string.IsNullOrWhiteSpace(sceneEntryRelativePath) ? Path.GetFileName(pkgAbs) : sceneEntryRelativePath);
            var inputDir = Path.Combine(workDirectory, "input");
            Directory.CreateDirectory(inputDir);
            var destBlend = Path.Combine(inputDir, safeName);
            File.Copy(pkgAbs, destBlend, overwrite: true);
            tempReservation.ConsumeWrittenBytes(pkgSize);
            return destBlend;
        }

        var extractedDir = Path.Combine(workDirectory, "scene");
        var maxExtractAllowed = Math.Min(_options.MaxExtractedBytes, Math.Max(0, _options.MaxJobBytes - currentJobBytes));
        long lastReported = 0;
        await SafeZipExtractor.ExtractAsync(
            pkgAbs,
            extractedDir,
            _options.MaxArchiveEntries,
            maxExtractAllowed,
            onProgressBytesWritten: written =>
            {
                var delta = written - lastReported;
                if (delta > 0)
                {
                    tempReservation.ConsumeWrittenBytes(delta);
                    lastReported = written;
                }

                if (currentJobBytes + written > _options.MaxJobBytes)
                {
                    throw new PayloadTooLargeException(
                        $"Entpackte Szenen-Arbeitskopie überschreitet die Job-Speicherquote von {_options.MaxJobBytes / (1024.0 * 1024.0):F2} MB.");
                }

                EnsureEnoughFreeSpaceForOperation(0, "Lokale ZIP-Materialisierung");
            },
            cancellationToken: cancellationToken);

        var normalizedEntry = SafeZipExtractor.ValidateAndNormalizeRelativePath(sceneEntryRelativePath);
        var resolved = Path.GetFullPath(Path.Combine(extractedDir, normalizedEntry.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = extractedDir.EndsWith(Path.DirectorySeparatorChar)
            ? extractedDir
            : extractedDir + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !File.Exists(resolved))
        {
            throw new DomainNotFoundException($"Hauptszene '{sceneEntryRelativePath}' wurde im verifizierten Szenenpaket nicht gefunden.");
        }

        return resolved;
    }

    public async Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(
        string storageDirectory,
        Guid attemptId,
        int frameNumber,
        RenderOutputFormat format,
        string sourceFilePath,
        string? previewSourcePath,
        int? expectedWidth,
        int? expectedHeight,
        CancellationToken cancellationToken,
        Guid? uploadId = null,
        string? expectedSha256 = null)
    {
        if (!File.Exists(sourceFilePath))
        {
            return null;
        }

        if ((File.GetAttributes(sourceFilePath) & FileAttributes.ReparsePoint) != 0)
        {
            _logger.LogWarning("Frame-Datei {Path} ist ein Reparse Point und wird verworfen.", sourceFilePath);
            return null;
        }

        var inspection = await ImageHeaderInspector.InspectAsync(sourceFilePath, format, cancellationToken);
        if (!inspection.IsValid)
        {
            _logger.LogWarning("Frame {Frame} ungültig ({Reason}): {Path}", frameNumber, inspection.ErrorMessage, sourceFilePath);
            return null;
        }

        if (expectedWidth.HasValue && expectedHeight.HasValue &&
            (inspection.Width != expectedWidth.Value || inspection.Height != expectedHeight.Value))
        {
            _logger.LogWarning(
                "Frame {Frame} hat unerwartete Auflösung {W}x{H} statt {EW}x{EH}.",
                frameNumber, inspection.Width, inspection.Height, expectedWidth.Value, expectedHeight.Value);
            return null;
        }

        var actualSha256 = await ComputeSha256Async(sourceFilePath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Frame {Frame} SHA-256 stimmt nicht mit dem gemeldeten Hash überein (erwartet: {Expected}, tatsächlich: {Actual}).",
                frameNumber, expectedSha256, actualSha256);
            return null;
        }

        var jobRoot = GetJobRootPath(storageDirectory);
        var currentJobBytes = GetJobDiskUsageBytes(storageDirectory);
        if (currentJobBytes > _options.MaxJobBytes)
        {
            throw new PayloadTooLargeException(
                $"Job-Speicherquote von {_options.MaxJobBytes / (1024 * 1024)} MB überschritten.");
        }

        EnsureEnoughFreeSpaceForOperation(0, "Frame-Veröffentlichung");

        // Immutable, attempt- and upload-scoped destination path prevents any cross-attempt overwrite
        // or File.Move collision on retried uploads.
        var effectiveUploadId = uploadId ?? Guid.NewGuid();
        var fileName = FramePlanner.FormatFrameFileName(frameNumber, format);
        var relativePath = $"output/attempts/{attemptId:N}/{effectiveUploadId:N}/{fileName}";
        var destPath = ResolveInsideJobRoot(storageDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        File.Move(sourceFilePath, destPath, overwrite: false);
        var sizeBytes = new FileInfo(destPath).Length;

        var previewStatus = ArtifactPreviewStatus.Pending;
        string? previewRelativePath = null;
        string? previewError = null;

        var previewFileName = $"preview_{frameNumber:D4}.png";
        var targetPreviewRel = $"previews/attempts/{attemptId:N}/{effectiveUploadId:N}/{previewFileName}";
        var previewDest = ResolveInsideJobRoot(storageDirectory, targetPreviewRel);

        if (!string.IsNullOrWhiteSpace(previewSourcePath) && File.Exists(previewSourcePath))
        {
            var previewCheck = await ImageHeaderInspector.InspectAsync(previewSourcePath, RenderOutputFormat.Png, cancellationToken);
            if (previewCheck.IsValid)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(previewDest)!);
                    File.Move(previewSourcePath, previewDest, overwrite: false);
                    previewStatus = ArtifactPreviewStatus.Available;
                    previewRelativePath = targetPreviewRel;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Vorschaubild '{PreviewDest}' für Frame {Frame} konnte nicht abgelegt werden.", previewDest, frameNumber);
                    try { File.Delete(previewSourcePath); } catch { }
                    previewStatus = ArtifactPreviewStatus.Failed;
                    previewRelativePath = null;
                    previewError = "Vorschaubild konnte nicht gespeichert werden.";
                }
            }
            else
            {
                previewStatus = ArtifactPreviewStatus.Failed;
                previewError = previewCheck.ErrorMessage ?? "Ungültiges PNG-Vorschaubild.";
            }
        }
        else if (format == RenderOutputFormat.Png)
        {
            previewStatus = ArtifactPreviewStatus.Available;
            previewRelativePath = relativePath;
        }
        else
        {
            previewStatus = ArtifactPreviewStatus.Failed;
            previewError = "Kein PNG-Vorschaubild vom Blender-Prozess erzeugt.";
        }

        return new PublishedArtifactInfo(
            frameNumber,
            fileName,
            relativePath,
            FramePlanner.GetExpectedContentType(format),
            sizeBytes,
            actualSha256,
            inspection.Width,
            inspection.Height,
            previewStatus,
            previewRelativePath,
            previewError);
    }

    public async Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(
        string storageDirectory,
        Guid attemptId,
        Guid uploadId,
        int frameNumber,
        RenderOutputFormat format,
        Stream frameStream,
        long? frameLength,
        Stream? previewStream,
        long? previewLength,
        int? expectedWidth,
        int? expectedHeight,
        string? expectedSha256,
        CancellationToken cancellationToken)
    {
        var maxSingleFrameBytes = Math.Min(_options.MaxUploadBytes, _options.MaxJobBytes);
        if (frameLength.HasValue && frameLength.Value > maxSingleFrameBytes)
        {
            throw new PayloadTooLargeException("Frame-Upload überschreitet das zulässige Größenlimit.");
        }

        var estimatedReserve = Math.Min((frameLength ?? (16L * 1024 * 1024)) + (previewLength ?? 0L), maxSingleFrameBytes);
        using var reservation = ReserveDiskSpace(estimatedReserve, "Remote-Frame-Upload");

        var jobRoot = GetJobRootPath(storageDirectory);
        var stageDir = Path.Combine(jobRoot, "staging", "attempts", attemptId.ToString("N"), uploadId.ToString("N"));
        Directory.CreateDirectory(stageDir);

        try
        {
            var fileName = FramePlanner.FormatFrameFileName(frameNumber, format);
            var stagedFramePath = Path.Combine(stageDir, fileName);
            await CopyStreamWithLimitAsync(frameStream, stagedFramePath, maxSingleFrameBytes, reservation, cancellationToken);

            string? stagedPreviewPath = null;
            if (previewStream is not null)
            {
                stagedPreviewPath = Path.Combine(stageDir, $"preview_{frameNumber:D4}.png");
                await CopyStreamWithLimitAsync(previewStream, stagedPreviewPath, 64L * 1024 * 1024, reservation, cancellationToken);
                if (new FileInfo(stagedPreviewPath).Length == 0)
                {
                    File.Delete(stagedPreviewPath);
                    stagedPreviewPath = null;
                }
            }

            return await VerifyAndPublishFrameAsync(
                storageDirectory,
                attemptId,
                frameNumber,
                format,
                stagedFramePath,
                stagedPreviewPath,
                expectedWidth,
                expectedHeight,
                cancellationToken,
                uploadId,
                expectedSha256);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
            TryPruneEmptyDirectory(Path.Combine(jobRoot, "staging", "attempts", attemptId.ToString("N")));
        }
    }

    public Task DeleteUploadArtifactsAsync(
        string storageDirectory,
        Guid attemptId,
        Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        var jobRoot = GetJobRootPath(storageDirectory);
        var attemptKey = attemptId.ToString("N");
        var uploadKey = uploadId.ToString("N");

        var dirs = new[]
        {
            Path.Combine(jobRoot, "staging", "attempts", attemptKey, uploadKey),
            Path.Combine(jobRoot, "output", "attempts", attemptKey, uploadKey),
            Path.Combine(jobRoot, "previews", "attempts", attemptKey, uploadKey)
        };

        foreach (var dir in dirs)
        {
            TryDeleteDirectory(dir);
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent))
            {
                TryPruneEmptyDirectory(parent);
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> SweepOrphanUploadsAsync(
        string storageDirectory,
        IReadOnlySet<string> referencedRelativePaths,
        Func<Guid, bool> isUploadActive,
        TimeSpan minAge,
        CancellationToken cancellationToken = default)
    {
        var deletedCount = 0;
        var jobRoot = GetJobRootPath(storageDirectory);
        var cutoffUtc = DateTime.UtcNow - minAge;

        var buckets = new[]
        {
            ("staging/attempts", Path.Combine(jobRoot, "staging", "attempts"), false),
            ("output/attempts", Path.Combine(jobRoot, "output", "attempts"), true),
            ("previews/attempts", Path.Combine(jobRoot, "previews", "attempts"), true)
        };

        foreach (var (relPrefix, bucketRoot, checkReferences) in buckets)
        {
            if (!Directory.Exists(bucketRoot))
            {
                continue;
            }

            foreach (var attemptDir in Directory.EnumerateDirectories(bucketRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attemptSegment = Path.GetFileName(attemptDir);

                foreach (var uploadDir in Directory.EnumerateDirectories(attemptDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var uploadSegment = Path.GetFileName(uploadDir);

                    if (Guid.TryParseExact(uploadSegment, "N", out var parsedUploadId) && isUploadActive(parsedUploadId))
                    {
                        continue;
                    }

                    if (minAge > TimeSpan.Zero)
                    {
                        try
                        {
                            var lastWrite = Directory.GetLastWriteTimeUtc(uploadDir);
                            if (lastWrite > cutoffUtc)
                            {
                                continue;
                            }
                        }
                        catch
                        {
                            continue;
                        }
                    }

                    if (checkReferences)
                    {
                        var relUploadPrefix = $"{relPrefix}/{attemptSegment}/{uploadSegment}/";
                        var isReferenced = referencedRelativePaths.Any(r =>
                            r.StartsWith(relUploadPrefix, StringComparison.OrdinalIgnoreCase));
                        if (isReferenced)
                        {
                            continue;
                        }
                    }

                    TryDeleteDirectory(uploadDir);
                    deletedCount++;
                }

                TryPruneEmptyDirectory(attemptDir);
            }
        }

        return Task.FromResult(deletedCount);
    }

    public async Task WriteAttemptLogAsync(
        string storageDirectory,
        Guid taskId,
        Guid attemptId,
        string logContent,
        CancellationToken cancellationToken = default)
    {
        var logPath = GetAttemptLogPath(storageDirectory, taskId, attemptId);
        await File.WriteAllTextAsync(logPath, logContent ?? string.Empty, cancellationToken);
    }

    private async Task CopyStreamWithLimitAsync(
        Stream source,
        string destPath,
        long maxBytes,
        DiskReservationHandle reservation,
        CancellationToken cancellationToken)
    {
        long total = 0;
        long sinceCheck = 0;
        const long CheckInterval = 4L * 1024 * 1024;

        await using var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            sinceCheck += read;
            if (total > maxBytes)
            {
                throw new PayloadTooLargeException("Upload überschreitet das zulässige Größenlimit.");
            }

            await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            reservation.ConsumeWrittenBytes(read);
            if (sinceCheck >= CheckInterval)
            {
                sinceCheck = 0;
                EnsureEnoughFreeSpaceForOperation(0, "Remote-Frame-Upload (laufend)");
            }
        }
    }

    private static void TryPruneEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch
        {
            // Ignore race if another upload just created a child directory
        }
    }

    public async Task<bool> VerifyPublishedArtifactOnDiskAsync(
        string storageDirectory,
        string relativePath,
        string expectedSha256,
        RenderOutputFormat format,
        CancellationToken cancellationToken)
    {
        try
        {
            var fullPath = ResolveInsideJobRoot(storageDirectory, relativePath);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            var header = await ImageHeaderInspector.InspectAsync(fullPath, format, cancellationToken);
            if (!header.IsValid)
            {
                return false;
            }

            var actualSha = await ComputeSha256Async(fullPath, cancellationToken);
            return string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> QuarantinePublishedArtifactAsync(
        string storageDirectory,
        string relativePath,
        string? previewRelativePath,
        string reason,
        CancellationToken cancellationToken)
    {
        var jobRoot = GetJobRootPath(storageDirectory);
        var quarantineDir = Path.Combine(jobRoot, "quarantine");
        var stamp = $"{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}";

        bool TryQuarantine(string relPath)
        {
            try
            {
                var fullPath = ResolveInsideJobRoot(storageDirectory, relPath);
                if (!File.Exists(fullPath))
                {
                    return true;
                }

                Directory.CreateDirectory(quarantineDir);
                var dest = Path.Combine(quarantineDir, $"{stamp}_{Path.GetFileName(fullPath)}");
                File.Move(fullPath, dest, overwrite: true);
                _logger.LogWarning("Datei '{Source}' wegen '{Reason}' nach '{Dest}' in Quarantäne verschoben.", fullPath, reason, dest);
                return !File.Exists(fullPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Quarantäne für '{RelativePath}' fehlgeschlagen (Datei möglicherweise gesperrt).", relPath);
                return false;
            }
        }

        var originalIsolated = string.IsNullOrWhiteSpace(relativePath) || TryQuarantine(relativePath);

        if (originalIsolated &&
            !string.IsNullOrWhiteSpace(previewRelativePath) &&
            !string.Equals(previewRelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
        {
            TryQuarantine(previewRelativePath);
        }

        return Task.FromResult(originalIsolated);
    }

    public bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath)
    {
        try
        {
            var fullPath = ResolveInsideJobRoot(storageDirectory, relativePath);
            return File.Exists(fullPath);
        }
        catch
        {
            return false;
        }
    }

    public Stream OpenArtifactReadStream(string storageDirectory, string relativePath)
    {
        var fullPath = ResolveInsideJobRoot(storageDirectory, relativePath);
        if (!File.Exists(fullPath))
        {
            throw new DomainNotFoundException("Artefaktdatei wurde im Speicher nicht gefunden.");
        }

        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    public Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath)
        => OpenArtifactReadStream(storageDirectory, previewRelativePath);

    public async Task WriteArtifactsZipAsync(
        string storageDirectory,
        IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts,
        Stream destinationStream,
        CancellationToken cancellationToken)
    {
        var ordered = artifacts.OrderBy(a => a.FrameNumber).ToList();
        var resolvedPaths = new List<(string FileName, string FullPath)>(ordered.Count);

        // Pre-verify all registered originals exist before streaming the ZIP so missing files are never silently skipped
        foreach (var (frameNumber, fileName, relativePath) in ordered)
        {
            var fullPath = ResolveInsideJobRoot(storageDirectory, relativePath);
            if (!File.Exists(fullPath))
            {
                throw new DomainConflictException(
                    $"Registriertes Artefakt '{fileName}' (Frame {frameNumber}) fehlt im Speicher. ZIP-Download abgebrochen.");
            }

            resolvedPaths.Add((fileName, fullPath));
        }

        await using var zip = await ZipArchive.CreateAsync(
            destinationStream,
            ZipArchiveMode.Create,
            leaveOpen: true,
            entryNameEncoding: null,
            cancellationToken);

        foreach (var (fileName, fullPath) in resolvedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(fullPath))
            {
                throw new DomainConflictException($"Artefakt '{fileName}' wurde während des ZIP-Downloads entfernt.");
            }

            var entry = zip.CreateEntry(fileName, CompressionLevel.NoCompression);
            await using var entryStream = await entry.OpenAsync(cancellationToken);
            await using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await fileStream.CopyToAsync(entryStream, cancellationToken);
        }
    }

    public IDisposable? TryAcquireDeletionLock(Guid jobId)
    {
        _deletionLocks.AddOrUpdate(jobId, 1, (_, count) => count + 1);
        return new DeletionLockHandle(this, jobId);
    }

    public bool IsDeletionLocked(Guid jobId)
        => _deletionLocks.TryGetValue(jobId, out var count) && count > 0;

    private void ReleaseDeletionLock(Guid jobId)
    {
        _deletionLocks.AddOrUpdate(jobId, 0, (_, count) => Math.Max(0, count - 1));
        if (_deletionLocks.TryGetValue(jobId, out var remaining) && remaining <= 0)
        {
            _deletionLocks.TryRemove(jobId, out _);
        }
    }

    public void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName)
    {
        lock (_diskReservationLock)
        {
            EnsureEnoughFreeSpaceLocked(requiredBytes, operationName);
        }
    }

    private void EnsureEnoughFreeSpaceLocked(long requiredBytes, string operationName)
    {
        var driveRoot = Path.GetPathRoot(_rootAbsolutePath);
        if (string.IsNullOrEmpty(driveRoot))
        {
            return;
        }

        var drive = new DriveInfo(driveRoot);
        var effectiveFree = drive.AvailableFreeSpace - _activeReservedBytes - requiredBytes;
        if (effectiveFree < _options.MinFreeBytes)
        {
            throw new PayloadTooLargeException(
                $"Unzureichender Speicherplatz für '{operationName}'. Verfügbar: {drive.AvailableFreeSpace / (1024 * 1024)} MB, parallel reserviert: {_activeReservedBytes / (1024 * 1024)} MB, Mindestreserve: {_options.MinFreeBytes / (1024 * 1024)} MB.");
        }
    }

    private DiskReservationHandle ReserveDiskSpace(long bytes, string operationName)
    {
        var safeBytes = Math.Max(0, bytes);
        lock (_diskReservationLock)
        {
            EnsureEnoughFreeSpaceLocked(safeBytes, operationName);
            _activeReservedBytes += safeBytes;
        }

        return new DiskReservationHandle(this, safeBytes);
    }

    private void ReleaseDiskSpace(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_diskReservationLock)
        {
            _activeReservedBytes = Math.Max(0, _activeReservedBytes - bytes);
        }
    }

    private sealed class DiskReservationHandle(LocalJobStorage owner, long initialReservedBytes) : IDisposable
    {
        private long _remainingReservedBytes = initialReservedBytes;
        private readonly Lock _handleLock = new();

        /// <summary>
        /// Decrements the outstanding reservation as bytes are physically written to disk so
        /// already-written data is never double-counted against AvailableFreeSpace.
        /// </summary>
        public void ConsumeWrittenBytes(long writtenDelta)
        {
            if (writtenDelta <= 0)
            {
                return;
            }

            long toRelease;
            lock (_handleLock)
            {
                if (_remainingReservedBytes <= 0)
                {
                    return;
                }

                toRelease = Math.Min(_remainingReservedBytes, writtenDelta);
                _remainingReservedBytes -= toRelease;
            }

            owner.ReleaseDiskSpace(toRelease);
        }

        public void Dispose()
        {
            long leftover;
            lock (_handleLock)
            {
                leftover = _remainingReservedBytes;
                _remainingReservedBytes = 0;
            }

            owner.ReleaseDiskSpace(leftover);
        }
    }

    public long GetJobDiskUsageBytes(string storageDirectory)
    {
        var jobRoot = GetJobRootPath(storageDirectory);
        if (!Directory.Exists(jobRoot))
        {
            return 0;
        }

        return CalculateDirectoryBytes(jobRoot);
    }

    public Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            return Task.CompletedTask;
        }

        var jobRoot = GetJobRootPath(storageDirectory);
        TryDeleteDirectory(jobRoot);
        return Task.CompletedTask;
    }

    public string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId)
        => Path.Combine(GetJobRootPath(storageDirectory), "validation", validationAttemptId.ToString("N"));

    public Task CommitSceneRevisionAsync(
        string storageDirectory,
        int committedRevision,
        bool removeLegacySceneTree = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory) || committedRevision <= 0)
        {
            return Task.CompletedTask;
        }

        var jobRoot = GetJobRootPath(storageDirectory);
        var packageRoot = Path.Combine(jobRoot, "package");
        if (Directory.Exists(packageRoot))
        {
            // CRITICAL: Only delete revisions STRICTLY OLDER (< committedRevision)!
            // Never delete >= committedRevision so a delayed post-commit cleanup from an earlier upload
            // can NEVER destroy a newer concurrent upload's revision.
            foreach (var revDir in Directory.EnumerateDirectories(packageRoot, "rev_*"))
            {
                var name = Path.GetFileName(revDir);
                if (TryParseRevisionFolderNumber(name, out var revNum) && revNum < committedRevision)
                {
                    TryDeleteDirectory(revDir);
                }
            }
        }

        if (removeLegacySceneTree)
        {
            var legacySceneDir = Path.Combine(jobRoot, "scene");
            if (Directory.Exists(legacySceneDir))
            {
                TryDeleteDirectory(legacySceneDir);
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteSceneRevisionAsync(
        string storageDirectory,
        int uncommittedRevision,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory) || uncommittedRevision <= 0)
        {
            return Task.CompletedTask;
        }

        var revDir = Path.Combine(GetJobRootPath(storageDirectory), "package", $"rev_{uncommittedRevision}");
        TryDeleteDirectory(revDir);
        return Task.CompletedTask;
    }

    public async Task<string?> ReconcileSceneRevisionsOnStartupAsync(
        string storageDirectory,
        int committedRevision,
        string? activePackageRelativePath,
        string? activePackageSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            return null;
        }

        var jobRoot = GetJobRootPath(storageDirectory);
        var packageRoot = Path.Combine(jobRoot, "package");

        // Executed strictly during Startup-Recovery BEFORE HTTP accepts uploads:
        // remove both superseded older revisions (< committedRevision) and crashed uncommitted revisions (> committedRevision).
        if (Directory.Exists(packageRoot))
        {
            if (committedRevision > 0)
            {
                var keepFolder = $"rev_{committedRevision}";
                foreach (var revDir in Directory.EnumerateDirectories(packageRoot, "rev_*"))
                {
                    var name = Path.GetFileName(revDir);
                    if (!string.Equals(name, keepFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteDirectory(revDir);
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(activePackageRelativePath))
            {
                foreach (var revDir in Directory.EnumerateDirectories(packageRoot, "rev_*"))
                {
                    TryDeleteDirectory(revDir);
                }
            }
        }

        // If the job already has a durably migrated/committed immutable package on disk,
        // VERIFY its SHA-256 checksum BEFORE purging any leftover legacy scene/ tree!
        // If the migrated package is corrupted or mismatched, preserve scene/ so the last intact copy is never lost.
        if (committedRevision > 0 &&
            !string.IsNullOrWhiteSpace(activePackageRelativePath) &&
            !string.IsNullOrWhiteSpace(activePackageSha256))
        {
            var pkgAbs = ResolveInsideJobRoot(storageDirectory, activePackageRelativePath);
            var legacySceneDir = Path.Combine(jobRoot, "scene");
            if (File.Exists(pkgAbs) && Directory.Exists(legacySceneDir))
            {
                var actualSha = await ComputeSha256Async(pkgAbs, cancellationToken);
                if (string.Equals(actualSha, activePackageSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(legacySceneDir);
                }
                else
                {
                    var integrityError =
                        $"Integritätsfehler beim Wiederanlauf: Das migrierte Szenenpaket '{activePackageRelativePath}' weicht von der registrierten SHA-256-Prüfsumme ab (erwartet: {activePackageSha256}, tatsächlich: {actualSha}). Das ursprüngliche Legacy-Szenenverzeichnis wurde beibehalten.";
                    _logger.LogError("{IntegrityError}", integrityError);
                    return integrityError;
                }
            }
        }

        return null;
    }

    private static bool TryParseRevisionFolderNumber(string folderName, out int revision)
    {
        revision = 0;
        if (!folderName.StartsWith("rev_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return int.TryParse(
            folderName.AsSpan(4),
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out revision);
    }

    public Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken)
    {
        var dir = Path.Combine(GetJobRootPath(storageDirectory), "attempts", $"{taskId:N}_{attemptId:N}");
        TryDeleteDirectory(dir);
        return Task.CompletedTask;
    }

    public Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            return Task.CompletedTask;
        }

        TryDeleteDirectory(GetValidationAttemptDirectory(storageDirectory, validationAttemptId));
        return Task.CompletedTask;
    }

    public Task CleanupOrphanLocalWorkDirectoriesAsync(
        string storageDirectory,
        IReadOnlySet<Guid> activeRenderAttemptIds,
        IReadOnlySet<Guid> activeValidationAttemptIds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            return Task.CompletedTask;
        }

        var jobRoot = GetJobRootPath(storageDirectory);

        // 1. Orphan local validation directories (including any legacy random-GUID directories)
        var validationRoot = Path.Combine(jobRoot, "validation");
        if (Directory.Exists(validationRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(validationRoot))
            {
                var name = Path.GetFileName(dir);
                if (!Guid.TryParseExact(name, "N", out var parsedValId) || !activeValidationAttemptIds.Contains(parsedValId))
                {
                    TryDeleteDirectory(dir);
                }
            }
        }

        // 2. Orphan staging directories left behind by mid-upload process crashes
        var stagingRoot = Path.Combine(jobRoot, "staging");
        if (Directory.Exists(stagingRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(stagingRoot))
            {
                TryDeleteDirectory(dir);
            }
        }

        // 3. Orphan local render attempt directories (preserves logs/ which lives separately under jobRoot/logs)
        var attemptsRoot = Path.Combine(jobRoot, "attempts");
        if (Directory.Exists(attemptsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(attemptsRoot))
            {
                var name = Path.GetFileName(dir);
                var sep = name.IndexOf('_');
                var isActive = sep > 0
                    && Guid.TryParseExact(name[(sep + 1)..], "N", out var parsedAttemptId)
                    && activeRenderAttemptIds.Contains(parsedAttemptId);
                if (!isActive)
                {
                    TryDeleteDirectory(dir);
                }
            }
        }

        return Task.CompletedTask;
    }

    public async Task<string> ReadLogFileAsync(
        string storageDirectory,
        string logRelativePath,
        int maxLines = 1000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(logRelativePath))
        {
            return string.Empty;
        }

        var fullPath = Path.IsPathRooted(logRelativePath)
            ? logRelativePath
            : ResolveInsideJobRoot(storageDirectory, logRelativePath);

        if (!File.Exists(fullPath))
        {
            return string.Empty;
        }

        var lines = new Queue<string>(Math.Min(maxLines, 2000));
        await using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        using var reader = new StreamReader(fs);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (lines.Count >= maxLines)
            {
                lines.Dequeue();
            }

            lines.Enqueue(line);
        }

        return string.Join(Environment.NewLine, lines);
    }

    public StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount)
    {
        long totalBytes = 0;
        long freeBytes = 0;
        var driveRoot = Path.GetPathRoot(_rootAbsolutePath);
        if (!string.IsNullOrEmpty(driveRoot))
        {
            var drive = new DriveInfo(driveRoot);
            totalBytes = drive.TotalSize;
            freeBytes = drive.AvailableFreeSpace;
        }

        return new StorageStatusDto(
            _rootAbsolutePath,
            totalBytes,
            freeBytes,
            totalJobBytes,
            _options.MinFreeBytes,
            _options.RetentionDays,
            eligibleCleanupCount);
    }

    private string ResolveInsideJobRoot(string storageDirectory, string relativePath)
    {
        var normalized = SafeZipExtractor.ValidateAndNormalizeRelativePath(relativePath);
        var jobRoot = GetJobRootPath(storageDirectory);
        var full = Path.GetFullPath(Path.Combine(jobRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = jobRoot.EndsWith(Path.DirectorySeparatorChar)
            ? jobRoot
            : jobRoot + Path.DirectorySeparatorChar;

        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainValidationException("Pfad liegt außerhalb des Job-Speicherverzeichnisses.");
        }

        return full;
    }

    private static string SanitizeSingleBlendFileName(string fileName)
    {
        var nameOnly = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(nameOnly))
        {
            return "scene.blend";
        }

        try
        {
            return SafeZipExtractor.ValidateAndNormalizeRelativePath(nameOnly);
        }
        catch
        {
            return "scene.blend";
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
    {
        const int bufferSize = 1024 * 1024; // 1 MiB sequential chunks avoid 4 KiB async IOCP overhead on multi-GB .blend files
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize,
            FileOptions.SequentialScan | FileOptions.Asynchronous);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[bufferSize];
        int bytesRead;
        while ((bytesRead = await fs.ReadAsync(buffer, cancellationToken)) > 0)
        {
            hasher.AppendData(buffer, 0, bytesRead);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static long CalculateDirectoryBytes(string path)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // Ignore transient file races during active render
                }
            }
        }
        catch
        {
            // Ignore transient directory access races
        }

        return total;
    }

    private void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Verzeichnis {Path} konnte nicht vollständig gelöscht werden.", path);
        }
    }

    private sealed class DeletionLockHandle(LocalJobStorage owner, Guid jobId) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseDeletionLock(jobId);
            }
        }
    }
}
