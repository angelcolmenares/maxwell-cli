using Maxwell.App.Rendering.Markdown;
using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using MdStyle = Maxwell.App.Rendering.Markdown.TextStyle;
using TgAttribute = Terminal.Gui.Drawing.Attribute;
using TgStyle = Terminal.Gui.Drawing.TextStyle;

namespace Maxwell.Tui;

/// <summary>Accents the TUI adds on top of Markdown styles (labels, outcomes).</summary>
internal enum Accent
{
    None,
    UserLabel,
    AgentLabel,
    Success,
    Warning,
    Error,
}

/// <summary>A run of text on a transcript line.</summary>
internal readonly record struct Run(string Text, MdStyle Style = MdStyle.None, Accent Accent = Accent.None);

/// <summary>
/// The conversation: a list of lines made of styled runs, drawn from the Markdown renderer's
/// output (lines arrive already wrapped to the view's width). Scrolls with PgUp/PgDn/mouse; while
/// the view is scrolled to the end it follows new output, and stops following once the user
/// scrolls up to read something.
/// </summary>
internal sealed class TranscriptView : View
{
    private readonly List<List<Run>> _lines = [[]];
    private readonly Func<int> _screenWidth;

    /// <param name="screenWidth">Width to assume before the first layout (e.g. while a resumed session's history is drawn).</param>
    public TranscriptView(Func<int> screenWidth)
    {
        _screenWidth = screenWidth;
        CanFocus = false;
        // Content taller than the view scrolls; the scroll bar shows when it's needed.
        VerticalScrollBar.Visible = true;
    }

    /// <summary>Width the Markdown renderer should wrap to (the scroll bar takes the last column).</summary>
    public int WrapWidth => Math.Max(20, (Viewport.Width > 0 ? Viewport.Width : _screenWidth()) - 1);

    public int CurrentLine => _lines.Count - 1;

    /// <summary>The lines so far (for tests).</summary>
    internal IReadOnlyList<IReadOnlyList<Run>> Lines => _lines;

    public bool CurrentLineIsEmpty => _lines[^1].Count == 0;

    public void Append(Run run)
    {
        if (run.Text.Length == 0)
        {
            return;
        }

        _lines[^1].Add(run);
        Changed();
    }

    public void NewLine()
    {
        _lines.Add([]);
        Changed();
    }

    /// <summary>Starts a new line unless the current one is empty.</summary>
    public void EnsureLineStart()
    {
        if (!CurrentLineIsEmpty)
        {
            NewLine();
        }
    }

    /// <summary>Replaces a line's content (live lines: spinners that turn into ✓/✗).</summary>
    public void SetLine(int index, IEnumerable<Run> runs)
    {
        if (index < 0 || index >= _lines.Count)
        {
            return;
        }

        // Live and outcome lines are one line each: shorten rather than let the edge cut them.
        var fitted = new List<Run>();
        var room = WrapWidth;
        foreach (var run in runs.Where(r => r.Text.Length > 0))
        {
            var width = TextWidth.Of(run.Text);
            if (width <= room)
            {
                fitted.Add(run);
                room -= width;
                continue;
            }

            if (room > 1)
            {
                fitted.Add(run with { Text = TextWidth.Split(run.Text, room - 1).Head + "…" });
            }

            break;
        }

        _lines[index] = fitted;
        Changed();
    }

    public void ScrollPage(int direction)
    {
        ScrollVertical(direction * Math.Max(1, Viewport.Height - 1));
        SetNeedsDraw();
    }

    public void ScrollToEnd()
    {
        Viewport = Viewport with { Y = MaxScroll() };
        SetNeedsDraw();
    }

    private int MaxScroll() => Math.Max(0, _lines.Count - Viewport.Height);

    private void Changed()
    {
        // Follow the output only if the user hasn't scrolled up.
        var following = Viewport.Y >= MaxScroll() - 1;
        SetContentSize(new System.Drawing.Size(Math.Max(1, Viewport.Width), _lines.Count));
        if (following)
        {
            Viewport = Viewport with { Y = MaxScroll() };
        }

        SetNeedsDraw();
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var normal = GetAttributeForRole(VisualRole.Normal);
        for (var row = 0; row < Viewport.Height; row++)
        {
            var index = Viewport.Y + row;
            if (index >= _lines.Count)
            {
                break;
            }

            var column = 0;
            foreach (var run in _lines[index])
            {
                SetAttribute(AttributeFor(run, normal));
                AddStr(column, row, run.Text);
                column += TextWidth.Of(run.Text);
            }
        }

        SetAttribute(normal);
        return true;
    }

    /// <summary>The same palette as the console renderer (Sgr.For), on the view's own background.</summary>
    internal static TgAttribute AttributeFor(Run run, TgAttribute normal)
    {
        var style = run.Style;
        var flags = TgStyle.None;
        if (style.HasFlag(MdStyle.Bold) || style.HasFlag(MdStyle.Heading1) || style.HasFlag(MdStyle.Heading2) || style.HasFlag(MdStyle.Heading3))
        {
            flags |= TgStyle.Bold;
        }

        if (style.HasFlag(MdStyle.Italic)) flags |= TgStyle.Italic;
        if (style.HasFlag(MdStyle.Underline) || style.HasFlag(MdStyle.Link) || style.HasFlag(MdStyle.Heading1)) flags |= TgStyle.Underline;
        if (style.HasFlag(MdStyle.Strike)) flags |= TgStyle.Strikethrough;

        Color? foreground = run.Accent switch
        {
            Accent.UserLabel => new Color(ColorName16.BrightGreen),
            Accent.AgentLabel => new Color(ColorName16.BrightCyan),
            Accent.Success => new Color(ColorName16.DarkGray),
            Accent.Warning => new Color(ColorName16.Yellow),
            Accent.Error => new Color(ColorName16.BrightRed),
            _ => null,
        };

        if (run.Accent is Accent.UserLabel or Accent.AgentLabel)
        {
            flags |= TgStyle.Bold;
        }

        foreground ??= style switch
        {
            _ when style.HasFlag(MdStyle.Code) || style.HasFlag(MdStyle.CodeBlock) => new Color(ColorName16.Yellow),
            _ when style.HasFlag(MdStyle.Link) => new Color(ColorName16.BrightBlue),
            _ when style.HasFlag(MdStyle.Heading1) => new Color(ColorName16.BrightMagenta),
            _ when style.HasFlag(MdStyle.Heading2) => new Color(ColorName16.BrightCyan),
            _ when style.HasFlag(MdStyle.Heading3) => new Color(ColorName16.White),
            _ when style.HasFlag(MdStyle.Muted) => new Color(ColorName16.DarkGray),
            _ => normal.Foreground,
        };

        return new TgAttribute(foreground.Value, normal.Background, flags);
    }
}

/// <summary>
/// The Markdown renderer's output into the transcript. <see cref="ForcedStyle"/> lets the same
/// renderer draw reasoning ("thinking") text dimmed and in italics.
/// </summary>
internal sealed class TranscriptSink(TranscriptView view, MdStyle forcedStyle = MdStyle.None) : IStyledTextSink
{
    public MdStyle ForcedStyle { get; } = forcedStyle;

    public void Write(string text, MdStyle style) => view.Append(new Run(text, style | ForcedStyle));

    public void NewLine() => view.NewLine();

    public void Complete()
    {
    }
}
