using Maxwell.Cli;

namespace Maxwell.Agents.Tests;

public sealed class InterruptTests
{
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, shift: false, alt: false, control: true);

    [Fact]
    public void Ctrl_C_with_text_on_the_prompt_drops_the_line()
    {
        var state = new LineEditorState((_, _) => null);
        foreach (var c in "half typed")
        {
            state.Handle(new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false));
        }

        Assert.Equal(EditAction.CancelLine, state.Handle(CtrlC).Action);
        Assert.Equal(string.Empty, state.Text);
    }

    [Fact]
    public void Ctrl_C_on_an_empty_prompt_ends_input() =>
        Assert.Equal(EditAction.EndOfInput, new LineEditorState((_, _) => null).Handle(CtrlC).Action);

    [Theory]
    [InlineData("exit")]
    [InlineData("quit")]
    [InlineData(":q")]
    [InlineData("/exit")]
    [InlineData("/quit")]
    [InlineData("/q")]
    [InlineData("/EXIT")]
    public void Exit_commands(string input) => Assert.True(ChatConsole.IsExitCommand(input));

    [Theory]
    [InlineData("/quiet")]
    [InlineData("exit now")]
    [InlineData("q")]
    public void Not_exit_commands(string input) => Assert.False(ChatConsole.IsExitCommand(input));
}
