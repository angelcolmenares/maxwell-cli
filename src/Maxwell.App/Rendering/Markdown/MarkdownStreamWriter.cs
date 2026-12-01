using System.Text;

namespace Maxwell.App.Rendering.Markdown;

/// <summary>
/// Renders Markdown to a terminal <i>while it streams in</i>, chunk by chunk, so a slow local model
/// still shows its answer word by word instead of all at the end.
///
/// How: each line is held back only until its first characters say what it is (a "#" plus a space
/// is a heading, "- " a list item, "```" a fence, "|" a table row, ...). From then on its text is
/// written as it arrives, a word at a time, with inline formatting applied and word-wrapping at the
/// terminal width (list items and quotes wrap under their own text). Only tables are held back
/// whole - column widths depend on every row - and drawn when the table ends.
///
/// Every source line break is kept (models put one item or sentence per line and mean it), runs of
/// blank lines collapse to one, and leading/trailing blank lines are dropped. Code inside ```
/// fences is written verbatim; the fence lines stay visible (dimmed), so a copied block is still
/// valid Markdown.
///
/// With <c>ansi: false</c> (NO_COLOR, or a console without escape-sequence support) the layout -
/// bullets, wrapping, tables - is kept but no colours/attributes are written.
/// </summary>
internal sealed class MarkdownStreamWriter
{
    private enum LineKind
    {
        Pending,    // first characters not enough to tell yet
        Blank,
        Paragraph,
        Heading,
        Bullet,
        Ordered,
        Quote,
        FenceOpen,  // ``` / ~~~ line (held until complete, for its info string)
        FenceClose,
        Code,       // a line inside a fence
        TableRow,
        Rule,       // --- / *** / ___
    }

    private readonly record struct LineInfo(LineKind Kind, int ContentStart = 0, int Indent = 0, int Level = 0, string Marker = "");

    private static readonly string[] Bullets = ["•", "◦", "▪"];

    private readonly IStyledTextSink _sink;
    private readonly Func<int> _width;
    private readonly int _startColumn;
    private readonly InlineFormatter _inline = new();

    private LineKind _kind = LineKind.Pending;
    private readonly StringBuilder _line = new();   // current line while Pending, or a whole held-back line
    private readonly List<string> _tableRows = [];

    // Fenced code state.
    private bool _inFence;
    private char _fenceChar;
    private int _fenceLength;

    // Output position and the current line's layout.
    private int _column;
    private bool _firstLine = true;
    private bool _anyOutput;
    private int _blankLinesPending;
    private string _hangingPrefix = string.Empty;
    private TextStyle _hangingStyle;
    private int _contentColumn;         // where text starts on this line (after the prefix)
    private TextStyle _blockStyle;

    // Inline streaming state.
    private readonly StringBuilder _word = new();
    private bool _pendingSpace;
    private TextStyle _linkStyle;

    // Whether a word of the link being written is out yet (so a space is inside the link, not before it).
    private bool _linkWordWritten;

    // [link text](url) detection: 0 = none, 1 = in [text], 2 = saw ']', 3 = in (url).
    private int _bracketStage;
    private readonly StringBuilder _bracketText = new();
    private readonly StringBuilder _bracketUrl = new();

    /// <param name="output">Where to write (the console, or a StringWriter in tests).</param>
    /// <param name="width">Current terminal width in columns (read on every wrap decision, so resizes apply).</param>
    /// <param name="ansi">Write colours/attributes as ANSI escape sequences.</param>
    /// <param name="startColumn">Column the cursor is at when the answer starts (after "Maxwell> ").</param>
    public MarkdownStreamWriter(TextWriter output, Func<int> width, bool ansi, int startColumn = 0)
        : this(new AnsiTextSink(output, ansi), width, startColumn)
    {
    }

    /// <param name="sink">Where the styled text goes (console, full-screen UI, a test recorder).</param>
    /// <param name="width">Current width in columns (read on every wrap decision, so resizes apply).</param>
    /// <param name="startColumn">Column the output starts at (after "Maxwell> ").</param>
    public MarkdownStreamWriter(IStyledTextSink sink, Func<int> width, int startColumn = 0)
    {
        _sink = sink;
        _width = width;
        _startColumn = startColumn;
        _column = startColumn;
    }

