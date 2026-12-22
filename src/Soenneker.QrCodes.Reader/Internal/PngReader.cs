using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace Soenneker.QrCodes.Reader.Internal;

internal static class PngReader
{
    internal static GrayImage Decode(ReadOnlySpan<byte> png, int maxPixels)
    {
        if (png.Length > 64 * 1024 * 1024) throw new ArgumentException("PNG input exceeds 64 MiB.", nameof(png));
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!png.StartsWith(signature))
            throw new InvalidDataException("Invalid PNG signature.");
        int width = 0, height = 0, depth = 0, color = 0, channels = 0, interlace = 0;
        bool header = false, imageData = false, imageEnded = false, ended = false;
        ReadOnlySpan<byte> palette = default, transparency = default;
        int firstChunk = 0, compressedLength = 0;
        int position = 8;
        while (position < png.Length)
        {
            if (png.Length - position < 12) throw new InvalidDataException("Truncated PNG chunk.");
            uint rawLength = BinaryPrimitives.ReadUInt32BigEndian(png[position..]);
            if (rawLength > png.Length - position - 12) throw new InvalidDataException("Invalid PNG chunk length.");
            int length = (int)rawLength;
            ReadOnlySpan<byte> type = png.Slice(position + 4, 4);
            foreach (byte character in type)
                if (character is not (>= 65 and <= 90) and not (>= 97 and <= 122))
                    throw new InvalidDataException("Invalid PNG chunk type.");
            if ((type[2] & 32) != 0) throw new InvalidDataException("Invalid PNG reserved chunk bit.");
            ReadOnlySpan<byte> data = png.Slice(position + 8, length);
            uint crc = uint.MaxValue;
            foreach (byte b in type) crc = UpdateCrc(crc, b);
            foreach (byte b in data) crc = UpdateCrc(crc, b);
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(png[(position + 8 + length)..]))
                throw new InvalidDataException("PNG checksum mismatch.");
            position += 12 + length;
            if (!header && !type.SequenceEqual("IHDR"u8)) throw new InvalidDataException("IHDR must be first.");
            if (imageData && !type.SequenceEqual("IDAT"u8)) imageEnded = true;
            if (type.SequenceEqual("IHDR"u8))
            {
                if (header || length != 13) throw new InvalidDataException("Invalid IHDR.");
                header = true;
                uint w = BinaryPrimitives.ReadUInt32BigEndian(data), h = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                if (w == 0 || h == 0 || w > 32768 || h > 32768 || (ulong)w * h > (ulong)maxPixels)
                    throw new ArgumentException("PNG dimensions exceed the image limits.", nameof(png));
                width = (int)w; height = (int)h; depth = data[8]; color = data[9]; interlace = data[12];
                channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
                bool validDepth = color switch { 0 => depth is 1 or 2 or 4 or 8 or 16, 3 => depth is 1 or 2 or 4 or 8, _ => depth is 8 or 16 };
                if (channels == 0 || !validDepth || data[10] != 0 || data[11] != 0 || interlace > 1)
                    throw new InvalidDataException("Unsupported PNG header values.");
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (imageData || !palette.IsEmpty || !transparency.IsEmpty || length == 0 || length % 3 != 0 || length > 768 || color is 0 or 4 || (color == 3 && length / 3 > (1 << depth)))
                    throw new InvalidDataException("Invalid PNG palette.");
                palette = data;
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (imageData || !transparency.IsEmpty || color is 4 or 6 || (color == 0 && length != 2) || (color == 2 && length != 6) ||
                    (color == 3 && (palette.IsEmpty || length == 0 || length > palette.Length / 3)))
                    throw new InvalidDataException("Invalid PNG transparency.");
                transparency = data;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (imageEnded || (color == 3 && palette.IsEmpty)) throw new InvalidDataException("Invalid IDAT sequence.");
                if (!imageData) firstChunk = position - length - 12;
                imageData = true;
                compressedLength += length;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!imageData || length != 0 || position != png.Length) throw new InvalidDataException("Invalid IEND.");
                ended = true;
                break;
            }
            else if ((type[0] & 32) == 0) throw new InvalidDataException("Unknown critical PNG chunk.");
        }
        if (!ended) throw new InvalidDataException("PNG has no IEND.");
        if (compressedLength < 6) throw new InvalidDataException("Invalid PNG zlib header.");
        int maxRowBytes = (width * channels * depth + 7) / 8;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(compressedLength);
        byte[]? rows = null;
        GrayImage? image = null;
        try
        {
            // IDAT chunks are consecutive. Only expose their payloads to the inflater.
            Span<byte> zlibBytes = buffer.AsSpan(0, compressedLength);
            int written = 0;
            for (int chunk = firstChunk; written < compressedLength;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(png[chunk..]);
                png.Slice(chunk + 8, length).CopyTo(zlibBytes[written..]);
                written += length;
                chunk += 12 + length;
            }

            if ((zlibBytes[0] & 15) != 8 || zlibBytes[0] >> 4 > 7 ||
                ((zlibBytes[0] << 8) | zlibBytes[1]) % 31 != 0 || (zlibBytes[1] & 32) != 0)
                throw new InvalidDataException("Invalid PNG zlib header.");
            uint expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(zlibBytes[^4..]);
            uint adlerA = 1, adlerB = 0;
            using var compressed = new MemoryStream(buffer, 0, compressedLength, writable: false);
            using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
            rows = ArrayPool<byte>.Shared.Rent(2 * (maxRowBytes + 1));
            image = new GrayImage(width, height);
            Span<byte> pixels = image.Pixels;
            ReadOnlySpan<int> startX = interlace == 0 ? [0] : [0, 4, 0, 2, 0, 1, 0];
            ReadOnlySpan<int> startY = interlace == 0 ? [0] : [0, 0, 4, 0, 2, 0, 1];
            ReadOnlySpan<int> stepX = interlace == 0 ? [1] : [8, 8, 4, 4, 2, 2, 1];
            ReadOnlySpan<int> stepY = interlace == 0 ? [1] : [8, 8, 8, 4, 4, 2, 2];
            int bytesPerPixel = Math.Max(1, (channels * depth + 7) / 8);
            for (int pass = 0; pass < startX.Length; pass++)
            {
                int passWidth = (width - startX[pass] + stepX[pass] - 1) / stepX[pass];
                int passHeight = (height - startY[pass] + stepY[pass] - 1) / stepY[pass];
                if (passWidth <= 0 || passHeight <= 0) continue;
                int rowBytes = (passWidth * channels * depth + 7) / 8;
                // Include the filter byte in each buffer so a scanline needs one inflater read.
                Span<byte> prior = rows.AsSpan(0, rowBytes + 1);
                Span<byte> current = rows.AsSpan(rowBytes + 1, rowBytes + 1);
                prior.Clear();
                for (int y = 0; y < passHeight; y++)
                {
                    zlib.ReadExactly(current);
                    int filter = current[0];
                    if (filter > 4) throw new InvalidDataException("Invalid PNG row filter.");
                    Span<byte> row = current[1..];
                    Span<byte> previous = prior[1..];
                    adlerA += (uint)filter;
                    adlerB += adlerA;
                    // Reduce in bounded blocks so both sums fit in 32 bits even for all-255 rows.
                    ReadOnlySpan<byte> remaining = row;
                    while (!remaining.IsEmpty)
                    {
                        int count = Math.Min(4096, remaining.Length);
                        foreach (byte value in remaining[..count])
                        {
                            adlerA += value;
                            adlerB += adlerA;
                        }
                        adlerA %= 65521;
                        adlerB %= 65521;
                        remaining = remaining[count..];
                    }
                    for (int i = 0; filter != 0 && i < row.Length; i++)
                    {
                        int left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
                        int above = previous[i];
                        int upperLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
                        int predictor = filter switch { 0 => 0, 1 => left, 2 => above, 3 => (left + above) / 2, _ => Paeth(left, above, upperLeft) };
                        row[i] = unchecked((byte)(row[i] + predictor));
                    }
                    int offset = (startY[pass] + y * stepY[pass]) * width + startX[pass];
                    if (color == 0 && transparency.IsEmpty && stepX[pass] == 1 && depth == 8)
                        row.CopyTo(pixels[offset..]);
                    else if (color == 0 && transparency.IsEmpty && stepX[pass] == 1 && depth == 1)
                    {
                        Span<byte> destination = pixels.Slice(offset, passWidth);
                        int x = 0;
                        for (; x <= destination.Length - 8; x += 8)
                            BinaryPrimitives.WriteUInt64LittleEndian(destination[x..], ExpandedPixels[row[x >> 3]]);
                        for (; x < destination.Length; x++)
                            destination[x] = (byte)(((row[x >> 3] >> (7 - (x & 7))) & 1) * 255);
                    }
                    else
                    {
                        for (int x = 0; x < passWidth; x++)
                            pixels[offset + x * stepX[pass]] = Luminance(row, x, color, channels, depth, palette, transparency);
                    }
                    Span<byte> temp = prior;
                    prior = current;
                    current = temp;
                }
            }
            if (zlib.ReadByte() != -1) throw new InvalidDataException("Excess PNG image data.");
            if ((adlerB << 16 | adlerA) != expectedAdler) throw new InvalidDataException("PNG zlib checksum mismatch.");
            return image;
        }
        catch (EndOfStreamException e)
        {
            image?.Dispose();
            throw new InvalidDataException("Truncated PNG image data.", e);
        }
        catch
        {
            image?.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (rows != null) ArrayPool<byte>.Shared.Return(rows, clearArray: true);
        }
    }

    private static byte Luminance(ReadOnlySpan<byte> row, int x, int color, int channels, int depth, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency)
    {
        static int Sample(ReadOnlySpan<byte> row, int x, int channels, int depth, int component)
        {
            int index = x * channels + component;
            if (depth == 16) return BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]);
            if (depth == 8) return row[index];
            int bit = index * depth;
            return (row[bit / 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1);
        }
        int max = (1 << depth) - 1;
        int red, green, blue, alpha = 255;
        if (color == 3)
        {
            int index = Sample(row, x, channels, depth, 0);
            if (palette.IsEmpty || index * 3 + 2 >= palette.Length) throw new InvalidDataException("Palette index out of range.");
            red = palette[index * 3]; green = palette[index * 3 + 1]; blue = palette[index * 3 + 2];
            if (!transparency.IsEmpty && index < transparency.Length) alpha = transparency[index];
        }
        else if (color is 0 or 4)
        {
            int gray = Sample(row, x, channels, depth, 0);
            red = green = blue = gray * 255 / max;
            if (color == 4) alpha = Sample(row, x, channels, depth, 1) * 255 / max;
            else if (!transparency.IsEmpty && gray == BinaryPrimitives.ReadUInt16BigEndian(transparency)) alpha = 0;
        }
        else
        {
            int r = Sample(row, x, channels, depth, 0), g = Sample(row, x, channels, depth, 1), b = Sample(row, x, channels, depth, 2);
            red = r * 255 / max; green = g * 255 / max; blue = b * 255 / max;
            if (color == 6) alpha = Sample(row, x, channels, depth, 3) * 255 / max;
            else if (!transparency.IsEmpty && r == BinaryPrimitives.ReadUInt16BigEndian(transparency) &&
                g == BinaryPrimitives.ReadUInt16BigEndian(transparency[2..]) && b == BinaryPrimitives.ReadUInt16BigEndian(transparency[4..])) alpha = 0;
        }
        int luminance = (red * 299 + green * 587 + blue * 114 + 500) / 1000;
        return (byte)((luminance * alpha + 255 * (255 - alpha) + 127) / 255);
    }

    private static int Paeth(int left, int above, int upperLeft)
    {
        int estimate = left + above - upperLeft;
        int a = Math.Abs(estimate - left), b = Math.Abs(estimate - above), c = Math.Abs(estimate - upperLeft);
        return a <= b && a <= c ? left : b <= c ? above : upperLeft;
    }

    private static readonly ulong[] ExpandedPixels = CreateExpandedPixels();

    private static ulong[] CreateExpandedPixels()
    {
        var table = new ulong[256];
        for (int value = 0; value < table.Length; value++)
        {
            for (int bit = 0; bit < 8; bit++)
                if ((value & (128 >> bit)) != 0)
                    table[value] |= 255UL << (8 * bit);
        }
        return table;
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
            table[i] = crc;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, byte value) => (crc >> 8) ^ CrcTable[(crc ^ value) & 255];
}
