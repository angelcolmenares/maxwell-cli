using Maxwell.Agents.Permissions;

namespace Maxwell.Agents.Tests;

public sealed class PermissionPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-permissions-" + Guid.NewGuid().ToString("N"));

    public PermissionPolicyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- Shell parsing ----------------------------------------------------------------------------

    [Fact]
    public void Splits_command_lines_into_simple_commands()
    {
        var segments = ShellCommand.Split("git status && rm -rf build; echo 'a|b' | grep a || echo \"x; y\" & ls\nnpm test");
        Assert.Equal(
            new[] { "git status", "rm -rf build", "echo 'a|b'", "grep a", "echo \"x; y\"", "ls", "npm test" },
            segments.Select(s => s.Text).ToArray());
    }

    [Fact]
    public void Command_substitutions_are_commands_too()
    {
        var segments = ShellCommand.Split("echo \"today: $(date)\" `rm -rf x`");
        Assert.Contains(segments, s => s.Text == "date");
        Assert.Contains(segments, s => s.Text == "rm -rf x");
    }

    [Theory]
    [InlineData("echo hi > out.txt", true)]
    [InlineData("cat a >> log", true)]
    [InlineData("dotnet build 2>&1", false)]
    [InlineData("grep x file > /dev/null", false)]
    [InlineData("echo '>' not a redirect", false)]
    public void Detects_redirections_that_write_files(string command, bool writes) =>
        Assert.Equal(writes, ShellCommand.Split(command).Single().WritesFile);

    [Theory]
    [InlineData("ls -la", true)]
    [InlineData("git status --short", true)]
    [InlineData("git log --oneline -n 5", true)]
    [InlineData("git branch", true)]
    [InlineData("git branch --show-current", true)]
    [InlineData("git branch -D old", false)]
    [InlineData("git push", false)]
    [InlineData("find . -name '*.cs'", true)]
    [InlineData("find . -name '*.tmp' -delete", false)]
    [InlineData("grep -rn TODO src", true)]
    [InlineData("echo hi > notes.txt", false)]
    [InlineData("sort -o sorted.txt in.txt", false)]
    [InlineData("dotnet --version", true)]
    [InlineData("dotnet build", false)]
    [InlineData("rm file", false)]
    [InlineData("FOO=1 ls", true)]
    public void Recognizes_read_only_commands(string command, bool readOnly) =>
        Assert.Equal(readOnly, ShellCommand.IsReadOnly(ShellCommand.Split(command).Single()));

    [Theory]
    [InlineData("dotnet publish -c Release", "dotnet publish*")]
    [InlineData("npm run build --prod", "npm run build*")]
    [InlineData("git push origin main", "git push*")]
    [InlineData("python3 script.py", "python3 script.py*")]               // interpreters: the script, not any code
    [InlineData("python3 -u tools/report.py --month 11", "python3 -u tools/report.py*")]
    [InlineData("python3 -m pytest -q", "python3 -m pytest*")]
    [InlineData("node scripts/build.js", "node scripts/build.js*")]
    [InlineData("/usr/bin/python3 x.py", "/usr/bin/python3 x.py*")]
    [InlineData("python3 -c \"import os; os.remove('x')\"", null)]      // inline code: no rule can be safe
    [InlineData("node -e \"require('fs').rmSync('x')\"", null)]
    [InlineData("python3", null)]
    [InlineData("rm -rf build/", "rm -rf build/")]
    [InlineData("curl https://x.dev", "curl https://x.dev")]
    public void Suggests_reasonable_always_rules(string command, string? pattern) =>
        Assert.Equal(pattern, ShellCommand.SuggestPattern(ShellCommand.Split(command).Single()));

    // ---- Rules ------------------------------------------------------------------------------

    [Theory]
    [InlineData("bash(git status*)", "bash", "git status --short", true)]
    [InlineData("bash(git status*)", "bash", "git stash", false)]
    [InlineData("bash", "bash", "anything at all", true)]
    [InlineData("edit(src/**)", "edit", "src/a/b/c.cs", true)]
    [InlineData("edit(src/*)", "edit", "src/a/b.cs", false)]
    [InlineData("edit(src/*)", "edit", "src/b.cs", true)]
    [InlineData("edit(**/*.md)", "edit", "README.md", true)]
    [InlineData("edit(**/*.md)", "edit", "docs/x/guide.md", true)]
    [InlineData("edit(src/**)", "write", "src/a.cs", false)]
    public void Rules_match_tools_and_globs(string rule, string tool, string subject, bool matches) =>
        Assert.Equal(matches, PermissionRule.TryParse(rule)!.Matches(tool, subject));

    [Theory]
    [InlineData("")]
    [InlineData("bash(unclosed")]
    [InlineData("(no tool)")]
    public void Rejects_malformed_rules(string rule) => Assert.Null(PermissionRule.TryParse(rule));

    // ---- Policy -----------------------------------------------------------------------------

    [Fact]
    public void Bash_read_only_runs_allowed_runs_the_rest_asks_and_deny_wins()
    {
        var policy = Policy(allow: ["bash(dotnet test*)"], deny: ["bash(git push*)"]);

        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "git status && ls -la").Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "dotnet test --filter X | tail -n 20").Verdict);

        var ask = Bash(policy, "dotnet test && dotnet publish -c Release");
        Assert.Equal(PermissionVerdict.Ask, ask.Verdict);
        Assert.Equal(new[] { "bash(dotnet publish*)" }, ask.SuggestedRules.ToArray());

        var deny = Bash(policy, "git status && git push --force");
        Assert.Equal(PermissionVerdict.Deny, deny.Verdict);
        Assert.Contains("bash(git push*)", deny.Reason);

        policy.AllowAll = true;
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "rm -rf build").Verdict);
        Assert.Equal(PermissionVerdict.Deny, Bash(policy, "git push").Verdict); // deny still wins
    }

    [Fact]
    public void Always_is_offered_only_when_every_command_has_a_safe_rule()
    {
        var policy = Policy();

        Assert.Equal(["bash(npm test*)", "bash(python3 tools/a.py*)"], Bash(policy, "npm test && python3 tools/a.py").SuggestedRules);

        var inline = Bash(policy, "npm test && python3 -c 'print(1)'");
        Assert.Equal(PermissionVerdict.Ask, inline.Verdict);
        Assert.Empty(inline.SuggestedRules); // only yes/no: a rule for the npm part would still leave this asking
    }

    [Fact]
    public void Edits_ask_until_accepted_but_only_inside_the_project()
    {
        var policy = Policy(allow: ["write(docs/**)"], deny: ["edit(**/*.lock)"]);
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere.txt");

        Assert.Equal(PermissionVerdict.Allow, File(policy, "write", "docs/guide/intro.md").Verdict);
        Assert.Equal(PermissionVerdict.Ask, File(policy, "edit", "src/Program.cs").Verdict);
        Assert.Equal("src/Program.cs", File(policy, "edit", "src/Program.cs").Subject);

        policy.AcceptEdits = true;
        Assert.Equal(PermissionVerdict.Allow, File(policy, "edit", "src/Program.cs").Verdict);
        Assert.Equal(PermissionVerdict.Ask, File(policy, "write", outside).Verdict);
        Assert.Equal(PermissionVerdict.Deny, File(policy, "edit", "packages.lock").Verdict);
    }

    [Fact]
    public void Other_tools_are_not_governed() =>
        Assert.Equal(PermissionVerdict.Allow, Policy().Evaluate("read", new Dictionary<string, object?> { ["path"] = "/etc/passwd" }).Verdict);

    [Fact]
    public void Always_rules_are_saved_and_used()
    {
        var file = Path.Combine(_root, "user", "permissions.json");
        var policy = new PermissionPolicy(_root, userProjectFile: file);

        policy.AddAllowRules(["bash(dotnet publish*)"]);
        policy.AddAllowRules(["bash(dotnet publish*)"]); // no duplicates

        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "dotnet publish -c Release").Verdict);
        var saved = System.IO.File.ReadAllText(file);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(saved, "dotnet publish"));
    }

    [Fact]
    public void Project_files_can_deny_but_not_allow()
    {
        var home = Path.Combine(_root, "home");
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.Combine(home, ".maxwell"));
        Directory.CreateDirectory(Path.Combine(work, ".maxwell"));
        System.IO.File.WriteAllText(Path.Combine(home, ".maxwell", "permissions.json"), """{ "allow": ["bash(make*)"] }""");
        System.IO.File.WriteAllText(Path.Combine(work, ".maxwell", "permissions.json"), """
            // comments are fine
            { "allow": ["bash"], "deny": ["bash(make deploy*)", "edit(secrets/**)", 42], }
            """);

        var policy = PermissionPolicy.Load(new MaxwellPaths(homeRoot: home, workingRoot: work), "project-1");

        Assert.Equal(new[] { "bash" }, policy.IgnoredProjectAllowRules.ToArray());
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "make build").Verdict);
        Assert.Equal(PermissionVerdict.Deny, Bash(policy, "make deploy").Verdict);
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "rm x").Verdict); // the repo's "bash" allow was ignored
        Assert.Equal(PermissionVerdict.Deny, File(policy, "edit", "secrets/key.txt").Verdict);
        Assert.Single(policy.Problems);
    }

    private PermissionPolicy Policy(string[]? allow = null, string[]? deny = null) =>
        new(_root, (allow ?? []).Select(r => PermissionRule.TryParse(r)!), (deny ?? []).Select(r => PermissionRule.TryParse(r)!));

    private static PermissionCheck Bash(PermissionPolicy policy, string command) =>
        policy.Evaluate("bash", new Dictionary<string, object?> { ["command"] = command });

    private static PermissionCheck File(PermissionPolicy policy, string tool, string path) =>
        policy.Evaluate(tool, new Dictionary<string, object?> { ["path"] = path });
}