    /// <summary>
    /// Tells the UI a table is being held back (tables are drawn only once complete): called with the
    /// number of rows received so far each time one arrives, and with 0 right before the table is
    /// drawn (with the cursor still where the table will go), so a "building table…" indicator can
    /// be shown on that line and cleared in time.
    /// </summary>
    public Action<int>? TablePending { get; set; }

    /// <summary>True when the cursor is at the start of an empty line (nothing held back either).</summary>
    public bool AtLineStart => _column == 0 && _line.Length == 0 && _word.Length == 0 && _tableRows.Count == 0;

    public void Write(string text)
    {
        foreach (var c in text)
        {
            Feed(c);
        }
    }

    /// <summary>Ends the answer (or this part of it): writes anything held back and finishes the line.</summary>
    public void Complete()
    {
        if (_kind != LineKind.Pending || _line.Length > 0)
        {
            Feed('\n');
        }

        FlushTable();
        _sink.Complete();
    }

    private void Feed(char c)
    {
        if (c == '\r')
        {
            return;
        }

        switch (_kind)
        {
            case LineKind.Pending:
                if (c == '\n')
                {
                    Classify(complete: true); // a complete line is always decided (and finished)
                }
                else
                {
                    _line.Append(c);
                    Classify(complete: false);
                }

                break;

            case LineKind.FenceOpen or LineKind.FenceClose or LineKind.TableRow or LineKind.Rule:
                if (c == '\n')
                {
                    FinishHeldLine();
                }
                else
                {
                    _line.Append(c);
                }

                break;

            case LineKind.Code:
                if (c == '\n')
                {
                    EndLine();
                }
                else
                {
                    WriteStyled(c.ToString(), TextStyle.CodeBlock);
                }

                break;

            case LineKind.Blank:
                // Blank lines are complete by definition; Classify already handled it.
                _kind = LineKind.Pending;
                Feed(c);
                break;

            default: // inline kinds
                if (c == '\n')
                {
                    FinishInlineLine();
                }
                else
                {
                    FeedInline(c);
                }

                break;
        }
    }

    // ---- Line classification ---------------------------------------------------------------

    private void Classify(bool complete)
    {
        var text = _line.ToString();
        var info = _inFence ? ClassifyInFence(text, complete) : ClassifyLine(text, complete);
        if (info is not { } line)
        {
            return; // need more characters
        }

        _line.Clear();
        _kind = line.Kind;

        if (line.Kind == LineKind.Blank)
        {
            if (_inFence)
            {
                BeginLine(line.Kind);
                EndLine();
                _kind = LineKind.Pending;
                return;
            }

            FlushTable();
            _blankLinesPending++;
            _kind = LineKind.Pending;
            return;
        }

        if (line.Kind is LineKind.FenceOpen or LineKind.FenceClose or LineKind.TableRow or LineKind.Rule)
        {
            _line.Append(text); // held until the line is complete
            if (complete)
            {
                FinishHeldLine();
            }

            return;
        }

        BeginLine(line.Kind);

        if (line.Kind == LineKind.Code)
        {
            WriteStyled(text, TextStyle.CodeBlock);
            if (complete)
            {
                EndLine();
            }

            return;
        }

        StartInlineLine(line);
        foreach (var c in text.AsSpan(line.ContentStart))
        {
            FeedInline(c);
        }

        if (complete)
        {
            FinishInlineLine();
        }
    }

    private LineInfo? ClassifyInFence(string text, bool complete)
    {
        var trimmed = text.TrimStart(' ');
        if (trimmed.Length == 0)
        {
            return complete ? new LineInfo(LineKind.Blank) : null;
        }

        if (trimmed[0] != _fenceChar)
        {
            return new LineInfo(LineKind.Code);
        }

        var run = trimmed.TakeWhile(ch => ch == _fenceChar).Count();
        if (run == trimmed.Length && !complete)
        {
            return null; // might still be the closing fence
        }

        return run >= _fenceLength && trimmed[run..].Trim().Length == 0
            ? new LineInfo(LineKind.FenceClose)
            : new LineInfo(LineKind.Code);
    }

