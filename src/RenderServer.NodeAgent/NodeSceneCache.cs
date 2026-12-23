using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Domain.Enums;
using RenderServer.Execution.Storage;

namespace RenderServer.NodeAgent;

public sealed record MaterializedScene(string SceneFileAbsolutePath, IDisposable CacheLease) : IDisposable
{
    public void Dispose() => CacheLease.Dispose();
}

/// <summary>
/// Content-addressed local scene cache for RenderServer.NodeAgent.
/// Stores SingleBlend files under a canonical name (cache/&lt;sha256&gt;/scene.blend) and materializes
/// the job's original filename inside the attempt's work directory via hardlink/copy so identical
/// .blend contents with different filenames share one cached download cleanly.
/// </summary>
public sealed class NodeSceneCache
{
    private readonly NodeAgentOptions _options;
    private readonly ILogger<NodeSceneCache> _logger;
    private readonly string _cacheRoot;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _hashLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _activeRefs = new(StringComparer.OrdinalIgnoreCase);

    public NodeSceneCache(IOptions<NodeAgentOptions> options, ILogger<NodeSceneCache> logger)
    {
        _options = options.Value;
        _logger = logger;
        _cacheRoot = Path.GetFullPath(_options.CacheDirectory);
        Directory.CreateDirectory(_cacheRoot);
    }

