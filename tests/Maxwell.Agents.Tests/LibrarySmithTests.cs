using System.Text.Json;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Models;
using Maxwell.Agents.Permissions;
using Maxwell.Agents.Storage;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>list_libraries, the library validator, LibrarySmith's authoring tools, and seeding LibrarySmith.</summary>
public sealed class LibrarySmithTests : IDisposable
{
    private const string DateScript = """
        #!/usr/bin/env bash
        # ---
        # description: Show the current date and time in one or more time zones.
        # timeout: 30
        # ---
        # Usage: show-date.sh [ZONE...]   e.g. America/Bogota Europe/Madrid
        # Prints one line per zone; the local time when no zone is given.
        echo "date for ${1:-local}"
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-librarysmith-").FullName;
    private readonly MaxwellPaths _paths;

    public LibrarySmithTests()
    {
        _paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));
        Directory.CreateDirectory(_paths.WorkingRoot);
    }

    /// <summary>Answers every request with <see cref="Answer"/> and records what it was asked.</summary>
    private sealed class FakePrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Requests { get; } = [];
        public PermissionAnswer Answer { get; set; } = answer;

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Answer);
        }
    }

    private LibraryAuthoringTools Authoring(IPermissionPrompt? prompt, bool allowAll = false) =>
        new(_paths, new LibraryTrustStore(_paths.TrustedLibrariesFile), () => prompt, () => allowAll, commandExists: _ => true);

    private LibraryTools Catalog() =>
        new(LibraryCatalog.Load(_paths), _paths.WorkingRoot, new LibraryTrustStore(_paths.TrustedLibrariesFile), () => null, () => LibraryCatalog.Load(_paths));

    private void Script(string folder, string name, string content)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), content);
    }

    // ---- list_libraries ----------------------------------------------------------------------

    [Fact]
    public void ListLibraries_ShowsAllWithScope_FiltersByWords_AndExplainsWhatDidNotLoad()
    {
        Script(_paths.HomeScriptsDir, "show-date.sh", DateScript);
        Script(_paths.WorkingScriptsDir, "deploy.sh", "#!/bin/bash\n# ---\n# description: Deploy the site to staging.\n# ---\necho ok\n");
        Script(_paths.WorkingScriptsDir, "broken.py", "print('no frontmatter')\n");
        var tools = Catalog();

        var all = tools.ListLibraries();
        Assert.Contains("2 libraries:", all, StringComparison.Ordinal);
        Assert.Contains("- show-date.sh (home): Show the current date", all, StringComparison.Ordinal);
        Assert.Contains("- deploy.sh (project): Deploy the site to staging.", all, StringComparison.Ordinal);
        Assert.Contains("Not loaded:\n- broken.py: no frontmatter", all.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        var filtered = tools.ListLibraries("time zones");
        Assert.Contains("1 of 2 libraries match:", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("deploy", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("Not loaded", filtered, StringComparison.Ordinal);

        Assert.Contains("No library matches \"kubernetes\"", tools.ListLibraries("kubernetes"), StringComparison.Ordinal);
    }

    [Fact]
    public void LibrariesAddedDuringASession_AreFound()
    {
        var tools = Catalog(); // the session starts with no libraries
        Assert.Contains("There are no libraries yet.", tools.ListLibraries(), StringComparison.Ordinal);

        Script(_paths.HomeScriptsDir, "show-date.sh", DateScript);

        Assert.Contains("show-date.sh", tools.ListLibraries(), StringComparison.Ordinal);
        Assert.StartsWith("# show-date.sh", Catalog().GetLibrary("show-date"), StringComparison.Ordinal);

        Script(_paths.HomeScriptsDir, "later.sh", DateScript);
        Assert.StartsWith("# later.sh", tools.GetLibrary("later.sh"), StringComparison.Ordinal); // a miss reloads
    }

    // ---- The validator ---------------------------------------------------------------------------

    [Fact]
    public void Validator_ReportsWhatWillRunAndWhatToImprove()
    {
        var ok = LibraryValidator.Validate("/s/show-date.sh", DateScript, LibraryScope.Home, _ => true);
        Assert.True(ok.Ok);
        Assert.Empty(ok.Warnings);
        Assert.EndsWith("/s/show-date.sh <arguments>", ok.CommandLine, StringComparison.Ordinal);

        var weak = LibraryValidator.Validate("/s/My Script.py", "# ---\n# description: Does it.\n# ---\nprint(1)\n", LibraryScope.Home, _ => false);
        Assert.True(weak.Ok); // it loads...
        Assert.Contains(weak.Warnings, w => w.Contains("very short", StringComparison.Ordinal));
        Assert.Contains(weak.Warnings, w => w.Contains("no instructions", StringComparison.Ordinal));
        Assert.Contains(weak.Warnings, w => w.Contains("lowercase words joined by hyphens", StringComparison.Ordinal));
        Assert.Contains(weak.Warnings, w => w.Contains("wasn't found on this machine", StringComparison.Ordinal));

        var broken = LibraryValidator.Validate("/s/x.sh", "#!/bin/bash\necho hi\n", LibraryScope.Home, _ => true);
        Assert.False(broken.Ok);
        Assert.StartsWith("FAILED", broken.ToString(), StringComparison.Ordinal);

        Assert.False(LibraryValidator.Validate("/s/x.rb", DateScript, LibraryScope.Home, _ => true).Ok);
    }

    // ---- LibrarySmith's tools ------------------------------------------------------------------

    [Fact]
    public async Task WriteLibrary_ShowsTheScript_AndWritesOnlyWhenApproved()
    {
        var prompt = new FakePrompt(PermissionAnswer.No);
        var tools = Authoring(prompt);
        var path = Path.Combine(_paths.HomeScriptsDir, "show-date.sh");

        var declined = await tools.WriteLibrary("show-date.sh", DateScript);
        Assert.StartsWith("Not done: the user said no", declined, StringComparison.Ordinal);
        Assert.False(File.Exists(path));

        var request = Assert.Single(prompt.Requests);
        Assert.Equal("write", request.Tool);
        Assert.Equal(path, request.Subject);
        Assert.Equal(DateScript, request.Arguments["content"]);
        Assert.False(request.OfferAlways); // yes or no, every time

        prompt.Answer = PermissionAnswer.Yes;
        var written = await tools.WriteLibrary("show-date.sh", DateScript);
        Assert.StartsWith($"Wrote {path}.\nOK - show-date.sh loads as a library.", written.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Equal(DateScript, File.ReadAllText(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public async Task WriteLibrary_RejectsBrokenScriptsAndBadNames_WithoutBotheringTheUser()
    {
        var prompt = new FakePrompt(PermissionAnswer.Yes);
        var tools = Authoring(prompt);

        Assert.StartsWith("Not written: FAILED", await tools.WriteLibrary("x.sh", "#!/bin/bash\necho no frontmatter\n"), StringComparison.Ordinal);
        Assert.StartsWith("Error: '../x.sh' must be a plain file name", await tools.WriteLibrary("../x.sh", DateScript), StringComparison.Ordinal);
        Assert.StartsWith("Error: 'a/x.sh' must be a plain file name", await tools.WriteLibrary("a/x.sh", DateScript), StringComparison.Ordinal);
        Assert.StartsWith("Error: '.txt' isn't a library type", await tools.WriteLibrary("x.txt", DateScript), StringComparison.Ordinal);
        Assert.StartsWith("Error: scope must be", await tools.WriteLibrary("x.sh", DateScript, scope: "global"), StringComparison.Ordinal);
        Assert.Empty(prompt.Requests);
    }

    [Fact]
    public async Task WithNobodyToAsk_ItRefuses_UnlessAllowAll()
    {
        Assert.StartsWith("Not done: there's no user here", await Authoring(prompt: null).WriteLibrary("show-date.sh", DateScript), StringComparison.Ordinal);
        Assert.StartsWith("Wrote", await Authoring(prompt: null, allowAll: true).WriteLibrary("show-date.sh", DateScript), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProjectLibraryApprovedOnWrite_IsTrustedForItsFirstRun()
    {
        await Authoring(new FakePrompt(PermissionAnswer.Yes)).WriteLibrary("show-date.sh", DateScript, scope: "project");

        var path = Path.Combine(_paths.WorkingScriptsDir, "show-date.sh");
        var trust = new LibraryTrustStore(_paths.TrustedLibrariesFile);
        Assert.Equal(LibraryTrustStore.Status.Trusted, trust.GetStatus(path, LibraryTrustStore.HashFile(path)));
    }

    [Fact]
    public async Task EditLibrary_ChangesOneExactPassage_AndKeepsTheLibraryLoadable()
    {
        Script(_paths.HomeScriptsDir, "show-date.sh", DateScript);
        var prompt = new FakePrompt(PermissionAnswer.Yes);
        var tools = Authoring(prompt);

        Assert.StartsWith("Error: oldText wasn't found", await tools.EditLibrary("show-date.sh", "nope", "x"), StringComparison.Ordinal);
        Assert.StartsWith("Error: oldText appears more than once", await tools.EditLibrary("show-date.sh", "# ---", "#"), StringComparison.Ordinal);
        Assert.StartsWith("Not changed - the result wouldn't load", await tools.EditLibrary("show-date.sh", "# description: Show", "# Show"), StringComparison.Ordinal);
        Assert.Empty(prompt.Requests);

        var changed = await tools.EditLibrary("show-date.sh", "echo \"date for", "echo \"time for");
        Assert.StartsWith("Changed", changed, StringComparison.Ordinal);
        Assert.Contains("echo \"time for ${1:-local}\"", File.ReadAllText(Path.Combine(_paths.HomeScriptsDir, "show-date.sh")), StringComparison.Ordinal);

        var request = Assert.Single(prompt.Requests);
        Assert.Equal("edit", request.Tool);
        Assert.Equal("echo \"date for", request.Arguments["oldText"]);
    }

    [Fact]
    public async Task TestLibrary_AsksWithTheExactCommand_ThenRunsIt()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // runs a bash script
        }

        Script(_paths.HomeScriptsDir, "show-date.sh", DateScript);
        var prompt = new FakePrompt(PermissionAnswer.Yes);

        var output = await Authoring(prompt).TestLibrary("show-date.sh", ["America/Bogota"]);

        Assert.Contains("date for America/Bogota", output, StringComparison.Ordinal);
        var request = Assert.Single(prompt.Requests);
        Assert.Equal("bash", request.Tool);
        Assert.EndsWith("show-date.sh America/Bogota", request.Subject, StringComparison.Ordinal);
        Assert.Empty(request.SuggestedRules); // no "always" for running freshly written code

        prompt.Answer = PermissionAnswer.No;
        Assert.StartsWith("Not done: the user said no to this run", await Authoring(prompt).TestLibrary("show-date.sh"), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadLibrary_ReturnsTheSource()
    {
        Script(_paths.HomeScriptsDir, "show-date.sh", DateScript);
        Assert.EndsWith(DateScript, Authoring(null).ReadLibrary("show-date.sh"), StringComparison.Ordinal);
        Assert.StartsWith("Error:", Authoring(null).ReadLibrary("missing.sh"), StringComparison.Ordinal);
    }

    // ---- Seeding LibrarySmith -------------------------------------------------------------------

    private List<AgentConfig> Agents() =>
        JsonSerializer.Deserialize<List<AgentConfig>>(File.ReadAllText(_paths.AgentsFile), MaxwellJson.Options)!;

    [Fact]
    public void ANewInstall_HasLibrarySmith()
    {
        new MaxwellBootstrapper(_paths).EnsureHomeStructure();

        var smith = Assert.Single(Agents(), a => a.Name == MaxwellBootstrapper.LibrarySmithAgentName);
        Assert.Equal("LibraryAuthoring", smith.ToolProfile);
        Assert.True(File.Exists(_paths.GetHomeAgentInstructionsFile(MaxwellBootstrapper.LibrarySmithAgentName)));
    }

    [Fact]
    public void AnExistingInstall_GetsLibrarySmithOnce_WithTheDefaultAgentsModel()
    {
        Directory.CreateDirectory(_paths.HomeMaxwellDir);
        File.WriteAllText(_paths.AgentsFile, JsonSerializer.Serialize(new List<AgentConfig>
        {
            new() { Name = "Maxwell", Connection = "bosgame", Model = "qwen3-coder", ClientType = "ChatCompletion" },
            new() { Name = "Excel", Connection = "other", Model = "x" },
        }, MaxwellJson.Options));

        new MaxwellBootstrapper(_paths).EnsureHomeStructure();

        var smith = Assert.Single(Agents(), a => a.Name == MaxwellBootstrapper.LibrarySmithAgentName);
        Assert.Equal(("bosgame", "qwen3-coder", "LibraryAuthoring"), (smith.Connection, smith.Model, smith.ToolProfile));
        Assert.Equal(4, Agents().Count); // + WorkflowSmith, added the same way

        // The user removes it: it stays removed.
        File.WriteAllText(_paths.AgentsFile, JsonSerializer.Serialize(Agents().Where(a => a.Name != "LibrarySmith").ToList(), MaxwellJson.Options));
        new MaxwellBootstrapper(_paths).EnsureHomeStructure();
        Assert.DoesNotContain(Agents(), a => a.Name == MaxwellBootstrapper.LibrarySmithAgentName);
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
