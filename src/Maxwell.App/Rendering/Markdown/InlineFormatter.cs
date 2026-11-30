using System.Text;

namespace Maxwell.App.Rendering.Markdown;

/// <summary>
/// Inline Markdown (<c>**bold**</c>, <c>*italic*</c>, <c>`code`</c>, <c>~~strike~~</c>, <c>\*</c>
/// escapes) applied one word at a time, with the open/closed state carried from word to word -
/// so it works on text that is still streaming in. Markers are removed; what they mean becomes
/// the segment's <see cref="TextStyle"/>.
///
/// The rules are deliberately conservative, because a terminal shouldn't eat characters that
/// were meant literally: emphasis opens only at the start of a word (or after punctuation) and
/// closes only at its end, so <c>a*b</c>, <c>snake_case</c> and <c>__init__</c> stay as typed;
/// <c>_underscore_</c> italics must open and close within one word; a lone <c>*</c> is literal.
/// Anything still open at the end of a line is closed there.
/// </summary>
internal sealed class InlineFormatter
{
    private bool _bold;
    private bool _italic;
    private bool _strike;
    private int _codeRun; // > 0 while inside a code span opened by that many backticks

    public bool InCode => _codeRun > 0;

    /// <summary>Forgets open emphasis/code at the end of a line.</summary>
    public void ResetLine()
    {
        _bold = _italic = _strike = false;
        _codeRun = 0;
    }

    /// <summary>Formats one whitespace-free word; <paramref name="baseStyle"/> is OR-ed into every segment.</summary>
    public List<Segment> Format(string word, TextStyle baseStyle = TextStyle.None)
    {
        var segments = new List<Segment>();
        var text = new StringBuilder();

        void Flush()
        {
            if (text.Length > 0)
            {
                segments.Add(new Segment(text.ToString(), CurrentStyle(baseStyle)));
                text.Clear();
            }
        }

        var i = 0;
        while (i < word.Length)
        {
            var c = word[i];

            if (_codeRun > 0)
            {
                if (c == '`')
                {
                    var run = RunLength(word, i);
                    if (run == _codeRun)
                    {
                        Flush();
                        _codeRun = 0;
                    }
                    else
                    {
                        text.Append('`', run);
                    }

                    i += run;
                    continue;
                }

                text.Append(c);
                i++;
                continue;
            }

            if (c == '\\' && i + 1 < word.Length && IsAsciiPunctuation(word[i + 1]))
            {
                text.Append(word[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                var run = RunLength(word, i);
                Flush();
                _codeRun = run;
                i += run;
                continue;
            }

            if (c is '*' or '_' or '~')
            {
                var run = RunLength(word, i);
                var before = i > 0 ? word[i - 1] : ' ';
                var after = i + run < word.Length ? word[i + run] : ' ';
                var canOpen = !char.IsWhiteSpace(after) && (char.IsWhiteSpace(before) || IsPunctuation(before));
                var canClose = !char.IsWhiteSpace(before) && (char.IsWhiteSpace(after) || IsPunctuation(after));

                // Text so far keeps the style it had before this marker.
                Flush();
                if (TryToggle(c, run, canOpen, canClose, word, i, out var consumed))
                {
                    i += consumed;
                    continue;
                }

                text.Append(c, run);
                i += run;
                continue;
            }

            text.Append(c);
            i++;
        }

        Flush();
        return segments;
    }

    private bool TryToggle(char marker, int run, bool canOpen, bool canClose, string word, int index, out int consumed)
    {
        consumed = 0;
        switch (marker)
        {
            case '~':
                if (run != 2)
                {
                    return false;
                }

                if (_strike ? canClose : canOpen)
                {
                    _strike = !_strike;
                    consumed = 2;
                    return true;
                }

                return false;

            case '_':
                // Only "_word_" italics: an opening underscore needs its closing one in the same word,
                // so "_private", "snake_case" and "__init__" are left alone.
                if (run != 1)
                {
                    return false;
                }

                if (_italic && canClose)
                {
                    _italic = false;
                    consumed = 1;
                    return true;
                }

                if (!_italic && canOpen && word.Length > index + 2 && word[^1] == '_' && word[^2] != '_')
                {
                    _italic = true;
                    consumed = 1;
                    return true;
                }

                return false;

            default: // '*'
                if (run >= 3 && (_bold && _italic ? canClose : !_bold && !_italic && canOpen))
                {
                    _bold = _italic = !_bold;
                    consumed = 3;
                    return true;
                }

                if (run >= 2 && (_bold ? canClose : canOpen) && word.Length > 2)
                {
                    _bold = !_bold;
                    consumed = 2;
                    return true;
                }

                if (run == 1 && (_italic ? canClose : canOpen) && word.Length > 1)
                {
                    _italic = !_italic;
                    consumed = 1;
                    return true;
                }

                return false;
        }
    }

    private TextStyle CurrentStyle(TextStyle baseStyle)
    {
        var style = baseStyle;
        if (_bold) style |= TextStyle.Bold;
        if (_italic) style |= TextStyle.Italic;
        if (_strike) style |= TextStyle.Strike;
        if (_codeRun > 0) style |= TextStyle.Code;
        return style;
    }

    private static int RunLength(string text, int index)
    {
        var end = index;
        while (end < text.Length && text[end] == text[index])
        {
            end++;
        }

        return end - index;
    }

    private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    private static bool IsAsciiPunctuation(char c) => c < 128 && (char.IsPunctuation(c) || char.IsSymbol(c));
}