    public async Task<MaterializedScene> EnsureAndMaterializeAsync(
        ScenePackageType packageType,
        string sha256,
        string entryRelativePath,
        string attemptWorkDir,
        Func<string, CancellationToken, Task> downloadToFileAsync,
        CancellationToken cancellationToken)
    {
        var normalizedSha = sha256.Trim().ToLowerInvariant();
        if (normalizedSha.Length != 64 || !normalizedSha.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException($"Ungültiger Szenen-SHA-256 '{sha256}'.");
        }

        var hashLock = _hashLocks.GetOrAdd(normalizedSha, _ => new SemaphoreSlim(1, 1));
        await hashLock.WaitAsync(cancellationToken);
        try
        {
            var entryDir = Path.Combine(_cacheRoot, normalizedSha);
            var readyMarker = Path.Combine(entryDir, ".ready");

            var shortSha = normalizedSha[..12];
            if (!File.Exists(readyMarker))
            {
                _logger.LogInformation("[Cache] Miss ({Sha}…) – lade Szenenpaket ({Type}) vom Controller herunter...", shortSha, packageType);
                EvictIfNeeded(excludeHash: normalizedSha);

                var stageDir = Path.Combine(_cacheRoot, $".tmp_{Guid.NewGuid():N}"[..13]);
                Directory.CreateDirectory(stageDir);
                try
                {
                    var downloadFile = Path.Combine(stageDir, packageType == ScenePackageType.ZipArchive ? "package.zip" : "scene.blend");
                    await downloadToFileAsync(downloadFile, cancellationToken);

                    var fileSizeMb = new FileInfo(downloadFile).Length / (1024.0 * 1024.0);
                    _logger.LogInformation("[Cache] Prüfe SHA-256-Prüfsumme ({Mb:F1} MB)...", fileSizeMb);
                    var hashSw = Stopwatch.StartNew();
                    var actualSha = await ComputeSha256Async(downloadFile, cancellationToken);
                    hashSw.Stop();
                    if (!string.Equals(actualSha, normalizedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Szenen-Download SHA-256-Abweichung (erwartet: {normalizedSha}, erhalten: {actualSha}).");
                    }

                    _logger.LogInformation("[Cache] SHA-256 verifiziert ({Sha}…) in {Sec:F1} s.", shortSha, hashSw.Elapsed.TotalSeconds);

                    if (packageType == ScenePackageType.SingleBlend)
                    {
                        var (validBlend, err) = await BlendFileValidator.ValidateBlendFileAsync(downloadFile, cancellationToken);
                        if (!validBlend)
                        {
                            throw new InvalidOperationException($"Heruntergeladene .blend-Datei ist ungültig: {err}");
                        }
                    }
                    else
                    {
                        _logger.LogInformation("[Cache] Entpacke ZIP-Szenenpaket...");
                        var extractSw = Stopwatch.StartNew();
                        var extractedDir = Path.Combine(stageDir, "extracted");
                        var extracted = await SafeZipExtractor.ExtractAsync(
                            downloadFile,
                            extractedDir,
                            _options.MaxArchiveEntries,
                            _options.MaxExtractedBytes,
                            cancellationToken: cancellationToken);
                        File.Delete(downloadFile);
                        extractSw.Stop();
                        _logger.LogInformation("[Cache] ZIP entpackt ({Count} Dateien in {Sec:F1} s).", extracted.EntryCount, extractSw.Elapsed.TotalSeconds);
                    }

                    await File.WriteAllTextAsync(Path.Combine(stageDir, ".ready"), DateTime.UtcNow.ToString("O"), cancellationToken);

                    await CommitStageDirectoryAsync(stageDir, entryDir, cancellationToken);
                    _logger.LogInformation("[Cache] Szenenpaket {Sha}… im lokalen Cache gespeichert.", shortSha);
                }
                catch
                {
                    TryDeleteDirectory(stageDir);
                    throw;
                }
            }
            else
            {
                _logger.LogInformation("[Cache] Treffer ({Sha}…) – nutze zwischengespeicherte Szene.", shortSha);
            }

            // Touch LRU marker & increment active refcount while still inside hashLock
            try
            {
                await File.WriteAllTextAsync(Path.Combine(entryDir, ".last_used"), DateTime.UtcNow.ToString("O"), cancellationToken);
            }
            catch
            {
                // Non-fatal
            }

            _activeRefs.AddOrUpdate(normalizedSha, 1, (_, count) => count + 1);
            var lease = new CacheLeaseHandle(this, normalizedSha);

            try
            {
                if (packageType == ScenePackageType.SingleBlend)
                {
                    var canonicalBlend = Path.Combine(entryDir, "scene.blend");
                    if (!File.Exists(canonicalBlend))
                    {
                        throw new FileNotFoundException("Kanonische Cache-Datei scene.blend fehlt.", canonicalBlend);
                    }

                    var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(entryRelativePath) ? "scene.blend" : entryRelativePath);
                    var normalizedName = SafeZipExtractor.ValidateAndNormalizeRelativePath(safeFileName);
                    var inputDir = Path.Combine(attemptWorkDir, "input");
                    Directory.CreateDirectory(inputDir);
                    var materializedPath = Path.Combine(inputDir, normalizedName);

                    if (File.Exists(materializedPath))
                    {
                        File.Delete(materializedPath);
                    }

                    var copySw = Stopwatch.StartNew();
                    File.Copy(canonicalBlend, materializedPath, overwrite: true);
                    copySw.Stop();
                    var blendMb = new FileInfo(materializedPath).Length / (1024.0 * 1024.0);
                    _logger.LogInformation("[Cache] Arbeitskopie bereitgestellt: {File} ({Mb:F1} MB in {Sec:F1} s).", normalizedName, blendMb, copySw.Elapsed.TotalSeconds);

                    return new MaterializedScene(materializedPath, lease);
                }
                else
                {
                    var normalizedEntry = SafeZipExtractor.ValidateAndNormalizeRelativePath(entryRelativePath);
                    var extractedRoot = Path.Combine(entryDir, "extracted");
                    var resolved = Path.GetFullPath(Path.Combine(extractedRoot, normalizedEntry.Replace('/', Path.DirectorySeparatorChar)));
                    var rootWithSep = extractedRoot.EndsWith(Path.DirectorySeparatorChar)
                        ? extractedRoot
                        : extractedRoot + Path.DirectorySeparatorChar;
                    if (!resolved.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !File.Exists(resolved))
                    {
                        throw new FileNotFoundException($"Hauptszene '{entryRelativePath}' wurde im entpackten Cache nicht gefunden.", resolved);
                    }

                    return new MaterializedScene(resolved, lease);
                }
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        finally
        {
            hashLock.Release();
        }
    }

    public bool HasCachedPackage(string sha256)
    {
        var normalized = sha256.Trim().ToLowerInvariant();
        return File.Exists(Path.Combine(_cacheRoot, normalized, ".ready"));
    }

    public void EvictIfNeeded(string? excludeHash = null)
    {
        try
        {
            CleanupStaleTempDirectories();

            var maxCacheBytes = (long)(_options.MaxCacheSizeGb * 1024 * 1024 * 1024);
            var minFreeBytes = (long)(_options.MinFreeDiskSpaceGb * 1024 * 1024 * 1024);

            var entries = Directory.EnumerateDirectories(_cacheRoot)
                .Select(dir => new
                {
                    Path = dir,
                    Hash = Path.GetFileName(dir),
                    LastUsed = GetLastUsedUtc(dir),
                    SizeBytes = CalculateDirSize(dir)
                })
                .Where(e => !e.Hash.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.LastUsed)
                .ToList();

            var totalCacheBytes = entries.Sum(e => e.SizeBytes);

            foreach (var entry in entries)
            {
                var freeBytes = GetFreeBytes(_cacheRoot);
                if (totalCacheBytes <= maxCacheBytes && freeBytes >= minFreeBytes)
                {
                    break;
                }

                if (string.Equals(entry.Hash, excludeHash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_activeRefs.TryGetValue(entry.Hash, out var refs) && refs > 0)
                {
                    continue;
                }

                TryDeleteDirectory(entry.Path);
                totalCacheBytes -= entry.SizeBytes;
                _logger.LogInformation("Szenen-Cache LRU-Bereinigung: Eintrag {Hash} ({Mb} MB) entfernt.", entry.Hash, entry.SizeBytes / (1024 * 1024));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Fehler bei Szenen-Cache-Bereinigung.");
        }
    }

    private void ReleaseRef(string hash)
    {
        _activeRefs.AddOrUpdate(hash, 0, (_, count) => Math.Max(0, count - 1));
    }

    private static DateTime GetLastUsedUtc(string dir)
    {
        var marker = Path.Combine(dir, ".last_used");
        if (File.Exists(marker))
        {
            return File.GetLastWriteTimeUtc(marker);
        }

        return Directory.GetLastWriteTimeUtc(dir);
    }

    private static long CalculateDirSize(string dir)
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }

        return total;
    }

    private static long GetFreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root))
            {
                return new DriveInfo(root).AvailableFreeSpace;
            }
        }
        catch { }

        return long.MaxValue;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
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
        while ((bytesRead = await fs.ReadAsync(buffer, ct)) > 0)
        {
            hasher.AppendData(buffer, 0, bytesRead);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private async Task CommitStageDirectoryAsync(string stageDir, string entryDir, CancellationToken cancellationToken)
    {
        int[] retryDelaysMs = [100, 250, 500, 750, 1000, 1500];
        Exception? lastError = null;

        for (var attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (Directory.Exists(entryDir))
                {
                    TryDeleteDirectory(entryDir);
                }

                Directory.Move(stageDir, entryDir);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                lastError = ex;
                if (attempt < retryDelaysMs.Length)
                {
                    _logger.LogDebug(
                        ex,
                        "Cache-Verzeichnis {StageDir} konnte nicht sofort verschoben werden (Versuch {Attempt}/{Max}). Neuer Versuch nach {DelayMs} ms.",
                        stageDir,
                        attempt + 1,
                        retryDelaysMs.Length + 1,
                        retryDelaysMs[attempt]);
                    await Task.Delay(retryDelaysMs[attempt], cancellationToken);
                }
            }
        }

        // Fallback when Windows Defender / Search Indexer keeps a read handle on stageDir:
        // copy all files except .ready into entryDir, then write .ready last as the commit marker.
        _logger.LogWarning(
            lastError,
            "Atomares Verschieben von {StageDir} nach {EntryDir} fehlgeschlagen (häufig durch Windows Defender oder Indexdienst in Downloads/Benutzerordnern). Fallback auf Kopier-Commit.",
            stageDir,
            entryDir);

        if (Directory.Exists(entryDir))
        {
            TryDeleteDirectory(entryDir);
        }

        CopyDirectoryExcludingReadyMarker(stageDir, entryDir);
        await File.WriteAllTextAsync(Path.Combine(entryDir, ".ready"), DateTime.UtcNow.ToString("O"), cancellationToken);
        TryDeleteDirectory(stageDir);
    }

    private static void CopyDirectoryExcludingReadyMarker(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, subDir);
            Directory.CreateDirectory(Path.Combine(destinationDir, rel));
        }

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            if (string.Equals(rel, ".ready", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var targetFile = Path.Combine(destinationDir, rel);
            var parent = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(file, targetFile, overwrite: true);
        }
    }

    private void CleanupStaleTempDirectories()
    {
        try
        {
            var cutoffUtc = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in Directory.EnumerateDirectories(_cacheRoot, ".tmp_*"))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoffUtc)
                    {
                        TryDeleteDirectory(dir);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }

    private sealed class CacheLeaseHandle(NodeSceneCache owner, string hash) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseRef(hash);
            }
        }
    }
}
