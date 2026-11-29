using Maxwell.Agents.Attachments;
using Maxwell.Cli;

namespace Maxwell.Agents.Tests;

public sealed class AttachmentPathCompletionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-complete-" + Guid.NewGuid().ToString("N"));

    public AttachmentPathCompletionTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "Maxwell.Agents"));
        Directory.CreateDirectory(Path.Combine(_root, "src", "Maxwell.Cli"));
        Directory.CreateDirectory(Path.Combine(_root, "my docs"));
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        File.WriteAllText(Path.Combine(_root, "README.md"), "");
        File.WriteAllText(Path.Combine(_root, "report-q3.pdf"), "");
        File.WriteAllText(Path.Combine(_root, "report-q4.pdf"), "");
        File.WriteAllText(Path.Combine(_root, "my docs", "plan final.docx"), "");
        File.WriteAllText(Path.Combine(_root, "src", "Maxwell.Cli", "Program.cs"), "");

        // Smart-case fixtures: names that differ in case but can coexist on any file system.
        Directory.CreateDirectory(Path.Combine(_root, "case"));
        foreach (var name in new[] { "Notes.md", "notes.txt", "Draft-a.md", "DRAFT-b.md", "CHANGELOG.md", "CHANGELOG.txt" })
        {
            File.WriteAllText(Path.Combine(_root, "case", name), "");
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- AttachmentPathCompleter --------------------------------------------------------

    [Fact]
    public void Completes_a_unique_file_and_closes_it_with_a_space()
    {
        var completion = Complete("summarize @READ");
        Assert.Equal("summarize @README.md ", Apply("summarize @READ", completion!, completion!.RenderCommonPrefix()));
    }

    [Fact]
    public void Falls_back_to_ignoring_case_and_uses_the_casing_on_disk()
    {
        var completion = Complete("@readme");
        Assert.Equal("@README.md ", completion!.RenderCommonPrefix());
    }

    [Fact]
    public void Smart_case_prefers_names_that_match_the_typed_case_exactly()
    {
        // Exact-case matches win, like bash on Linux...
        Assert.Equal("@case/Notes.md ", Complete("@case/Not")!.RenderCommonPrefix());
        Assert.Equal("@case/notes.txt ", Complete("@case/not")!.RenderCommonPrefix());

        // ...and only when nothing matches exactly does it fall back to ignoring case.
        var fallback = Complete("@case/NOT")!;
        Assert.Equal(new[] { "Notes.md", "notes.txt" }, fallback.Candidates.Select(c => c.Name).ToArray());
    }

    [Fact]
    public void Case_insensitive_fallback_only_extends_what_all_candidates_share_exactly()
    {
        // Both start with "CHANGELOG." on disk: the typed casing is replaced by the real one.
        Assert.Equal("@case/CHANGELOG.", Complete("@case/changelog")!.RenderCommonPrefix());

        // "Draft-a.md" and "DRAFT-b.md" disagree on case: no half-right "@case/Draft-" prefix,
        // Tab lists them instead and cycling inserts each full name.
        var completion = Complete("@case/draft")!;
        Assert.False(completion.CanExtend);
        Assert.Equal(new[] { "Draft-a.md", "DRAFT-b.md" }, completion.Candidates.Select(c => c.Name).ToArray());
        Assert.Equal("@case/DRAFT-b.md ", completion.Render(completion.Candidates[1]));
    }

    [Fact]
    public void Files_that_differ_only_in_case_are_told_apart_on_case_sensitive_file_systems()
    {
        var dir = Path.Combine(_root, "linux");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Readme.md"), "");
        File.WriteAllText(Path.Combine(dir, "README.md"), "");
        if (Directory.GetFiles(dir).Length < 2)
        {
            return; // Windows / default macOS: the second write hit the same file - nothing to test.
        }

        Assert.Equal("@linux/Readme.md ", Complete("@linux/Read")!.RenderCommonPrefix());
        Assert.Equal("@linux/README.md ", Complete("@linux/READ")!.RenderCommonPrefix());

        // No exact match: both offered, and Tab doesn't invent a prefix that only one of them has.
        var both = Complete("@linux/readme")!;
        Assert.Equal(2, both.Candidates.Count);
        Assert.False(both.CanExtend);
    }

    [Fact]
    public void Completes_a_directory_with_a_trailing_separator()
    {
        Assert.Equal("@src/", Complete("@sr")!.RenderCommonPrefix());
    }

    [Fact]
    public void Extends_to_the_common_prefix_when_ambiguous()
    {
        var completion = Complete("@rep")!;
        Assert.True(completion.CanExtend);
        Assert.Equal("@report-q", completion.RenderCommonPrefix());
        Assert.Equal(new[] { "report-q3.pdf", "report-q4.pdf" }, completion.Candidates.Select(c => c.Name).ToArray());
    }

    [Fact]
    public void Ambiguous_without_a_longer_prefix_cannot_extend()
    {
        var completion = Complete("@src/Maxwell.")!;
        Assert.False(completion.CanExtend);
        Assert.Equal(2, completion.Candidates.Count);
        Assert.Equal("@src/Maxwell.Cli/", completion.Render(completion.Candidates[1]));
    }

    [Fact]
    public void Lists_directories_first_and_hides_dot_entries()
    {
        var names = Complete("@")!.Candidates.Select(c => c.DisplayName).ToArray();
        Assert.Equal(new[] { "case/", "my docs/", "src/", "README.md", "report-q3.pdf", "report-q4.pdf" }, names);
        Assert.Contains(Complete("@.")!.Candidates, c => c.Name == ".git");
    }

    [Fact]
    public void Paths_with_spaces_switch_to_the_quoted_form()
    {
        Assert.Equal("@\"my docs/", Complete("@my")!.RenderCommonPrefix());
        Assert.Equal("@\"my docs/plan final.docx\" ", Complete("@\"my docs/pl")!.RenderCommonPrefix());
    }

    [Fact]
    public void Completes_the_token_under_the_cursor_not_the_end_of_the_line()
    {
        const string line = "compare @rep and @READ please";
        var cursor = line.IndexOf(" and", StringComparison.Ordinal);
        var completion = AttachmentPathCompleter.Complete(line, cursor, _root)!;
        Assert.Equal(line.IndexOf('@'), completion.ReplaceStart);
        Assert.Equal("@rep".Length, completion.ReplaceLength);
    }

    [Fact]
    public void Ignores_emails_words_and_closed_quotes()
    {
        Assert.Null(Complete("mail me at bob@READ"));
        Assert.Null(Complete("plain words"));
        Assert.Null(Complete("@\"my docs\""));
        Assert.NotNull(Complete("@\"my docs/plan final.docx\" and @READ"));
    }

    [Fact]
    public void Returns_null_when_nothing_matches_or_directory_is_missing()
    {
        Assert.Null(Complete("@zzz"));
        Assert.Null(Complete("@nope/Pro"));
    }

    // ---- LineEditorState (Tab behaviour and editing keys) ---------------------------------

    [Fact]
    public void Tab_completes_then_lists_then_cycles()
    {
        var state = Editor();
        Type(state, "@src/Maxwell.");

        // Nothing to extend: the first Tab asks to list the candidates.
        var listed = state.Handle(Key(ConsoleKey.Tab, '\t'));
        Assert.Equal(EditAction.ShowCandidates, listed.Action);
        Assert.Equal(2, listed.Candidates!.Count);

        // Next Tabs cycle through them, Shift+Tab goes back.
        state.Handle(Key(ConsoleKey.Tab, '\t'));
        Assert.Equal("@src/Maxwell.Agents/", state.Text);
        state.Handle(Key(ConsoleKey.Tab, '\t'));
        Assert.Equal("@src/Maxwell.Cli/", state.Text);
        state.Handle(Key(ConsoleKey.Tab, '\t', shift: true));
        Assert.Equal("@src/Maxwell.Agents/", state.Text);

        // Typing ends the cycle; the next Tab completes inside the chosen directory.
        Type(state, "x");
        Assert.Equal("@src/Maxwell.Agents/x", state.Text);
    }

    [Fact]
    public void Tab_walks_down_a_path_one_level_at_a_time()
    {
        var state = Editor();
        Type(state, "look at @sr");
        state.Handle(Key(ConsoleKey.Tab, '\t'));
        Assert.Equal("look at @src/", state.Text);
        Type(state, "Maxwell.C");
        state.Handle(Key(ConsoleKey.Tab, '\t'));
        Assert.Equal("look at @src/Maxwell.Cli/", state.Text);
        state.Handle(Key(ConsoleKey.Tab, '\t'));
        Assert.Equal("look at @src/Maxwell.Cli/Program.cs ", state.Text);
        Assert.Equal(state.Text.Length, state.Cursor);
    }

    [Fact]
    public void AltGr_at_sign_is_typed_not_treated_as_a_shortcut()
    {
        // Spanish / Latin American layouts: '@' is AltGr+Q or AltGr+2, reported as Ctrl+Alt.
        var state = Editor();
        state.Handle(new ConsoleKeyInfo('@', ConsoleKey.Q, shift: false, alt: true, control: true));
        Assert.Equal("@", state.Text);
    }

    [Fact]
    public void Editing_keys_and_history_work()
    {
        var state = Editor();
        Type(state, "hola mundo");
        state.Handle(Key(ConsoleKey.Home, '\0'));
        state.Handle(Key(ConsoleKey.Delete, '\0'));
        Assert.Equal("ola mundo", state.Text);
        state.Handle(Key(ConsoleKey.End, '\0'));
        state.Handle(Key(ConsoleKey.W, '\u0017', control: true)); // Ctrl+W
        Assert.Equal("ola ", state.Text);
        Assert.Equal(EditAction.Submit, state.Handle(Key(ConsoleKey.Enter, '\r')).Action);

        state.Reset();
        Type(state, "draft");
        state.Handle(Key(ConsoleKey.UpArrow, '\0'));
        Assert.Equal("ola ", state.Text);
        state.Handle(Key(ConsoleKey.DownArrow, '\0'));
        Assert.Equal("draft", state.Text);
    }

    [Fact]
    public void Ctrl_D_on_an_empty_line_ends_input()
    {
        Assert.Equal(EditAction.EndOfInput, Editor().Handle(Key(ConsoleKey.D, '\u0004', control: true)).Action);
    }

    // ---- helpers ------------------------------------------------------------------------

    private PathCompletion? Complete(string line) => AttachmentPathCompleter.Complete(line, line.Length, _root);

    private static string Apply(string line, PathCompletion completion, string replacement) =>
        line.Remove(completion.ReplaceStart, completion.ReplaceLength).Insert(completion.ReplaceStart, replacement);

    private LineEditorState Editor() => new((line, cursor) => AttachmentPathCompleter.Complete(line, cursor, _root));

    private static void Type(LineEditorState state, string text)
    {
        foreach (var c in text)
        {
            state.Handle(new ConsoleKeyInfo(c, ConsoleKey.A, shift: false, alt: false, control: false));
        }
    }

    private static ConsoleKeyInfo Key(ConsoleKey key, char c, bool shift = false, bool control = false) =>
        new(c, key, shift, alt: false, control);
}
