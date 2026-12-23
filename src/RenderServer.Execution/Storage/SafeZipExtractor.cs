using System.IO.Compression;
using RenderServer.Domain.Exceptions;

namespace RenderServer.Execution.Storage;

public sealed record ZipExtractionResult(long TotalExtractedBytes, int EntryCount, IReadOnlyList<string> BlendCandidates);

public static class SafeZipExtractor
{
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static async Task<ZipExtractionResult> ExtractAsync(
        string zipFilePath,
        string destinationDirectory,
        int maxArchiveEntries,
        long maxExtractedBytes,
        Action<long>? onProgressBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var normalizedRoot = Path.GetFullPath(destinationDirectory);
        var rootWithSeparator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blendCandidates = new List<string>();
        long totalExtractedBytes = 0;
        long bytesSinceLastCheck = 0;
        const long CheckIntervalBytes = 4L * 1024 * 1024;
        var entryCount = 0;

        await using var zipStream = new FileStream(zipFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            entryCount++;
            if (entryCount > maxArchiveEntries)
            {
                throw new DomainValidationException(
                    $"Das Archiv überschreitet das Limit von {maxArchiveEntries} Einträgen.");
            }

            ValidateEntryMetadata(entry);

            var normalizedRelative = ValidateAndNormalizeRelativePath(entry.FullName);
            var isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            if (string.IsNullOrEmpty(normalizedRelative))
            {
                if (isDirectory)
                {
                    continue;
                }

                throw new DomainValidationException("Archiv enthält einen leeren Dateinamen.");
            }

            if (!seenPaths.Add(normalizedRelative))
            {
                throw new DomainValidationException(
                    $"Archiv enthält doppelte oder sich nur in Groß-/Kleinschreibung unterscheidende Pfade: '{normalizedRelative}'.");
            }

            var targetPath = Path.GetFullPath(Path.Combine(normalizedRoot, normalizedRelative.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                throw new DomainValidationException($"Ungültiger Archivpfad außerhalb des Zielverzeichnisses: '{entry.FullName}'.");
            }

            if (isDirectory)
            {
                Directory.CreateDirectory(targetPath);
                EnsureNotReparsePoint(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
                EnsureNoReparsePointsUpToRoot(parentDir, normalizedRoot);
            }

            await using (var entryStream = entry.Open())
            await using (var output = new FileStream(
                targetPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await entryStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    totalExtractedBytes += read;
                    bytesSinceLastCheck += read;
                    if (totalExtractedBytes > maxExtractedBytes)
                    {
                        throw new PayloadTooLargeException(
                            $"Entpacktes Archiv überschreitet das Limit von {maxExtractedBytes / (1024 * 1024)} MB.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                    if (onProgressBytesWritten is not null && bytesSinceLastCheck >= CheckIntervalBytes)
                    {
                        bytesSinceLastCheck = 0;
                        onProgressBytesWritten(totalExtractedBytes);
                    }
                }
            }

            if (normalizedRelative.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
            {
                var (isValid, error) = await BlendFileValidator.ValidateBlendFileAsync(targetPath, cancellationToken);
                if (isValid)
                {
                    blendCandidates.Add(normalizedRelative);
                }
                else
                {
                    throw new DomainValidationException(
                        $"Ungültige .blend-Datei im Archiv '{normalizedRelative}': {error}");
                }
            }
        }

        blendCandidates.Sort(StringComparer.OrdinalIgnoreCase);
        return new ZipExtractionResult(totalExtractedBytes, entryCount, blendCandidates);
    }

    private static void ValidateEntryMetadata(ZipArchiveEntry entry)
    {
        // Reject Unix symlinks (mode 0120000 in upper 16 bits of ExternalAttributes)
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixMode == 0xA000)
        {
            throw new DomainValidationException($"Symbolische Links im Archiv sind nicht erlaubt: '{entry.FullName}'.");
        }

        // Reject Windows reparse points (0x0400 in lower 16 bits)
        var dosAttr = entry.ExternalAttributes & 0xFFFF;
        if ((dosAttr & 0x0400) != 0)
        {
            throw new DomainValidationException($"Reparse Points im Archiv sind nicht erlaubt: '{entry.FullName}'.");
        }
    }

    public static string ValidateAndNormalizeRelativePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new DomainValidationException("Archiv enthält einen leeren Pfad.");
        }

        if (rawPath.Contains('\0'))
        {
            throw new DomainValidationException("Archivpfad enthält unzulässige Null-Bytes.");
        }

        if (rawPath.StartsWith('/') || rawPath.StartsWith('\\') || rawPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new DomainValidationException($"Absolute oder UNC-Pfade sind nicht erlaubt: '{rawPath}'.");
        }

        if (rawPath.Contains(':'))
        {
            throw new DomainValidationException($"Laufwerksangaben oder alternative Datenströme sind nicht erlaubt: '{rawPath}'.");
        }

        var parts = rawPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var normalizedSegments = new List<string>(parts.Length);

        foreach (var segment in parts)
        {
            if (segment is "." or "..")
            {
                throw new DomainValidationException($"Relative Pfadsegmente ('.' / '..') sind nicht erlaubt: '{rawPath}'.");
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                throw new DomainValidationException($"Ungültiges Pfadsegment (endet mit Punkt oder Leerzeichen): '{rawPath}'.");
            }

            var baseName = segment.Split('.')[0];
            if (ReservedWindowsNames.Contains(baseName))
            {
                throw new DomainValidationException($"Reservierter Windows-Dateiname nicht erlaubt: '{rawPath}'.");
            }

            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new DomainValidationException($"Ungültige Zeichen im Archivpfad: '{rawPath}'.");
            }

            normalizedSegments.Add(segment);
        }

        return string.Join('/', normalizedSegments);
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new DomainValidationException($"Reparse Point erkannt und abgelehnt: '{path}'.");
        }
    }

    private static void EnsureNoReparsePointsUpToRoot(string directory, string root)
    {
        var current = Path.GetFullPath(directory);
        while (current.Length >= root.Length && current.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(current))
            {
                EnsureNotReparsePoint(current);
            }

            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current)
            {
                break;
            }

            current = parent;
        }
    }
}