    /// <summary>Decides what a (possibly still incomplete) line is; null = can't tell yet.</summary>
    private static LineInfo? ClassifyLine(string text, bool complete)
    {
        var indent = 0;
        while (indent < text.Length && text[indent] == ' ')
        {
            indent++;
        }

        var t = text[indent..];
        if (t.Length == 0)
        {
            return complete ? new LineInfo(LineKind.Blank) : null;
        }

        var paragraph = new LineInfo(LineKind.Paragraph, ContentStart: indent, Indent: indent);
        var first = t[0];

        switch (first)
        {
            case '#':
            {
                var run = t.TakeWhile(ch => ch == '#').Count();
                if (run == t.Length)
                {
                    return complete ? paragraph : null;
                }

                return run <= 6 && t[run] == ' '
                    ? new LineInfo(LineKind.Heading, ContentStart: indent + run + 1, Level: run)
                    : paragraph;
            }

            case '`' or '~':
            {
                var run = t.TakeWhile(ch => ch == first).Count();
                if (run >= 3)
                {
                    return new LineInfo(LineKind.FenceOpen);
                }

                return run == t.Length && !complete ? null : paragraph;
            }

            case '-' or '*' or '+' or '_':
            {
                if (t.Length == 1)
                {
                    return complete ? paragraph : null;
                }

                if (first != '_' && t[1] == ' ')
                {
                    return ClassifyBullet(t, indent, complete);
                }

                // "---" / "***" / "___" (a rule) vs "**bold**" / "--flag": all the same char so far?
                if (t.All(ch => ch == first || ch == ' '))
                {
                    if (!complete)
                    {
                        return null;
                    }

                    return t.Count(ch => ch == first) >= 3 ? new LineInfo(LineKind.Rule) : paragraph;
                }

                return paragraph;
            }

            case >= '0' and <= '9':
            {
                var digits = t.TakeWhile(char.IsAsciiDigit).Count();
                if (digits > 9)
                {
                    return paragraph;
                }

                if (digits == t.Length || (digits + 1 == t.Length && t[digits] is '.' or ')'))
                {
                    return complete ? paragraph : null;
                }

                return t[digits] is '.' or ')' && t[digits + 1] == ' '
                    ? new LineInfo(LineKind.Ordered, ContentStart: indent + digits + 2, Indent: indent, Marker: t[..(digits + 1)])
                    : paragraph;
            }

            case '>':
            {
                var level = 0;
                var i = 0;
                while (i < t.Length && t[i] == '>')
                {
                    level++;
                    i++;
                    if (i < t.Length && t[i] == ' ')
                    {
                        i++;
                    }
                }

                return new LineInfo(LineKind.Quote, ContentStart: indent + i, Level: level);
            }

            case '|':
                return new LineInfo(LineKind.TableRow);

            default:
                return paragraph;
        }
    }

    private static LineInfo? ClassifyBullet(string t, int indent, bool complete)
    {
        // Task list items: "- [ ] todo" / "- [x] done".
        var rest = t[2..];
        foreach (var (box, marker) in new[] { ("[ ] ", "☐"), ("[x] ", "☑"), ("[X] ", "☑") })
        {
            if (rest.StartsWith(box, StringComparison.Ordinal))
            {
                return new LineInfo(LineKind.Bullet, ContentStart: indent + 2 + box.Length, Indent: indent, Marker: marker);
            }

            if (!complete && rest.Length < box.Length && box.StartsWith(rest, StringComparison.Ordinal))
            {
                return null;
            }
        }

        var level = Math.Min(indent / 2, Bullets.Length - 1);
        return new LineInfo(LineKind.Bullet, ContentStart: indent + 2, Indent: indent, Marker: Bullets[level]);
    }

    // ---- Lines -------------------------------------------------------------------------------

