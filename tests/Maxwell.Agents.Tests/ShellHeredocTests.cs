using Maxwell.Agents.Permissions;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>A heredoc's body is the command's input, not commands (unless it runs $(...) inside).</summary>
public sealed class ShellHeredocTests
{
    private const string PythonScript = """
        cd ~/Documents/ignacio && python - <<'EOF'
        import openpyxl
        wb = openpyxl.load_workbook("Precios-PC-IA.xlsx", data_only=False)
        print("SHEETS:", wb.sheetnames)
        for ws in wb.worksheets:
            print(ws.title, ws.dimensions)
        EOF
        """;

    [Fact]
    public void TheBodyIsNotSplitIntoCommands()
    {
        var segments = ShellCommand.Split(PythonScript).Select(s => s.Text).ToArray();
        Assert.Equal(["cd ~/Documents/ignacio", "python - <<'EOF'"], segments);
    }

    [Fact]
    public void AHeredocScriptIsApprovedEachTime_NoAlwaysRule()
    {
        // A rule matches "python - <<'EOF'", never the script: an "always" would approve any future script.
        var check = new PermissionPolicy(Path.GetTempPath(), [], [])
            .Evaluate("bash", new Dictionary<string, object?> { ["command"] = PythonScript });

        Assert.Equal(PermissionVerdict.Ask, check.Verdict);
        Assert.Empty(check.SuggestedRules);
        Assert.True(ShellCommand.Split(PythonScript)[1].ReadsHeredoc);
        Assert.Null(ShellCommand.SuggestPattern(ShellCommand.Split("bash <<EOF\nrm -rf x\nEOF")[0])); // risky or not
    }

    [Fact]
    public void CommandsAfterTheBodyStillCount()
    {
        var segments = ShellCommand.Split("cat > notes.txt <<EOF\nrm -rf /\nEOF\nrm notes.txt");

        Assert.Equal(["cat > notes.txt <<EOF", "rm notes.txt"], segments.Select(s => s.Text));
        Assert.True(segments[0].WritesFile);
    }

    [Theory]
    [InlineData("python3 <<-'END'\n\tprint(1)\n\tEND\necho done")] // <<- strips leading tabs from the delimiter line
    [InlineData("python3 << \"END\"\nprint(1)\nEND\necho done")]
    [InlineData("python3 <<\\END\nprint(1)\nEND\necho done")]
    public void DelimiterForms(string command) =>
        Assert.Equal(["python3", "echo"], ShellCommand.Split(command).Select(s => ShellCommand.Words(s.Text)[0]));

    [Fact]
    public void AnUnquotedDelimiterStillRunsSubstitutionsInTheBody()
    {
        var unquoted = ShellCommand.Split("cat <<EOF\nuser: $(whoami)\ntoday: `rm -rf x`\nEOF").Select(s => s.Text).ToArray();
        Assert.Equal(["cat <<EOF", "whoami", "rm -rf x"], unquoted);

        // Quoted: the body is literal text.
        var quoted = ShellCommand.Split("cat <<'EOF'\nuser: $(whoami)\nEOF").Select(s => s.Text).ToArray();
        Assert.Equal(["cat <<'EOF'"], quoted);
    }

    [Fact]
    public void HereStringsAndUnterminatedBodies()
    {
        Assert.Equal(["grep x <<< \"a b\"", "ls"], ShellCommand.Split("grep x <<< \"a b\"; ls").Select(s => s.Text));
        Assert.Equal(["python - <<EOF"], ShellCommand.Split("python - <<EOF\nprint(1)\nrm -rf /").Select(s => s.Text));
    }

    [Fact]
    public void TwoHeredocsOnOneLine()
    {
        var segments = ShellCommand.Split("diff <(cat) - <<A <<B\none\nA\ntwo\nB\nls").Select(s => s.Text).ToArray();
        Assert.Equal("ls", segments[^1]);
        Assert.DoesNotContain(segments, s => s is "one" or "two" or "A" or "B");
    }
}
