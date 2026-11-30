using Maxwell.App.Rendering.Markdown;

namespace Maxwell.Agents.Tests;

public sealed class MarkdownRenderingTests
{
    [Fact]
    public void Paragraphs_wrap_at_word_boundaries()
    {
        Assert.Equal(
            "The quick brown fox\njumps over the lazy\ndog and keeps\nrunning far away\n",
            Render("The quick brown fox jumps over the lazy dog and keeps running far away", width: 20));
    }

    [Fact]
    public void Inline_markers_become_styles_and_disappear()
    {
        Assert.Equal(
            "Use bold, italic, code and old text.\n",
            Render("Use **bold**, *italic*, `code` and ~~old~~ text."));
    }

    [Fact]
    public void Inline_styles_apply_to_the_marked_text_only()
    {
        var formatter = new InlineFormatter();
        var segments = "x **bold** *it* `code` ~~gone~~ ***both*** y"
            .Split(' ')
            .SelectMany(word => formatter.Format(word))
            .Select(segment => (segment.Text, segment.Style))
            .ToArray();

        Assert.Equal(
            new[]
            {
                ("x", TextStyle.None), ("bold", TextStyle.Bold), ("it", TextStyle.Italic), ("code", TextStyle.Code),
                ("gone", TextStyle.Strike), ("both", TextStyle.Bold | TextStyle.Italic), ("y", TextStyle.None),
            },
            segments);
    }

    [Fact]
    public void Characters_meant_literally_are_kept()
    {
        const string text = "a*b, snake_case, __init__, 2 * 3, array[0] and [1]";
        Assert.Equal(text + "\n", Render(text));
        Assert.Equal("*not italic*\n", Render(@"\*not italic\*"));
        Assert.Equal("--flag value\n", Render("--flag value"));
    }

    [Fact]
    public void Links_show_their_text_then_the_url()
    {
        Assert.Equal("See the docs (https://x.dev) now.\n", Render("See [the docs](https://x.dev) now."));
        Assert.Equal("https://x.dev\n", Render("[https://x.dev](https://x.dev)"));
    }

    [Fact]
    public void Headings_and_lists()
    {
        const string markdown = "# Title\n\nSome text.\n\n- one\n- two\n  - nested\n1. first\n2. second\n- [ ] todo\n- [x] done\n";
        Assert.Equal(
            "Title\n\nSome text.\n\n• one\n• two\n  ◦ nested\n1. first\n2. second\n☐ todo\n☑ done\n",
            Render(markdown));
    }

    [Fact]
    public void List_items_and_quotes_wrap_under_their_own_text()
    {
        Assert.Equal("• alpha beta gamma\n  delta epsilon\n", Render("- alpha beta gamma delta epsilon", width: 20));
        Assert.Equal("│ quoted text that\n│ wraps\n", Render("> quoted text that wraps", width: 20));
    }

    [Fact]
    public void Code_fences_are_verbatim_and_keep_their_fence_lines()
    {
        const string markdown = "```cs\nvar x = a*b; // **not bold** [x](y)\n\n    indented\n```\nafter";
        Assert.Equal("```cs\nvar x = a*b; // **not bold** [x](y)\n\n    indented\n```\nafter\n", Render(markdown));
    }

    [Fact]
    public void Rules_are_told_apart_from_bold_and_list_items()
    {
        Assert.Equal("above\n\n──────────\nbelow\n", Render("above\n\n---\nbelow", width: 10));
        Assert.Equal("bold at line start\n", Render("**bold** at line start"));
        Assert.Equal("• item\n", Render("* item"));
    }

    [Fact]
    public void Blank_lines_collapse_and_leading_trailing_ones_are_dropped()
    {
        Assert.Equal("Hello\n\nWorld\n", Render("\n\nHello\n\n\n\nWorld\n\n"));
    }

    [Fact]
    public void After_the_agent_label_a_paragraph_continues_but_blocks_start_a_new_line()
    {
        Assert.Equal("Hi there\n", Render("Hi there", startColumn: 9));
        Assert.Equal("\nTitle\n", Render("# Title", startColumn: 9));
        Assert.Equal("\n• a\n", Render("- a", startColumn: 9));
    }

    [Fact]
    public void Tables_get_borders_and_alignment()
    {
        const string markdown = "| Tool | Time |\n|------|-----:|\n| bash | 12.4s |\n| read | 0.1s |\nafter";
        Assert.Equal(
            "┌──────┬───────┐\n" +
            "│ Tool │  Time │\n" +
            "├──────┼───────┤\n" +
            "│ bash │ 12.4s │\n" +
            "│ read │  0.1s │\n" +
            "└──────┴───────┘\n" +
            "after\n",
            Render(markdown));
    }

    [Fact]
    public void Wide_tables_shrink_and_wrap_cells()
    {
        const string markdown = "| a | long text here please |\n|---|---|\n| b | x |";
        Assert.Equal(
            "┌───┬──────────────┐\n" +
            "│ a │ long text    │\n" +
            "│   │ here please  │\n" +
            "├───┼──────────────┤\n" +
            "│ b │ x            │\n" +
            "└───┴──────────────┘\n",
            Render(markdown, width: 20));
    }