    /// <summary>Everything that happens before a non-blank line's first character is written.</summary>
    private void BeginLine(LineKind kind)
    {
        if (kind != LineKind.TableRow)
        {
            FlushTable();
        }

        if (_blankLinesPending > 0 && _anyOutput)
        {
            NewLine();
        }

        _blankLinesPending = 0;

        // The answer starts right after "Maxwell> ": a paragraph can continue on that line, a
        // heading/list/code block/table needs a line of its own.
        if (_firstLine)
        {
            _firstLine = false;
            if (_startColumn > 0 && kind != LineKind.Paragraph)
            {
                NewLine();
            }
        }

        _anyOutput = true;
    }

    private void StartInlineLine(LineInfo line)
    {
        _blockStyle = TextStyle.None;
        _hangingStyle = TextStyle.None;
        string prefix;
        var prefixStyle = TextStyle.None;

        switch (line.Kind)
        {
            case LineKind.Heading:
                prefix = string.Empty;
                _hangingPrefix = string.Empty;
                _blockStyle = line.Level switch
                {
                    1 => TextStyle.Heading1,
                    2 => TextStyle.Heading2,
                    _ => TextStyle.Heading3,
                };
                break;

            case LineKind.Bullet or LineKind.Ordered:
                var nesting = line.Kind == LineKind.Bullet ? new string(' ', line.Indent / 2 * 2) : new string(' ', line.Indent);
                prefix = $"{nesting}{line.Marker} ";
                prefixStyle = line.Kind == LineKind.Bullet ? TextStyle.Muted : TextStyle.None;
                _hangingPrefix = new string(' ', prefix.Length);
                break;

            case LineKind.Quote:
                prefix = string.Concat(Enumerable.Repeat("│ ", line.Level));
                prefixStyle = TextStyle.Muted;
                _hangingPrefix = prefix;
                _hangingStyle = TextStyle.Muted;
                _blockStyle = TextStyle.Italic | TextStyle.Muted;
                break;

            default: // paragraph: keep its indentation (e.g. text continuing a list item)
                prefix = _column > 0 ? string.Empty : new string(' ', line.Indent);
                _hangingPrefix = new string(' ', line.Indent);
                break;
        }

        WriteStyled(prefix, prefixStyle);
        _contentColumn = _column;
        _pendingSpace = false;
    }

    private void FinishInlineLine()
    {
        if (_bracketStage != 0)
        {
            ReplayBracketLiterally(null);
        }

        FlushWord();
        _inline.ResetLine();
        _linkStyle = TextStyle.None;
        EndLine();
    }

    private void FinishHeldLine()
    {
        var text = _line.ToString();
        _line.Clear();
        var kind = _kind;
        _kind = LineKind.Pending;

        switch (kind)
        {
            case LineKind.TableRow:
                BeginLine(kind);
                _tableRows.Add(text);
                TablePending?.Invoke(_tableRows.Count);
                return;

            case LineKind.FenceOpen:
                BeginLine(kind);
                var trimmed = text.TrimStart(' ');
                _fenceChar = trimmed[0];
                _fenceLength = trimmed.TakeWhile(ch => ch == _fenceChar).Count();
                _inFence = true;
                WriteStyled(text, TextStyle.Muted);
                EndLine();
                return;

            case LineKind.FenceClose:
                BeginLine(kind);
                _inFence = false;
                WriteStyled(text, TextStyle.Muted);
                EndLine();
                return;

            case LineKind.Rule:
                BeginLine(kind);
                WriteStyled(new string('─', Math.Clamp(_width(), 3, 80)), TextStyle.Muted);
                EndLine();
                return;
        }
    }

    private void FlushTable()
    {
        if (_tableRows.Count == 0)
        {
            return;
        }

        var rows = _tableRows.ToList();
        _tableRows.Clear();
        TablePending?.Invoke(0);

        var lines = MarkdownTable.Render(rows, _width());
        if (lines is null)
        {
            // Not a real table (no |---| row) or no room: show the rows as they were written.
            foreach (var row in rows)
            {
                WriteStyled(row, TextStyle.None);
                EndLine();
            }

            return;
        }

        foreach (var line in lines)
        {
            foreach (var segment in line)
            {
                WriteStyled(segment.Text, segment.Style);
            }

            EndLine();
        }
    }

