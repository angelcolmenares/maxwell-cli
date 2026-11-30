using System.Text;

namespace Maxwell.App.Rendering.Markdown;

/// <summary>How a piece of rendered Markdown looks. Combined as flags: <c>Bold | Link</c>, ...</summary>
[Flags]
internal enum TextStyle
{
    None = 0,
    Bold = 1 << 0,
    Italic = 1 << 1,
    Underline = 1 << 2,
    Strike = 1 << 3,

    /// <summary>Inline <c>`code`</c>.</summary>
    Code = 1 << 4,

    /// <summary>Lines inside a ``` fenced block.</summary>
    CodeBlock = 1 << 5,

    Link = 1 << 6,
    Heading1 = 1 << 7,
    Heading2 = 1 << 8,
    Heading3 = 1 << 9,

    /// <summary>Secondary text: fence lines, rules, table borders, link URLs, quotes.</summary>
    Muted = 1 << 10,
}

/// <summary>A run of text in one style.</summary>
internal readonly record struct Segment(string Text, TextStyle Style);

internal static class Sgr
{
    public const string Reset = "\u001b[0m";

    /// <summary>
    /// The ANSI escape for a style. Sticks to the 16 basic colours and the widely supported
    /// attributes (bold, italic, underline, strikethrough) so it reads the same in Windows Terminal,
    /// VS Code and the usual Linux/macOS terminals; dim text uses "bright black" rather than SGR 2,
    /// which some terminals ignore.
    /// </summary>
    public static string For(TextStyle style)
    {
        var codes = new StringBuilder("\u001b[0");

        var bold = style.HasFlag(TextStyle.Bold) || style.HasFlag(TextStyle.Heading1) ||
                   style.HasFlag(TextStyle.Heading2) || style.HasFlag(TextStyle.Heading3);
        if (bold) codes.Append(";1");
        if (style.HasFlag(TextStyle.Italic)) codes.Append(";3");
        if (style.HasFlag(TextStyle.Underline) || style.HasFlag(TextStyle.Link) || style.HasFlag(TextStyle.Heading1)) codes.Append(";4");
        if (style.HasFlag(TextStyle.Strike)) codes.Append(";9");

        // One colour; the most specific wins.
        var color = style switch
        {
            _ when style.HasFlag(TextStyle.Code) || style.HasFlag(TextStyle.CodeBlock) => ";33", // yellow
            _ when style.HasFlag(TextStyle.Link) => ";94",                                        // bright blue
            _ when style.HasFlag(TextStyle.Heading1) => ";95",                                    // bright magenta
            _ when style.HasFlag(TextStyle.Heading2) => ";96",                                    // bright cyan
            _ when style.HasFlag(TextStyle.Heading3) => ";97",                                    // bright white
            _ when style.HasFlag(TextStyle.Muted) => ";90",                                       // grey
            _ => string.Empty,
        };

        return codes.Append(color).Append('m').ToString();
    }
}
