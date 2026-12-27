using Maxwell.App.Input;
using Maxwell.Cli;

namespace Maxwell.Agents.Tests;

/// <summary>Alt+V and /paste: the clipboard's image or files as @references at the cursor; old pastes cleaned up on request.</summary>
public sealed class ClipboardPasteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-paste-").FullName;

    /// <summary>Hands out a fixed content; for an image, writes a small PNG where asked.</summary>
    private sealed class FakeClipboard(Func<string, ClipboardContent> content) : IClipboardReader
    {
        public Task<ClipboardContent> ReadAsync(string imagePathWithoutExtension, CancellationToken cancellationToken = default) =>
            Task.FromResult(content(imagePathWithoutExtension));
    }

    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0x05, 0x78, 0, 0, 0x03, 0x84, 8, 2, 0, 0, 0];

    private ClipboardPaste Image() => new(_root, new FakeClipboard(target =>
    {
        File.WriteAllBytes(target + ".png", Png);
        return new ClipboardContent.Image(target + ".png");
    }));

    [Fact]
    public async Task A_screenshot_is_saved_in_maxwell_clipboard_and_referenced()
    {
        var outcome = await Image().PasteAsync();

        Assert.Matches(@"^@\.maxwell/clipboard/paste-\d{8}-\d{6}\.png$", outcome.Insert);
        Assert.Contains($"(1400x900, {Png.Length} B)", outcome.Message);
        Assert.True(File.Exists(Path.Combine(_root, outcome.Insert![1..])));
        Assert.Equal("*", File.ReadAllLines(Path.Combine(_root, ".maxwell", "clipboard", ".gitignore"))[^1]); // never committed

        var second = await Image().PasteAsync(); // the same second: a new name, not overwritten
        Assert.NotEqual(outcome.Insert, second.Insert);
    }

    [Fact]
    public async Task Copied_files_are_referenced_where_they_are()
    {
        var inside = Path.Combine(_root, "docs", "a.pdf");
        var outside = Path.Combine(Path.GetTempPath(), "mis cosas", "nota.pdf");
        var paste = new ClipboardPaste(_root, new FakeClipboard(_ => new ClipboardContent.Files([inside, outside])));

        var outcome = await paste.PasteAsync();

        Assert.Equal($"@docs/a.pdf @\"{outside.Replace('\\', '/')}\"", outcome.Insert);
        Assert.Contains("2 files from the clipboard", outcome.Message);
    }

    [Theory]
    [InlineData("text", "paste it with your terminal")]
    [InlineData("empty", "the clipboard is empty")]
    [InlineData("unavailable", "can't read the clipboard: install xclip")]
    public async Task Nothing_to_insert_says_why(string kind, string message)
    {
        ClipboardContent content = kind switch
        {
            "text" => new ClipboardContent.Text(),
            "empty" => new ClipboardContent.Empty(),
            _ => new ClipboardContent.Unavailable("install xclip to paste images"),
        };
        var outcome = await new ClipboardPaste(_root, new FakeClipboard(_ => content)).PasteAsync();
        Assert.Null(outcome.Insert);
        Assert.Contains(message, outcome.Message);
    }

    [Theory]
    [InlineData("mira", 4, "mira @x.png ")]          // after a word: a space before
    [InlineData("mira ", 5, "mira @x.png ")]
    [InlineData("a  b", 2, "a @x.png b")]            // between spaces: none added
    [InlineData("ab", 1, "a @x.png b")]              // inside a word: split it
    [InlineData("", 0, "@x.png ")]
    public void The_reference_lands_at_the_cursor_as_a_word_of_its_own(string text, int cursor, string expected)
    {
        var state = new LineEditorState((_, _) => null);
        foreach (var c in text)
        {
            state.Handle(new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false));
        }

        for (var i = text.Length; i > cursor; i--)
        {
            state.Handle(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        }

        state.Insert("@x.png");
        Assert.Equal(expected, state.Text);
    }

    [Fact]
    public async Task Old_pastes_are_offered_for_deletion_and_a_no_lasts_seven_days()
    {
        var paste = Image();
        await paste.PasteAsync();
        var folder = paste.Folder;
        var old = Path.Combine(folder, "paste-20261201-100000.png");
        File.WriteAllBytes(old, Png);
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-10));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "not a paste");
        File.SetLastWriteTime(Path.Combine(folder, "notes.txt"), DateTime.Now.AddDays(-10));

        Assert.True(paste.ShouldAsk(DateTime.Now, out var offered));
        Assert.Equal(["paste-20261201-100000.png"], offered.Select(f => f.Name)); // only old pastes

        paste.Decline();
        Assert.False(paste.ShouldAsk(DateTime.Now, out _));
        Assert.True(paste.ShouldAsk(DateTime.Now.AddDays(8), out _)); // asked again a week later

        Assert.Equal(1, ClipboardPaste.Delete(offered));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(folder, "notes.txt")));
    }

    [Fact]
    public async Task On_Linux_xclip_gives_images_files_and_text()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return;
        }

        // A stand-in for xclip that offers what FAKE says.
        var fake = Path.Combine(_root, "xclip");
        File.WriteAllText(fake, """
            #!/usr/bin/env bash
            type="${@: -1}"
            kind="$(cat "$(dirname "$0")/kind")"
            case "$kind:$type" in
              image:TARGETS) printf 'TARGETS\nimage/png\n' ;;
              image:image/png) printf 'PNGDATA' ;;
              files:TARGETS) printf 'TARGETS\ntext/uri-list\n' ;;
              files:text/uri-list) printf 'file:///tmp/a%%20b.pdf\r\n# comment\r\nfile:///tmp/c.png\r\n' ;;
              text:TARGETS) printf 'TARGETS\nUTF8_STRING\n' ;;
              *) echo "Error: target $type not available" >&2; exit 1 ;;
            esac
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var reader = new ClipboardReader(name => name == "DISPLAY" ? ":0" : null, name => name == "xclip" ? fake : "missing-" + name);
        var target = Path.Combine(_root, "shot");

        async Task<ClipboardContent> Read(string kind)
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "kind"), kind);
            return await reader.ReadAsync(target);
        }

        var image = Assert.IsType<ClipboardContent.Image>(await Read("image"));
        Assert.Equal("PNGDATA", File.ReadAllText(image.Path));
        Assert.Equal(["/tmp/a b.pdf", "/tmp/c.png"], Assert.IsType<ClipboardContent.Files>(await Read("files")).Paths);
        Assert.IsType<ClipboardContent.Text>(await Read("text"));
        Assert.IsType<ClipboardContent.Empty>(await Read("nothing"));

        Assert.Contains("install xclip", Assert.IsType<ClipboardContent.Unavailable>(await new ClipboardReader(name => name == "DISPLAY" ? ":0" : null, name => "missing-" + name).ReadAsync(target)).Reason);
        Assert.Contains("no graphical session", Assert.IsType<ClipboardContent.Unavailable>(await new ClipboardReader(_ => null).ReadAsync(target)).Reason);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
