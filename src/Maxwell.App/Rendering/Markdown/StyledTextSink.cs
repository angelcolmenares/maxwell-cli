namespace Maxwell.App.Rendering.Markdown;

/// <summary>
/// Where <see cref="MarkdownStreamWriter"/> puts what it renders: styled runs of text and line
/// breaks. The writer decides layout (what each line is, wrapping, tables); a sink decides how a
/// style looks - ANSI escape sequences on a console (<see cref="AnsiTextSink"/>), colour
/// attributes in a full-screen UI.
/// </summary>
internal interface IStyledTextSink
{
    /// <summary>Appends text in a style. The text never contains a line break.</summary>
    void Write(string text, TextStyle style);

    /// <summary>Ends the current line.</summary>
    void NewLine();

    /// <summary>The writer is done (for now): leave the output in a clean state.</summary>
    void Complete();
}

/// <summary>
/// Writes to a console: styles become ANSI escape sequences (when <paramref name="ansi"/> is on),
/// emitted only when the style changes, and reset at the end of every line so colours never bleed
/// into whatever is printed next.
/// </summary>
internal sealed class AnsiTextSink(TextWriter output, bool ansi) : IStyledTextSink
{
    private TextStyle? _current; // what the terminal is set to; null = unknown

    public void Write(string text, TextStyle style)
    {
        if (ansi && _current != style)
        {
            output.Write(style == TextStyle.None ? Sgr.Reset : Sgr.For(style));
            _current = style;
        }

        output.Write(text);
    }

    public void NewLine()
    {
        ResetStyle();
        output.Write('\n');
    }

    public void Complete() => ResetStyle();

    private void ResetStyle()
    {
        if (ansi && _current is not TextStyle.None)
        {
            output.Write(Sgr.Reset);
            _current = TextStyle.None;
        }
    }
}
