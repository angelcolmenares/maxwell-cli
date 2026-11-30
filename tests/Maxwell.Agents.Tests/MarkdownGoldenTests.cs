using System.Runtime.CompilerServices;
using System.Text;
using Maxwell.App.Rendering.Markdown;

namespace Maxwell.Agents.Tests;

/// <summary>
/// Pins the console Markdown output byte for byte - escape sequences included - so refactoring the
/// renderer (e.g. to also draw into the TUI) can't change what maxwell-cli shows. The expected
/// output is Golden/markdown-console.txt, generated from the renderer as it was before the refactor.
///
/// After an intended change to the console output, regenerate it with
/// <c>MAXWELL_UPDATE_GOLDEN=1 dotnet test --filter MarkdownGoldenTests</c> and review the diff.
/// </summary>
public sealed class MarkdownGoldenTests
{
    private const string Document = """
        I'll check the **test results** first, then *summarize* them with `code`, ~~old~~ and \*escaped\*.

        # Release notes
        ## Summary

        All **181 tests** pass. A few notes, see [the README](https://github.com/x/y#readme) and [https://x.dev](https://x.dev):

        - `ToolActivityTests` covers the *wrapper* and hook blocks
        - The renderer wraps long list items under their own text instead of at column zero, even with ✅ emoji 🚀
          - nested item with snake_case, __init__, a*b and array[0]
        1. first
        2. second with a long line that should wrap around nicely under its own text
        - [ ] add caching
        - [x] done

        > Tip: quotes wrap too, keeping their bar on every line they occupy in the terminal

        | Suite | Tests | Time |
        |:------|------:|:----:|
        | Markdown | 17 | 0.2s |
        | Tools ✅ | 8 | 0.1s |
        | 日本語 | 3 | 1.0s |

        ```bash
        dotnet test --filter "**Markdown**"   # not *italic*
        ```

        ---
        | not | a table |
        Done.
        """;

    private static readonly (string Name, int Width, int StartColumn, bool Ansi, int ChunkSize)[] Cases =
    [
        ("ansi, 80 columns, whole", 80, 0, true, int.MaxValue),
        ("ansi, 80 columns, 1 char at a time", 80, 0, true, 1),
        ("ansi, 32 columns, 7 chars at a time", 32, 0, true, 7),
        ("ansi, after a 9-column label", 60, 9, true, 3),
        ("plain, 40 columns", 40, 0, false, 5),
    ];

    [Fact]
    public void Console_output_is_unchanged()
    {
        var actual = new StringBuilder();
        foreach (var (name, width, startColumn, ansi, chunkSize) in Cases)
        {
            actual.Append("===== ").Append(name).Append(" =====\n");
            actual.Append(Render(Document, width, startColumn, ansi, chunkSize).Replace("\u001b", "\\e"));
            actual.Append("===== end =====\n");
        }

        var file = GoldenFile();
        if (Environment.GetEnvironmentVariable("MAXWELL_UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(file, actual.ToString());
        }

        var expected = File.ReadAllText(file).ReplaceLineEndings("\n");
        var lines = actual.ToString().Split('\n');
        var expectedLines = expected.Split('\n');
        for (var i = 0; i < Math.Max(lines.Length, expectedLines.Length); i++)
        {
            var got = i < lines.Length ? lines[i] : "<missing>";
            var want = i < expectedLines.Length ? expectedLines[i] : "<missing>";
            Assert.True(got == want, $"line {i + 1} differs:\n  expected: {want}\n  actual:   {got}");
        }
    }

    private static string Render(string markdown, int width, int startColumn, bool ansi, int chunkSize)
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

    private static string GoldenFile([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "Golden", "markdown-console.txt");
}
