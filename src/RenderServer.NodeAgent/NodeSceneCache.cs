using System.Collections.Concurrent;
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

            if (!File.Exists(readyMarker))
            {
                EvictIfNeeded(excludeHash: normalizedSha);

                var stageDir = Path.Combine(_cacheRoot, $".tmp_{normalizedSha}_{Guid.NewGuid():N}");
                Directory.CreateDirectory(stageDir);
                try
                {
                    var downloadFile = Path.Combine(stageDir, packageType == ScenePackageType.ZipArchive ? "package.zip" : "scene.blend");
                    await downloadToFileAsync(downloadFile, cancellationToken);

                    var actualSha = await ComputeSha256Async(downloadFile, cancellationToken);
                    if (!string.Equals(actualSha, normalizedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Szenen-Download SHA-256-Abweichung (erwartet: {normalizedSha}, erhalten: {actualSha}).");
                    }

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
                        var extractedDir = Path.Combine(stageDir, "extracted");
                        await SafeZipExtractor.ExtractAsync(
                            downloadFile,
                            extractedDir,
                            _options.MaxArchiveEntries,
                            _options.MaxExtractedBytes,
                            cancellationToken: cancellationToken);
                        File.Delete(downloadFile);
                    }

                    await File.WriteAllTextAsync(Path.Combine(stageDir, ".ready"), DateTime.UtcNow.ToString("O"), cancellationToken);

                    if (Directory.Exists(entryDir))
                    {
                        TryDeleteDirectory(entryDir);
                    }

                    Directory.Move(stageDir, entryDir);
                }
                catch
                {
                    TryDeleteDirectory(stageDir);
                    throw;
                }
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

                    File.Copy(canonicalBlend, materializedPath, overwrite: true);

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
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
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
