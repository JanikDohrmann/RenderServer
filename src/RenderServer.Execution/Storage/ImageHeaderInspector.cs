using System.Buffers.Binary;
using System.Text;
using RenderServer.Domain.Enums;

namespace RenderServer.Execution.Storage;

public sealed record ImageHeaderResult(bool IsValid, int Width, int Height, string? ErrorMessage);

public static class ImageHeaderInspector
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] ExrMagic = [0x76, 0x2F, 0x31, 0x01];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static async Task<ImageHeaderResult> InspectAsync(
        string filePath,
        RenderOutputFormat expectedFormat,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            if (fs.Length == 0)
            {
                return new ImageHeaderResult(false, 0, 0, "Ausgabedatei ist leer.");
            }

            return expectedFormat switch
            {
                RenderOutputFormat.Png => await InspectPngFullAsync(fs, cancellationToken),
                RenderOutputFormat.OpenExr => await InspectExrFullAsync(fs, cancellationToken),
                _ => new ImageHeaderResult(false, 0, 0, $"Unbekanntes Format: {expectedFormat}")
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ImageHeaderResult(false, 0, 0, $"Datei konnte nicht gelesen werden: {ex.Message}");
        }
    }

    /// <summary>
    /// Full PNG structural and CRC-32 validation: verifies signature, IHDR, every chunk's length and CRC-32,
    /// presence of at least one IDAT chunk, and a complete IEND terminator so truncated or corrupted files are rejected.
    /// </summary>
    private static async Task<ImageHeaderResult> InspectPngFullAsync(Stream stream, CancellationToken cancellationToken)
    {
        var sig = new byte[8];
        if (!await ReadExactAsync(stream, sig, cancellationToken) || !sig.AsSpan().SequenceEqual(PngSignature))
        {
            return new ImageHeaderResult(false, 0, 0, "Ungültige PNG-Signatur.");
        }

        var chunkHeader = new byte[8];
        var crcBytes = new byte[4];
        var scratch = new byte[65536];

        var width = 0;
        var height = 0;
        var seenIhdr = false;
        var seenIdat = false;
        var seenIend = false;

        while (true)
        {
            var headerRead = await ReadUpToAsync(stream, chunkHeader, cancellationToken);
            if (headerRead == 0)
            {
                break;
            }

            if (headerRead < 8)
            {
                return new ImageHeaderResult(false, 0, 0, "PNG ist mitten im Chunk-Header abgeschnitten.");
            }

            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(chunkHeader.AsSpan(0, 4));
            if (chunkLength > int.MaxValue)
            {
                return new ImageHeaderResult(false, 0, 0, "Ungültige PNG-Chunk-Länge.");
            }

            var chunkType = Encoding.ASCII.GetString(chunkHeader, 4, 4);
            var crc = UpdateCrc32(0xFFFFFFFFu, chunkHeader.AsSpan(4, 4));

            if (!seenIhdr)
            {
                if (chunkType != "IHDR" || chunkLength != 13)
                {
                    return new ImageHeaderResult(false, 0, 0, "PNG IHDR-Chunk fehlt oder ist ungültig.");
                }

                var ihdrData = new byte[13];
                if (!await ReadExactAsync(stream, ihdrData, cancellationToken))
                {
                    return new ImageHeaderResult(false, 0, 0, "PNG IHDR-Daten abgeschnitten.");
                }

                crc = UpdateCrc32(crc, ihdrData);
                width = BinaryPrimitives.ReadInt32BigEndian(ihdrData.AsSpan(0, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(ihdrData.AsSpan(4, 4));
                if (width <= 0 || height <= 0)
                {
                    return new ImageHeaderResult(false, 0, 0, $"Ungültige PNG-Auflösung: {width}x{height}.");
                }

                seenIhdr = true;
            }
            else
            {
                if (chunkType == "IDAT")
                {
                    seenIdat = true;
                }
                else if (chunkType == "IEND")
                {
                    if (chunkLength != 0)
                    {
                        return new ImageHeaderResult(false, 0, 0, "PNG IEND-Chunk hat ungültige Länge.");
                    }

                    seenIend = true;
                }

                var remaining = (long)chunkLength;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(scratch.Length, remaining);
                    if (!await ReadExactAsync(stream, scratch, 0, toRead, cancellationToken))
                    {
                        return new ImageHeaderResult(false, 0, 0, $"PNG-Datei ist innerhalb von Chunk '{chunkType}' abgeschnitten.");
                    }

                    crc = UpdateCrc32(crc, scratch.AsSpan(0, toRead));
                    remaining -= toRead;
                }
            }

            if (!await ReadExactAsync(stream, crcBytes, cancellationToken))
            {
                return new ImageHeaderResult(false, 0, 0, $"PNG-CRC für Chunk '{chunkType}' fehlt (Datei abgeschnitten).");
            }

            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(crcBytes);
            var actualCrc = crc ^ 0xFFFFFFFFu;
            if (actualCrc != expectedCrc)
            {
                return new ImageHeaderResult(false, 0, 0, $"PNG-Prüfsummenfehler (CRC-32) in Chunk '{chunkType}'.");
            }

            if (seenIend)
            {
                break;
            }
        }

        if (!seenIhdr)
        {
            return new ImageHeaderResult(false, 0, 0, "PNG enthält keinen IHDR-Chunk.");
        }

        if (!seenIdat)
        {
            return new ImageHeaderResult(false, 0, 0, "PNG enthält keine Bilddaten (IDAT).");
        }

        if (!seenIend)
        {
            return new ImageHeaderResult(false, 0, 0, "PNG ist unvollständig (IEND-Chunk fehlt).");
        }

        return new ImageHeaderResult(true, width, height, null);
    }

    /// <summary>
    /// Full OpenEXR header + scanline offset table + final chunk bounds validation so truncated EXRs are rejected.
    /// </summary>
    private static async Task<ImageHeaderResult> InspectExrFullAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var headerProbeLen = (int)Math.Min(stream.Length, 131072);
        var buf = new byte[headerProbeLen];
        if (!await ReadExactAsync(stream, buf, cancellationToken))
        {
            return new ImageHeaderResult(false, 0, 0, "EXR-Header unvollständig.");
        }

        if (buf.Length < 10 || !buf.AsSpan(0, 4).SequenceEqual(ExrMagic))
        {
            return new ImageHeaderResult(false, 0, 0, "Ungültige OpenEXR-Signatur.");
        }

        var versionField = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
        var isTiled = (versionField & 0x200) != 0;
        var isMultiPart = (versionField & 0x1000) != 0;

        int? width = null;
        int? height = null;
        byte? compression = null;
        var headerEndOffset = -1;

        var offset = 8;
        while (offset < buf.Length)
        {
            if (buf[offset] == 0)
            {
                headerEndOffset = offset + 1;
                break;
            }

            var nameEnd = Array.IndexOf(buf, (byte)0, offset);
            if (nameEnd < 0)
            {
                break;
            }

            var name = Encoding.ASCII.GetString(buf, offset, nameEnd - offset);
            offset = nameEnd + 1;

            var typeEnd = Array.IndexOf(buf, (byte)0, offset);
            if (typeEnd < 0 || typeEnd + 5 > buf.Length)
            {
                break;
            }

            var type = Encoding.ASCII.GetString(buf, offset, typeEnd - offset);
            offset = typeEnd + 1;

            var attrSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
            offset += 4;
            if (attrSize < 0 || offset + attrSize > buf.Length)
            {
                return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut abgeschnitten.");
            }

            if (name == "dataWindow" && type == "box2i" && attrSize == 16)
            {
                var xMin = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
                var yMin = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset + 4, 4));
                var xMax = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset + 8, 4));
                var yMax = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset + 12, 4));
                width = xMax - xMin + 1;
                height = yMax - yMin + 1;
            }
            else if (name == "compression" && type == "compression" && attrSize == 1)
            {
                compression = buf[offset];
            }

            offset += attrSize;
        }

        if (headerEndOffset < 0)
        {
            return new ImageHeaderResult(false, 0, 0, "OpenEXR-Header-Abschluss fehlt.");
        }

        if (width is null or <= 0 || height is null or <= 0)
        {
            return new ImageHeaderResult(false, 0, 0, "OpenEXR dataWindow-Attribut fehlt oder ist ungültig.");
        }

        // For standard single-part scanline EXR files, validate the entire line offset table and chunk extents
        if (!isTiled && !isMultiPart && compression.HasValue)
        {
            var linesPerBlock = compression.Value switch
            {
                0 or 1 or 2 => 1,   // NO_COMPRESSION, RLE, ZIPS
                3 or 5 => 16,       // ZIP, PXR24
                4 or 6 or 7 or 8 => 32, // PIZ, B44, B44A, DWAA
                9 => 256,           // DWAB
                _ => 1
            };

            var chunkCount = (height.Value + linesPerBlock - 1) / linesPerBlock;
            var offsetTableBytes = (long)chunkCount * 8L;
            var dataStartOffset = headerEndOffset + offsetTableBytes;

            if (stream.Length < dataStartOffset)
            {
                return new ImageHeaderResult(false, 0, 0, "OpenEXR-Offsettabelle abgeschnitten.");
            }

            stream.Seek(headerEndOffset, SeekOrigin.Begin);
            var tableBuf = new byte[offsetTableBytes];
            if (!await ReadExactAsync(stream, tableBuf, cancellationToken))
            {
                return new ImageHeaderResult(false, 0, 0, "OpenEXR-Offsettabelle konnte nicht vollständig gelesen werden.");
            }

            ulong maxChunkOffset = 0;
            for (var i = 0; i < chunkCount; i++)
            {
                var chunkOff = BinaryPrimitives.ReadUInt64LittleEndian(tableBuf.AsSpan(i * 8, 8));
                if (chunkOff < (ulong)dataStartOffset || chunkOff + 8UL > (ulong)stream.Length)
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR-Chunk-Offset liegt außerhalb der Datei (abgeschnitten).");
                }

                if (chunkOff > maxChunkOffset)
                {
                    maxChunkOffset = chunkOff;
                }
            }

            // Inspect the final scanline block's pixelDataSize to confirm no trailing truncation
            stream.Seek((long)maxChunkOffset, SeekOrigin.Begin);
            var chunkHeader = new byte[8];
            if (!await ReadExactAsync(stream, chunkHeader, cancellationToken))
            {
                return new ImageHeaderResult(false, 0, 0, "Letzter OpenEXR-Scanline-Header abgeschnitten.");
            }

            var pixelDataSize = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(4, 4));
            if (pixelDataSize < 0 || maxChunkOffset + 8UL + (ulong)pixelDataSize > (ulong)stream.Length)
            {
                return new ImageHeaderResult(false, 0, 0, "OpenEXR-Bilddaten sind abgeschnitten.");
            }
        }

        return new ImageHeaderResult(true, width.Value, height.Value, null);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        => await ReadExactAsync(stream, buffer, 0, buffer.Length, cancellationToken);

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), cancellationToken);
            if (n == 0)
            {
                return false;
            }

            total += n;
        }

        return true;
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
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

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }
}
