using Maxwell.Cli;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>The prompt with emoji, CJK and accents: the cursor moves, deletes and sits by whole characters and columns.</summary>
public sealed class LineEditorWideTextTests
{
    private static readonly ConsoleKeyInfo Left = new('\0', ConsoleKey.LeftArrow, false, false, false);
    private static readonly ConsoleKeyInfo Right = new('\0', ConsoleKey.RightArrow, false, false, false);
    private static readonly ConsoleKeyInfo Backspace = new('\b', ConsoleKey.Backspace, false, false, false);
    private static readonly ConsoleKeyInfo Delete = new('\0', ConsoleKey.Delete, false, false, false);
    private static readonly ConsoleKeyInfo Home = new('\0', ConsoleKey.Home, false, false, false);

    private static LineEditorState Typed(string text)
    {
        var state = new LineEditorState((_, _) => null);
        foreach (var c in text)
        {
            state.Handle(new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false)); // an emoji arrives as two keys
        }

        return state;
    }

    [Theory]
    [InlineData("ok 👍", "ok ")]           // a surrogate pair
    [InlineData("ok 👍🏽", "ok ")]          // emoji + skin tone: one character
    [InlineData("vamos 🇨🇴", "vamos ")]    // a flag: two regional indicators
    [InlineData("café", "caf")]      // e + combining accent
    [InlineData("日本語", "日本")]
    public void BackspaceDeletesAWholeCharacter(string typed, string expected)
    {
        var state = Typed(typed);
        state.Handle(Backspace);
        Assert.Equal(expected, state.Text);
        Assert.Equal(expected.Length, state.Cursor);
    }

    [Fact]
    public void ArrowsAndDeleteStepOverWholeCharacters()
    {
        var state = Typed("a👍🏽b");

        state.Handle(Left);
        Assert.Equal(5, state.Cursor); // before "b", after the 4-char emoji
        state.Handle(Left);
        Assert.Equal(1, state.Cursor); // before the emoji, never inside it
        state.Handle(Delete);
        Assert.Equal("ab", state.Text);

        state.Handle(Home);
        state.Handle(Right);
        Assert.Equal(1, state.Cursor);
    }

    [Theory]
    [InlineData("hola", 4, 5, 0, 9)]          // plain text: one column per char, after "you> "
    [InlineData("👍 ok", 2, 5, 0, 7)]         // after the emoji (two chars): two columns
    [InlineData("日本語", 3, 5, 0, 11)]
    [InlineData("café!", 6, 5, 0, 10)]   // the accent takes no column
    public void TheCursorIsPlacedByColumns(string text, int index, int originLeft, int row, int column) =>
        Assert.Equal((row, column), LineEditor.Locate(text, index, originLeft, width: 80));

    [Fact]
    public void AWideCharacterThatDoesNotFitWrapsWhole()
    {
        // 9 columns of "x" from column 0 in a 10-column terminal: "日" (2 columns) goes to the next row.
        Assert.Equal((1, 2), LineEditor.Locate("xxxxxxxxx日", 10, originLeft: 0, width: 10));

        // Exactly filling a row puts the cursor at the start of the next one.
        Assert.Equal((1, 0), LineEditor.Locate("xxxxxxxx日", 9, originLeft: 0, width: 10));
    }
}
