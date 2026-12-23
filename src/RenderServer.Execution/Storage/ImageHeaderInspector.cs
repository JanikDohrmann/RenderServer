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
    /// Streams header attributes of arbitrary size (e.g., large Cryptomatte manifests, metadata, or embedded previews)
    /// without truncating at a fixed probe buffer size.
    /// </summary>
    private static async Task<ImageHeaderResult> InspectExrFullAsync(FileStream stream, CancellationToken cancellationToken)
    {
        if (stream.Length < 10)
        {
            return new ImageHeaderResult(false, 0, 0, "EXR-Header unvollständig.");
        }

        var reader = new BufferedExrReader(stream);
        var preamble = new byte[8];
        if (!await reader.ReadExactAsync(preamble, cancellationToken))
        {
            return new ImageHeaderResult(false, 0, 0, "EXR-Header unvollständig.");
        }

        if (!preamble.AsSpan(0, 4).SequenceEqual(ExrMagic))
        {
            return new ImageHeaderResult(false, 0, 0, "Ungültige OpenEXR-Signatur.");
        }

        var versionField = BinaryPrimitives.ReadUInt32LittleEndian(preamble.AsSpan(4, 4));
        var isTiled = (versionField & 0x200) != 0;
        var isNonImage = (versionField & 0x800) != 0;
        var isMultiPart = (versionField & 0x1000) != 0;

        int? width = null;
        int? height = null;
        byte? compression = null;
        long headerEndOffset = -1;

        var headerCount = 0;
        const int maxHeaders = 1024;
        const int maxAttributesPerHeader = 100_000;
        const int maxIdentifierBytes = 512;

        var attrSizeBuf = new byte[4];
        var box2iBuf = new byte[16];
        var singleByteBuf = new byte[1];

        while (true)
        {
            if (headerCount >= maxHeaders)
            {
                return new ImageHeaderResult(false, 0, 0, "OpenEXR enthält zu viele Header-Teile.");
            }

            var attrCount = 0;
            var headerTerminated = false;

            while (true)
            {
                var (nameOk, nameValue) = await reader.ReadNullTerminatedAsciiAsync(maxIdentifierBytes, cancellationToken);
                if (!nameOk)
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR-Header-Abschluss fehlt.");
                }

                if (nameValue.Length == 0)
                {
                    headerTerminated = true;
                    break;
                }

                if (++attrCount > maxAttributesPerHeader)
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR-Header enthält zu viele Attribute.");
                }

                var (typeOk, typeValue) = await reader.ReadNullTerminatedAsciiAsync(maxIdentifierBytes, cancellationToken);
                if (!typeOk || typeValue.Length == 0)
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut unvollständig.");
                }

                if (!await reader.ReadExactAsync(attrSizeBuf, cancellationToken))
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut abgeschnitten.");
                }

                var attrSize = BinaryPrimitives.ReadInt32LittleEndian(attrSizeBuf);
                if (attrSize < 0 || reader.Position + attrSize > reader.Length)
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut abgeschnitten.");
                }

                if (headerCount == 0 && nameValue == "dataWindow" && typeValue == "box2i" && attrSize == 16)
                {
                    if (!await reader.ReadExactAsync(box2iBuf, cancellationToken))
                    {
                        return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut abgeschnitten.");
                    }

                    var xMin = BinaryPrimitives.ReadInt32LittleEndian(box2iBuf.AsSpan(0, 4));
                    var yMin = BinaryPrimitives.ReadInt32LittleEndian(box2iBuf.AsSpan(4, 4));
                    var xMax = BinaryPrimitives.ReadInt32LittleEndian(box2iBuf.AsSpan(8, 4));
                    var yMax = BinaryPrimitives.ReadInt32LittleEndian(box2iBuf.AsSpan(12, 4));
                    width = xMax - xMin + 1;
                    height = yMax - yMin + 1;
                }
                else if (headerCount == 0 && nameValue == "compression" && typeValue == "compression" && attrSize == 1)
                {
                    if (!await reader.ReadExactAsync(singleByteBuf, cancellationToken))
                    {
                        return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut abgeschnitten.");
                    }

                    compression = singleByteBuf[0];
                }
                else if (attrSize > 0)
                {
                    if (!reader.Skip(attrSize))
                    {
                        return new ImageHeaderResult(false, 0, 0, "OpenEXR-Headerattribut abgeschnitten.");
                    }
                }
            }

            if (!headerTerminated)
            {
                return new ImageHeaderResult(false, 0, 0, "OpenEXR-Header-Abschluss fehlt.");
            }

            if (isMultiPart && attrCount == 0)
            {
                if (headerCount == 0)
                {
                    return new ImageHeaderResult(false, 0, 0, "OpenEXR Multi-Part-Header ist leer.");
                }

                headerEndOffset = reader.Position;
                break;
            }

            headerCount++;

            if (!isMultiPart)
            {
                headerEndOffset = reader.Position;
                break;
            }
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
        if (!isTiled && !isMultiPart && !isNonImage && compression.HasValue)
        {
            int? linesPerBlock = compression.Value switch
            {
                0 or 1 or 2 => 1,          // NO_COMPRESSION, RLE, ZIPS
                3 or 5 => 16,              // ZIP, PXR24
                4 or 6 or 7 or 8 or 11 => 32, // PIZ, B44, B44A, DWAA, HTJ2K32
                9 or 10 => 256,            // DWAB, HTJ2K256
                _ => null
            };

            if (linesPerBlock.HasValue)
            {
                var chunkCount = (height.Value + linesPerBlock.Value - 1) / linesPerBlock.Value;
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
        }

        return new ImageHeaderResult(true, width.Value, height.Value, null);
    }

    private sealed class BufferedExrReader(FileStream stream)
    {
        private readonly byte[] _buf = new byte[16384];
        private int _pos;
        private int _len;
        private long _bufStartOffset = stream.Position;

        public long Position => _bufStartOffset + _pos;
        public long Length => stream.Length;

        public async Task<bool> ReadExactAsync(byte[] destination, CancellationToken cancellationToken)
        {
            var written = 0;
            while (written < destination.Length)
            {
                if (_pos >= _len && !await RefillAsync(cancellationToken))
                {
                    return false;
                }

                var toCopy = Math.Min(destination.Length - written, _len - _pos);
                Buffer.BlockCopy(_buf, _pos, destination, written, toCopy);
                _pos += toCopy;
                written += toCopy;
            }

            return true;
        }

        public async Task<(bool Ok, string Value)> ReadNullTerminatedAsciiAsync(int maxLength, CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (_pos >= _len && !await RefillAsync(cancellationToken))
                {
                    return (false, string.Empty);
                }

                var b = _buf[_pos++];
                if (b == 0)
                {
                    return (true, sb.ToString());
                }

                if (sb.Length >= maxLength)
                {
                    return (false, string.Empty);
                }

                sb.Append((char)b);
            }
        }

        public bool Skip(long count)
        {
            if (count < 0)
            {
                return false;
            }

            var target = Position + count;
            if (target > Length)
            {
                return false;
            }

            var bufferedRemaining = _len - _pos;
            if (count <= bufferedRemaining)
            {
                _pos += (int)count;
                return true;
            }

            stream.Seek(target, SeekOrigin.Begin);
            _bufStartOffset = target;
            _pos = 0;
            _len = 0;
            return true;
        }

        private async Task<bool> RefillAsync(CancellationToken cancellationToken)
        {
            _bufStartOffset = stream.Position;
            _pos = 0;
            _len = await stream.ReadAsync(_buf, cancellationToken);
            return _len > 0;
        }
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