    [Fact]
    public void A_held_back_table_is_reported_row_by_row_and_cleared_before_it_is_drawn()
    {
        var output = new StringWriter();
        var writer = new MarkdownStreamWriter(output, () => 80, ansi: false);
        var calls = new List<(int Rows, string OutputSoFar)>();
        writer.TablePending = rows => calls.Add((rows, output.ToString()));

        writer.Write("Intro\n| a | b |\n|---|---|\n| 1 | 2 |\nafter");
        writer.Complete();

        Assert.Equal(new[] { 1, 2, 3, 0 }, calls.Select(c => c.Rows).ToArray());
        Assert.All(calls, call => Assert.Equal("Intro\n", call.OutputSoFar)); // nothing of the table written yet
        Assert.StartsWith("Intro\n┌", output.ToString());
    }

    [Fact]
    public void Tables_with_emoji_and_cjk_keep_their_borders_aligned()
    {
        const string markdown =
            "| Detalle | Valor |\n|---|---|\n| Estado | ✅ Merged |\n| Método | Squash merge (fast-forward) |\n| Idioma | 日本語 🇨🇴 ❤️ |";

        var lines = Render(markdown).TrimEnd('\n').Split('\n');

        // Every line of the box is exactly as wide on screen as the top border.
        var expected = TextWidth.Of(lines[0]);
        Assert.All(lines, line => Assert.Equal(expected, TextWidth.Of(line)));
        Assert.Contains("│ Estado  │ ✅ Merged                   │", lines);
    }

    [Fact]
    public void Wide_characters_count_as_two_columns_when_wrapping()
    {
        // 5 emoji = 10 columns: in a 9-column terminal the 5th goes to the next line.
        Assert.Equal("🚀 🚀 🚀\n🚀 🚀\n", Render("🚀 🚀 🚀 🚀 🚀", width: 9));
    }

    [Theory]
    [InlineData("abc", 3)]
    [InlineData("Método", 6)]
    [InlineData("e\u0301", 1)]         // e + combining acute accent
    [InlineData("✅", 2)]
    [InlineData("✓ ☐ ☑ → •", 9)]       // text-style symbols stay narrow
    [InlineData("❤️", 2)]               // U+2764 + VS16
    [InlineData("日本語", 6)]
    [InlineData("🇨🇴", 2)]               // flag: two regional indicators
    [InlineData("👨‍👩‍👧", 2)]           // ZWJ family sequence
    public void Measures_terminal_columns_not_string_length(string text, int width) =>
        Assert.Equal(width, TextWidth.Of(text));

    [Fact]
    public void Splits_between_whole_characters()
    {
        Assert.Equal(("ab", "✅c"), TextWidth.Split("ab✅c", 3));
        Assert.Equal(("ab✅", "c"), TextWidth.Split("ab✅c", 4));
        Assert.Equal(("🇨🇴", "x"), TextWidth.Split("🇨🇴x", 1)); // at least one character, never half a flag
    }

    [Fact]
    public void Pipe_rows_without_a_separator_are_left_as_written()
    {
        Assert.Equal("| just | pipes |\n", Render("| just | pipes |"));
    }

    [Fact]
    public void Output_does_not_depend_on_how_the_text_is_chunked()
    {
        const string markdown =
            "Intro with **bold** and a [link](http://a.b).\n\n## Steps\n\n1. Run `dotnet test`\n2. Check *all* results\n" +
            "   continued line\n\n> note: careful\n\n```bash\necho \"**raw**\"\n```\n\n| k | v |\n|:-:|---|\n| x | `y|z` |\n\n---\nEnd";

        var whole = Render(markdown, width: 30);
        Assert.Equal(whole, Render(markdown, width: 30, chunkSize: 1));
        Assert.Equal(whole, Render(markdown, width: 30, chunkSize: 7));
    }

    [Fact]
    public void Ansi_styles_are_written_and_reset_at_line_end()
    {
        Assert.Equal("\u001b[0;1mb\u001b[0m\n", Render("**b**", ansi: true));
        Assert.Equal("\u001b[0;33mx\u001b[0m\n", Render("`x`", ansi: true));
    }

    [Fact]
    public void Table_rows_split_on_unescaped_pipes_outside_code()
    {
        Assert.Equal(new[] { "a", "b|c", "`d|e`" }, MarkdownTable.SplitRow(@"| a | b\|c | `d|e` |").ToArray());
    }

    [Fact]
    public void Other_destinations_receive_styled_runs_and_line_breaks()
    {
        // What a full-screen UI gets instead of escape sequences: text, its style, and line ends.
        var sink = new RecordingSink();
        var writer = new MarkdownStreamWriter(sink, () => 80);

        writer.Write("# Title\nSome **bold** and `code`.\n- item");
        writer.Complete();

        Assert.Equal(
            new[]
            {
                "Title:Heading1", "⏎",
                "Some:None", " :None", "bold:Bold", " :None", "and:None", " :None", "code:Code", ".:None", "⏎",
                "• :Muted", "item:None", "⏎", "■",
            },
            sink.Events.ToArray());
    }

    private sealed class RecordingSink : IStyledTextSink
    {
        public List<string> Events { get; } = [];

        public void Write(string text, TextStyle style) => Events.Add($"{text}:{style}");

        public void NewLine() => Events.Add("⏎");

        public void Complete() => Events.Add("■");
    }

    private static string Render(string markdown, int width = 80, int startColumn = 0, int chunkSize = int.MaxValue, bool ansi = false)
    {
        var output = new StringWriter();
        var writer = new MarkdownStreamWriter(output, () => width, ansi, startColumn);
        for (var i = 0; i < markdown.Length; i += chunkSize)
        {
            writer.Write(markdown.Substring(i, Math.Min(chunkSize, markdown.Length - i)));
        }

        writer.Complete();
        return output.ToString();
    }
}
