using Maxwell.App.Rendering.Markdown;
using Maxwell.Tui;
using Terminal.Gui.Drawing;
using MdStyle = Maxwell.App.Rendering.Markdown.TextStyle;
using TgAttribute = Terminal.Gui.Drawing.Attribute;
using TgStyle = Terminal.Gui.Drawing.TextStyle;

namespace Maxwell.Agents.Tests;

/// <summary>maxwell-tui's transcript: Markdown output into lines, the console's palette, fitted live lines.</summary>
public sealed class TuiTranscriptTests
{
    private static readonly TgAttribute Normal = new(new Color(ColorName16.Gray), new Color(ColorName16.Black));

    [Theory]
    [InlineData((int)(MdStyle.Bold), ColorName16.Gray, TgStyle.Bold)]
    [InlineData((int)(MdStyle.Italic), ColorName16.Gray, TgStyle.Italic)]
    [InlineData((int)(MdStyle.Code), ColorName16.Yellow, TgStyle.None)]
    [InlineData((int)(MdStyle.CodeBlock), ColorName16.Yellow, TgStyle.None)]
    [InlineData((int)(MdStyle.Link), ColorName16.BrightBlue, TgStyle.Underline)]
    [InlineData((int)(MdStyle.Heading1), ColorName16.BrightMagenta, TgStyle.Bold | TgStyle.Underline)]
    [InlineData((int)(MdStyle.Heading2), ColorName16.BrightCyan, TgStyle.Bold)]
    [InlineData((int)(MdStyle.Muted | MdStyle.Italic), ColorName16.DarkGray, TgStyle.Italic)]
    [InlineData((int)(MdStyle.Strike), ColorName16.Gray, TgStyle.Strikethrough)]
    public void Markdown_styles_use_the_console_palette_on_the_view_background(int style, ColorName16 foreground, TgStyle flags)
    {
        // (int: MdStyle is internal, and a public test method can't take it as a parameter)
        var attribute = TranscriptView.AttributeFor(new Run("x", (MdStyle)style), Normal);
        Assert.Equal(new Color(foreground), attribute.Foreground);
        Assert.Equal(Normal.Background, attribute.Background);
        Assert.Equal(flags, attribute.Style);
    }

    [Fact]
    public void Labels_and_outcomes_get_their_accent_colours()
    {
        Assert.Equal(new Color(ColorName16.BrightCyan), TranscriptView.AttributeFor(new Run("Maxwell> ", Accent: Accent.AgentLabel), Normal).Foreground);
        Assert.Equal(new Color(ColorName16.BrightGreen), TranscriptView.AttributeFor(new Run("you> ", Accent: Accent.UserLabel), Normal).Foreground);
        Assert.Equal(new Color(ColorName16.Yellow), TranscriptView.AttributeFor(new Run("✗", Accent: Accent.Warning), Normal).Foreground);
    }

    [Fact]
    public void Markdown_renders_into_transcript_lines()
    {
        var view = new TranscriptView(() => 40);
        var writer = new MarkdownStreamWriter(new TranscriptSink(view), () => view.WrapWidth);

        writer.Write("# Title\nSome **bold** text that is long enough to wrap at forty columns.\n- item");
        writer.Complete();

        Assert.Equal(
            new[] { "Title", "Some bold text that is long enough to", "wrap at forty columns.", "• item", "" },
            view.Lines.Select(line => string.Concat(line.Select(run => run.Text))).ToArray());
        Assert.Contains(view.Lines[1], run => run is { Text: "bold", Style: MdStyle.Bold });
    }

    [Fact]
    public void Reasoning_is_forced_dim_and_italic()
    {
        var view = new TranscriptView(() => 80);
        var writer = new MarkdownStreamWriter(new TranscriptSink(view, MdStyle.Muted | MdStyle.Italic), () => view.WrapWidth);

        writer.Write("thinking about **it**");
        writer.Complete();

        Assert.All(view.Lines[0], run => Assert.True(run.Style.HasFlag(MdStyle.Muted) && run.Style.HasFlag(MdStyle.Italic)));
    }

    [Fact]
    public void Live_lines_are_shortened_to_fit_instead_of_cut()
    {
        var view = new TranscriptView(() => 30);
        view.SetLine(0, [new Run("  ✗ bash  rm -rf build  2.8s - the user said no")]);

        var text = string.Concat(view.Lines[0].Select(run => run.Text));
        Assert.Equal(view.WrapWidth, TextWidth.Of(text));
        Assert.EndsWith("…", text);
    }
}
