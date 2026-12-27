using System.Buffers.Binary;

namespace Maxwell.Agents.Attachments;

/// <summary>The formats Maxwell attaches as images, recognized by their first bytes (not the file name).</summary>
public enum ImageFormat
{
    Png,
    Jpeg,
    Gif,
    Webp,
    Bmp,
}

/// <summary>
/// An image's format and size read from its header - without decoding it, and without any image
/// library - so Maxwell knows whether it fits the agent's <c>maxImagePixels</c> before deciding to
/// shrink it. The size is as stored (a phone photo's EXIF rotation doesn't change the pixel count).
/// </summary>
/// <param name="Orientation">The EXIF orientation (1-8) of a JPEG; 1 (as stored) otherwise.</param>
public sealed record ImageHeader(ImageFormat Format, int Width, int Height, int Orientation = 1)
{
    public long Pixels => (long)Width * Height;

    /// <summary>Orientations 5-8 turn the image a quarter: displayed, its sides swap.</summary>
    public bool Turned => Orientation is >= 5 and <= 8;

    public int UprightWidth => Turned ? Height : Width;

    public int UprightHeight => Turned ? Width : Height;

    /// <summary>The header of a PNG, JPEG, GIF, WebP or BMP image; null when it's none of them or is cut short.</summary>
    public static ImageHeader? Read(ReadOnlySpan<byte> data)
    {
        try
        {
            return ReadCore(data);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // truncated
        }
    }

    private static ImageHeader? ReadCore(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 24 && d[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A])
            && d[12..16].SequenceEqual("IHDR"u8))
        {
            return Valid(ImageFormat.Png, BinaryPrimitives.ReadInt32BigEndian(d[16..]), BinaryPrimitives.ReadInt32BigEndian(d[20..]));
        }

        if (d.Length >= 10 && (d[..6].SequenceEqual("GIF87a"u8) || d[..6].SequenceEqual("GIF89a"u8)))
        {
            return Valid(ImageFormat.Gif, BinaryPrimitives.ReadUInt16LittleEndian(d[6..]), BinaryPrimitives.ReadUInt16LittleEndian(d[8..]));
        }

        if (d.Length >= 26 && d[0] == (byte)'B' && d[1] == (byte)'M')
        {
            var headerSize = BinaryPrimitives.ReadInt32LittleEndian(d[14..]);
            return headerSize == 12
                ? Valid(ImageFormat.Bmp, BinaryPrimitives.ReadUInt16LittleEndian(d[18..]), BinaryPrimitives.ReadUInt16LittleEndian(d[20..]))
                : Valid(ImageFormat.Bmp, BinaryPrimitives.ReadInt32LittleEndian(d[18..]), Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(d[22..]))); // negative: top-down
        }

        if (d.Length >= 30 && d[..4].SequenceEqual("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8))
        {
            var chunk = d[12..16];
            if (chunk.SequenceEqual("VP8X"u8))
            {
                return Valid(ImageFormat.Webp, 1 + UInt24(d[24..]), 1 + UInt24(d[27..]));
            }

            if (chunk.SequenceEqual("VP8L"u8) && d[20] == 0x2F)
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(d[21..]);
                return Valid(ImageFormat.Webp, (int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
            }

            if (chunk.SequenceEqual("VP8 "u8) && d[23] == 0x9D && d[24] == 0x01 && d[25] == 0x2A)
            {
                return Valid(ImageFormat.Webp, BinaryPrimitives.ReadUInt16LittleEndian(d[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(d[28..]) & 0x3FFF);
            }

            return null;
        }

        if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8)
        {
            return ReadJpeg(d);
        }

        return null;
    }

    /// <summary>Walks the JPEG segments to the first start-of-frame marker, which holds the size.</summary>
    private static ImageHeader? ReadJpeg(ReadOnlySpan<byte> d)
    {
        var at = 2;
        var orientation = 1;
        while (at + 4 <= d.Length)
        {
            if (d[at] != 0xFF)
            {
                return null;
            }

            var marker = d[at + 1];
            if (marker == 0xFF)
            {
                at++; // fill byte
                continue;
            }

            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                at += 2; // markers without a length
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(d[(at + 2)..]);
            // SOF0-SOF15, except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                return Valid(ImageFormat.Jpeg, BinaryPrimitives.ReadUInt16BigEndian(d[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(d[(at + 5)..])) is { } jpeg
                    ? jpeg with { Orientation = orientation }
                    : null;
            }

            if (marker == 0xE1 && length >= 8 && at + 2 + length <= d.Length && d.Slice(at + 4, 6).SequenceEqual("Exif\0\0"u8))
            {
                orientation = ExifOrientation(d.Slice(at + 10, length - 8));
            }

            if (marker == 0xDA || length < 2)
            {
                return null; // image data before any frame header
            }

            at += 2 + length;
        }

        return null;
    }

    /// <summary>The Orientation tag (0x0112) of a TIFF block's first directory; 1 when absent or odd.</summary>
    private static int ExifOrientation(ReadOnlySpan<byte> tiff)
    {
        try
        {
            var big = tiff[0] == (byte)'M';
            if (!big && tiff[0] != (byte)'I')
            {
                return 1;
            }

            var directory = (int)(big ? BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]));
            var count = U16(tiff, big, directory);
            for (var i = 0; i < count; i++)
            {
                var entry = directory + 2 + i * 12;
                if (U16(tiff, big, entry) == 0x0112)
                {
                    var value = U16(tiff, big, entry + 8);
                    return value is >= 1 and <= 8 ? value : 1;
                }
            }
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        return 1;
    }

    private static int U16(ReadOnlySpan<byte> d, bool big, int at) =>
        big ? BinaryPrimitives.ReadUInt16BigEndian(d[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(d[at..]);

    private static int UInt24(ReadOnlySpan<byte> d) => d[0] | d[1] << 8 | d[2] << 16;

    private static ImageHeader? Valid(ImageFormat format, int width, int height) =>
        width > 0 && height > 0 ? new ImageHeader(format, width, height) : null;
}
