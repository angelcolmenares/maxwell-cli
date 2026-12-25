using System.Text.Json;
using Maxwell.Agents.Permissions;
using Microsoft.Extensions.AI;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>bash rules scoped to a folder ("bash(npm test*) in /x/**") and extra folders to work in.</summary>
public sealed class PermissionDirectoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-permdirs-").FullName.Replace('\\', '/');
    private string Project => $"{_root}/project";
    private string Other => $"{_root}/other";
    private string Data => $"{_root}/data";

    public PermissionDirectoryTests()
    {
        foreach (var dir in new[] { Project, $"{Project}/tools", Other, $"{Other}/sub", Data })
        {
            Directory.CreateDirectory(dir);
        }
    }

    private PermissionPolicy Policy(string[]? allow = null, string[]? deny = null, string[]? directories = null) => new(
        Project,
        (allow ?? []).Select(r => PermissionRule.TryParse(r) ?? throw new ArgumentException(r)),
        (deny ?? []).Select(r => PermissionRule.TryParse(r) ?? throw new ArgumentException(r)),
        directories: directories);

    private static PermissionCheck Bash(PermissionPolicy policy, string command, string? workingDirectory = null) =>
        policy.Evaluate("bash", new Dictionary<string, object?> { ["command"] = command, ["workingDirectory"] = workingDirectory });

    [Theory]
    [InlineData("bash(npm test*) in /x/other/**", "bash", "/x/other/**")]
    [InlineData("bash in tools/**", "bash", "tools/**")]
    [InlineData("bash(make) in C:/Program Files (x86)/app/**", "bash", "C:/Program Files (x86)/app/**")]
    [InlineData("bash(for f in *; do echo $f; done)", "bash", null)] // " in " inside the pattern isn't a folder
    public void ScopedRules_Parse(string text, string tool, string? folder)
    {
        var rule = PermissionRule.TryParse(text)!;
        Assert.Equal((tool, folder, text), (rule.Tool, rule.Folder, rule.Text));
    }

    [Theory]
    [InlineData("edit(src/**) in /x/**")]  // write/edit rules are paths already
    [InlineData("bash(npm test*) in ")]
    [InlineData("bash(npm test*) in /a/** in /b/**")]
    public void BadScopedRules_AreRejected(string text) => Assert.Null(PermissionRule.TryParse(text));

    [Theory]
    [InlineData("/c/code/app", null, true, "C:/code/app")]
    [InlineData("C:\\code\\app\\", null, true, "C:/code/app")]
    [InlineData("../other", "C:/code/app", true, "C:/code/other")]
    [InlineData("/c", null, true, "C:/")]
    [InlineData("/c/code/./app/../lib", null, false, "/c/code/lib")]  // on Linux /c is just a folder
    [InlineData("sub", "/home/me", false, "/home/me/sub")]
    [InlineData("sub", null, false, null)]                             // relative, nowhere to start from
    public void Paths_AreNormalized(string path, string? baseDirectory, bool windows, string? expected) =>
        Assert.Equal(expected, PermissionPaths.Normalize(path, baseDirectory, windows));

    [Fact]
    public void Cd_IsFollowed_ButOnlyOnTheLineItself()
    {
        var segments = ShellCommand.Split("cd /x/other && npm test; cd sub && make; cd \"$DIR\" && ls; cd /y; echo $(cd /z && pwd); pwd; pushd /w; popd; ls");
        var directories = ShellCommand.Directories(segments, "/start", windows: false);

        Assert.Equal(
            [
                ("cd /x/other", "/start"), ("npm test", "/x/other"), ("cd sub", "/x/other"), ("make", "/x/other/sub"),
                ("cd \"$DIR\"", "/x/other/sub"), ("ls", null), ("cd /y", null),
                ("cd /z", "/y"), ("pwd", "/y"),             // inside $(...): a subshell
                ("echo $()", "/y"), ("pwd", "/y"),          // so the line is still in /y
                ("pushd /w", "/y"), ("popd", "/w"), ("ls", null),
            ],
            segments.Select((s, i) => (s.Text, directories[i])));
    }

    [Fact]
    public void AScopedRule_AllowsTheCommandOnlyInItsFolder()
    {
        var policy = Policy(allow: [$"bash(npm test*) in {Other}/**"]);

        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "npm test", Other).Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "npm test --watch", $"{Other}/sub").Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, $"cd {Other} && npm test").Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "cd ../other && npm test").Verdict);   // relative to the project
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "npm test").Verdict);                    // in the project
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "cd .. && npm test", Other).Verdict);     // moved out
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "cd \"$X\" && npm test", Other).Verdict); // can't tell where
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, $"echo $(cd {Other}) && npm test").Verdict);
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "npm install", Other).Verdict);
    }

    [Fact]
    public void RulesWithoutAFolder_StillApplyEverywhere_AndRelativeFoldersAreTheProjects()
    {
        var policy = Policy(allow: ["bash(dotnet build*)", "bash(python *) in tools/**"]);

        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "dotnet build", Other).Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "python run.py", "tools").Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "cd tools && python run.py").Verdict);
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "python run.py").Verdict);
    }

    [Fact]
    public void AScopedDeny_RefusesThere_AndWins()
    {
        var policy = Policy(allow: ["bash(rm *)"], deny: [$"bash(rm *) in {Other}/**"]);

        Assert.Equal(PermissionVerdict.Deny, Bash(policy, "rm x.txt", Other).Verdict);
        Assert.Equal(PermissionVerdict.Deny, Bash(policy, $"cd {Other}/sub && rm x.txt").Verdict);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "rm x.txt").Verdict);

        policy.AllowAll = true;
        Assert.Equal(PermissionVerdict.Deny, Bash(policy, "rm x.txt", Other).Verdict);
    }

    [Fact]
    public void Always_IsScopedToTheFolder_WhenTheCommandRunsOutsideTheProject()
    {
        var policy = Policy(directories: [Data]);

        var inside = Bash(policy, "npm test");
        Assert.Equal(["bash(npm test*)"], inside.SuggestedRules);
        Assert.Null(inside.Directory);

        var outside = Bash(policy, "npm test", $"{Other}/sub");
        Assert.Equal([$"bash(npm test*) in {Other}/sub/**"], outside.SuggestedRules);
        Assert.Equal($"{Other}/sub", outside.Directory);

        // In an extra folder: scoped to that folder, wherever inside it the command runs. (mkdir runs
        // before the cd, in the project: its rule needs no folder.)
        var extra = Bash(policy, $"mkdir -p {Data}/x && cd {Data}/x && python3 run.py");
        Assert.Equal(["bash(mkdir*)", $"bash(python3 run.py*) in {Data}/**"], extra.SuggestedRules);

        // Saving it allows exactly that.
        policy.AddAllowRules(outside.SuggestedRules);
        Assert.Equal(PermissionVerdict.Allow, Bash(policy, "npm test", $"{Other}/sub").Verdict);
        Assert.Equal(PermissionVerdict.Ask, Bash(policy, "npm test", Other).Verdict);
    }

    [Fact]
    public async Task ExtraFolders_AreAPlaceToWork()
    {
        var policy = Policy(directories: [Data, $"{Data}/"]);
        Assert.Equal([Data], policy.Directories); // normalized, once
        Assert.True(policy.IsInWorkArea($"{Data}/out/report.md"));
        Assert.True(policy.IsInWorkArea("src/a.cs"));
        Assert.False(policy.IsInWorkArea($"{Other}/a.txt"));

        // "[a] all edits this session" is offered there, and then covers it - not other folders.
        var prompt = new AnswerPrompt(PermissionAnswer.Always);
        var write = new PermissionedAIFunction(AIFunctionFactory.Create((string path, string content) => "ok", name: "write"), policy, () => prompt);
        await write.InvokeAsync(new AIFunctionArguments { ["path"] = $"{Data}/a.md", ["content"] = "x" });
        Assert.False(Assert.Single(prompt.Requests).OutsideProject);
        Assert.Equal(PermissionVerdict.Allow, policy.Evaluate("write", new Dictionary<string, object?> { ["path"] = $"{Data}/b.md" }).Verdict);
        Assert.Equal(PermissionVerdict.Ask, policy.Evaluate("write", new Dictionary<string, object?> { ["path"] = $"{Other}/b.md" }).Verdict);

        await write.InvokeAsync(new AIFunctionArguments { ["path"] = $"{Other}/c.md", ["content"] = "x" });
        Assert.True(prompt.Requests[^1].OutsideProject);
    }

    [Fact]
    public void Folders_ComeFromYourFiles_NotTheRepository_AndAddDirSavesThem()
    {
        var paths = new MaxwellPaths(homeRoot: $"{_root}/home", workingRoot: Project);
        Directory.CreateDirectory(paths.HomeMaxwellDir);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.WorkingPermissionsFile)!);
        File.WriteAllText(paths.HomePermissionsFile, JsonSerializer.Serialize(new { directories = new[] { Data, "relative/x" } }));
        File.WriteAllText(paths.WorkingPermissionsFile, JsonSerializer.Serialize(new { directories = new[] { "/etc" } }));

        var policy = PermissionPolicy.Load(paths, "p");
        Assert.Equal([Data], policy.Directories);
        Assert.Equal(["/etc"], policy.IgnoredProjectDirectories);
        Assert.Contains(policy.Problems, p => p.Contains("'\"relative/x\"' in \"directories\" isn't an absolute folder path"));

        Assert.Null(policy.AddDirectory($"{_root}/missing"));
        Assert.Equal(Other, policy.AddDirectory("../other"));
        Assert.Equal([Data, Other], PermissionPolicy.Load(paths, "p").Directories); // saved for the project

        Assert.True(policy.RemoveDirectory(Other));
        Assert.False(policy.RemoveDirectory(Other));
        Assert.Equal([Data], PermissionPolicy.Load(paths, "p").Directories);
    }

    [Fact]
    public void TheEnvironment_NamesTheExtraFolders()
    {
        var text = EnvironmentSection.Build(isWindows: false, "Linux", "/bin/bash", "/w", new DateTime(2026, 12, 25), [Data]);
        Assert.Contains($"- Also yours to work in (the user added them): {Data}", text);
        Assert.DoesNotContain("Also yours", EnvironmentSection.Build(isWindows: false, "Linux", "/bin/bash", "/w", new DateTime(2026, 12, 25)));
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

    private sealed class AnswerPrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Requests { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer);
        }
    }
}