    // ---- Inline text ---------------------------------------------------------------------------

    private void FeedInline(char c)
    {
        switch (_bracketStage)
        {
            case 0 when c == '[' && !_inline.InCode:
                _bracketStage = 1;
                _bracketText.Clear();
                return;

            case 1:
                if (c == ']')
                {
                    _bracketStage = 2;
                }
                else if (_bracketText.Length > 200)
                {
                    ReplayBracketLiterally(c);
                }
                else
                {
                    _bracketText.Append(c);
                }

                return;

            case 2:
                if (c == '(')
                {
                    _bracketStage = 3;
                    _bracketUrl.Clear();
                }
                else
                {
                    ReplayBracketLiterally(c); // "[1]", "array[0]": not a link
                }

                return;

            case 3:
                if (c == ')')
                {
                    _bracketStage = 0;
                    EmitLink(_bracketText.ToString(), _bracketUrl.ToString());
                }
                else if (char.IsWhiteSpace(c) || _bracketUrl.Length > 500)
                {
                    ReplayBracketLiterally(c);
                }
                else
                {
                    _bracketUrl.Append(c);
                }

                return;
        }

        FeedWordChar(c);
    }

    private void ReplayBracketLiterally(char? next)
    {
        var literal = new StringBuilder("[").Append(_bracketText);
        if (_bracketStage >= 2) literal.Append(']');
        if (_bracketStage == 3) literal.Append('(').Append(_bracketUrl);

        _bracketStage = 0;
        foreach (var ch in literal.ToString())
        {
            FeedWordChar(ch);
        }

        if (next is { } c)
        {
            FeedInline(c);
        }
    }

    private void EmitLink(string text, string url)
    {
        _linkStyle = TextStyle.Link;
        _linkWordWritten = false;
        foreach (var ch in text)
        {
            FeedWordChar(ch);
        }

        FlushWord();
        _linkStyle = TextStyle.None;

        if (url.Length > 0 && url != text)
        {
            _pendingSpace = true;
            EmitSegments([new Segment($"({url})", TextStyle.Muted)]);
        }
    }

    private void FeedWordChar(char c)
    {
        if (c is ' ' or '\t')
        {
            FlushWord();
            _pendingSpace = true;
            return;
        }

        _word.Append(c);
    }

    private void FlushWord()
    {
        if (_word.Length == 0)
        {
            return;
        }

        var segments = _inline.Format(_word.ToString(), _blockStyle | _linkStyle);
        _word.Clear();
        EmitSegments(segments);
    }

    private void EmitSegments(List<Segment> segments)
    {
        var length = segments.Sum(s => TextWidth.Of(s.Text));
        if (segments.Count == 0)
        {
            return; // a word that was only markers ("**") - it changed the style, nothing to print
        }

        var space = _pendingSpace && _column > _contentColumn ? 1 : 0;
        if (_column > _contentColumn && _column + space + length > _width())
        {
            // Wrap: continue under the line's text (list items/quotes keep their indent/bar).
            NewLine();
            WriteStyled(_hangingPrefix, _hangingStyle);
            _contentColumn = _column;
            space = 0;
        }

        if (space > 0)
        {
            // Between two words of a link the space is part of it (underlined); before its first word it's
            // the plain text's.
            WriteStyled(" ", _linkStyle == TextStyle.Link && _linkWordWritten ? segments[0].Style : _blockStyle);
        }

        foreach (var segment in segments)
        {
            WriteStyled(segment.Text, segment.Style);
        }

        _pendingSpace = false;
        _linkWordWritten = _linkStyle == TextStyle.Link;
    }

    // ---- Output ---------------------------------------------------------------------------------

    private void WriteStyled(string text, TextStyle style)
    {
        if (text.Length == 0)
        {
            return;
        }

        _sink.Write(text, style);
        _column += TextWidth.Of(text);
    }

    private void EndLine()
    {
        NewLine();
        _kind = LineKind.Pending;
    }

    private void NewLine()
    {
        _sink.NewLine();
        _column = 0;
        _contentColumn = 0;
    }
}
