using System.Text;

namespace Maxwell.Conversion;

/// <summary>Telling text from binary, and sizes for people.</summary>
public static class TextBytes
{
    /// <summary>
    /// Text if the bytes are valid UTF-8 (BOM optional) with no NUL characters; Latin-1 if they're not UTF-8
    /// but overwhelmingly printable (legacy-encoded text); otherwise binary.
    /// </summary>
    public static bool TryDecode(byte[] bytes, out string text)
    {
        text = string.Empty;
        var span = bytes.AsSpan();
        if (span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            span = span[3..];
        }

        if (span.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            // Probably Latin-1/Windows-1252 text or a binary format. Accept it as Latin-1 only if it
            // is overwhelmingly printable, so legacy-encoded text still works but binaries don't.
            var printable = 0;
            foreach (var b in span)
            {
                if (b is >= 0x20 or (byte)'\n' or (byte)'\r' or (byte)'\t')
                {
                    printable++;
                }
            }

            if (span.Length > 0 && printable >= span.Length * 0.95)
            {
                text = Encoding.Latin1.GetString(span);
                return true;
            }

            return false;
        }
    }

    /// <summary>850 B, 12.3 KB, 21 MB.</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };
}
