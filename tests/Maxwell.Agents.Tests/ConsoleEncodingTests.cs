using System.Text;
using Maxwell.App;

namespace Maxwell.Agents.Tests;

/// <summary>Maxwell's console is UTF-8 while it runs on Windows, and the original code pages come back after.</summary>
public sealed class ConsoleEncodingTests
{
    static ConsoleEncodingTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private sealed class FakeConsole(Encoding output, Encoding input)
    {
        public Encoding Output { get; set; } = output;
        public Encoding Input { get; set; } = input;
        public int Sets { get; private set; }

        public Action? UseUtf8() => ConsoleEncoding.UseUtf8(() => Output, e => { Output = e; Sets++; }, () => Input, e => { Input = e; Sets++; });
    }

    [Fact]
    public void A_legacy_code_page_is_switched_to_UTF8_and_put_back()
    {
        var cp850 = Encoding.GetEncoding(850);
        var console = new FakeConsole(cp850, cp850);

        var restore = console.UseUtf8();

        Assert.Equal((65001, 65001), (console.Output.CodePage, console.Input.CodePage));
        Assert.Empty(console.Output.GetPreamble()); // no byte-order mark into pipes and files
        restore!();
        Assert.Equal((850, 850), (console.Output.CodePage, console.Input.CodePage));
    }

    [Fact]
    public void A_console_already_in_UTF8_is_left_alone()
    {
        var console = new FakeConsole(Encoding.UTF8, Encoding.UTF8); // e.g. after `dotnet run`
        Assert.Null(console.UseUtf8());
        Assert.Equal(0, console.Sets);
    }

    [Fact]
    public void No_console_is_no_problem()
    {
        Assert.Null(ConsoleEncoding.UseUtf8(() => throw new IOException("no console"), _ => { }, () => Encoding.UTF8, _ => { }));

        // A console that refuses the change: nothing to put back, no exception.
        var cp850 = Encoding.GetEncoding(850);
        Assert.Null(ConsoleEncoding.UseUtf8(() => cp850, _ => throw new IOException("refused"), () => cp850, _ => throw new IOException("refused")));
    }
}
