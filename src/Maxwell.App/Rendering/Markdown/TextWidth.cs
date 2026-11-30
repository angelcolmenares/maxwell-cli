using System.Globalization;
using System.Text;

namespace Maxwell.App.Rendering.Markdown;

/// <summary>
/// How many terminal columns text takes - which is not its string length: emoji (✅, 🚀),
/// CJK (日本語) and other "wide" characters take two columns, combining accents and zero-width
/// joiners take none, and an emoji made of several code points (👨‍👩‍👧, 🇨🇴, ❤️) is one
/// two-column glyph. Tables and word-wrapping measure with this so borders line up.
///
/// It follows Unicode's East Asian Width (Wide/Fullwidth) plus Emoji_Presentation, which is
/// what Windows Terminal, VS Code and modern Linux terminals use. Text is walked by grapheme
/// cluster (what the user sees as one character), and a cluster is as wide as its base,
/// or two columns when it asks for emoji presentation (U+FE0F).
/// </summary>
internal static class TextWidth
{
    public static int Of(string text)
    {
        // Fast path: Latin, accented Latin, Greek, Cyrillic, punctuation... one column each.
        if (IsSimple(text))
        {
            return text.Length;
        }

        var width = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            width += OfElement(elements.GetTextElement());
        }

        return width;
    }

    /// <summary>
    /// Splits <paramref name="text"/> after as many whole characters (grapheme clusters) as fit in
    /// <paramref name="maxWidth"/> columns - never inside an emoji or between a letter and its accent.
    /// Takes at least one character, so a two-column emoji still moves forward in a one-column cell.
    /// </summary>
    public static (string Head, string Tail) Split(string text, int maxWidth)
    {
        var used = 0;
        var index = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var width = OfElement(element);
            if (used + width > maxWidth && index > 0)
            {
                break;
            }

            used += width;
            index += element.Length;
        }

        return (text[..index], text[index..]);
    }

    private static bool IsSimple(string text)
    {
        foreach (var c in text)
        {
            // Below U+0300 nothing is wide or combining (control characters aside, which we don't write).
            if (c >= '̀')
            {
                return false;
            }
        }

        return true;
    }

    internal static int OfElement(string element)
    {
        var first = Rune.GetRuneAt(element, 0);
        var category = Rune.GetUnicodeCategory(first);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.Control)
        {
            return 0;
        }

        if (IsWide(first.Value))
        {
            return 2;
        }

        // "❤️", "☑️": a text-style symbol followed by VARIATION SELECTOR-16 is drawn as an emoji.
        return element.Contains('️') ? 2 : 1;
    }

    private static bool IsWide(int c) => c switch
    {
        // East Asian Wide / Fullwidth.
        >= 0x1100 and <= 0x115F => true,    // Hangul Jamo
        >= 0x2E80 and <= 0x303E => true,    // CJK radicals, punctuation
        >= 0x3041 and <= 0x33FF => true,    // Hiragana, Katakana, CJK compatibility
        >= 0x3400 and <= 0x4DBF => true,    // CJK extension A
        >= 0x4E00 and <= 0x9FFF => true,    // CJK unified ideographs
        >= 0xA000 and <= 0xA4CF => true,    // Yi
        >= 0xAC00 and <= 0xD7A3 => true,    // Hangul syllables
        >= 0xF900 and <= 0xFAFF => true,    // CJK compatibility ideographs
        >= 0xFE30 and <= 0xFE4F => true,    // CJK compatibility forms
        >= 0xFF00 and <= 0xFF60 => true,    // Fullwidth forms
        >= 0xFFE0 and <= 0xFFE6 => true,
        >= 0x20000 and <= 0x3FFFD => true,  // CJK extensions B+

        // Emoji with default emoji presentation in the BMP (✅ ⌚ ⭐ ❌ ...).
        0x231A or 0x231B or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE or 0x2614 or 0x2615 or 0x267F or 0x2693 or 0x26A1 or
        0x26AA or 0x26AB or 0x26BD or 0x26BE or 0x26C4 or 0x26C5 or 0x26CE or 0x26D4 or 0x26EA or 0x26F2 or 0x26F3 or
        0x26F5 or 0x26FA or 0x26FD or 0x2705 or 0x270A or 0x270B or 0x2728 or 0x274C or 0x274E or 0x2757 or 0x27B0 or
        0x27BF or 0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 => true,
        >= 0x23E9 and <= 0x23EC => true,
        >= 0x2648 and <= 0x2653 => true,
        >= 0x2753 and <= 0x2755 => true,
        >= 0x2795 and <= 0x2797 => true,

        // Emoji blocks outside the BMP (🚀 😀 🔥 🧪 🟢 🇨🇴 ...).
        >= 0x1F1E6 and <= 0x1F1FF => true,  // regional indicators (flags)
        >= 0x1F300 and <= 0x1F64F => true,
        >= 0x1F680 and <= 0x1F6FF => true,
        >= 0x1F7E0 and <= 0x1F7FF => true,
        >= 0x1F900 and <= 0x1F9FF => true,
        >= 0x1FA70 and <= 0x1FAFF => true,
        0x1F004 or 0x1F0CF or 0x1F18E => true,
        >= 0x1F191 and <= 0x1F19A => true,
        >= 0x1F200 and <= 0x1F251 => true,

        _ => false,
    };
}
