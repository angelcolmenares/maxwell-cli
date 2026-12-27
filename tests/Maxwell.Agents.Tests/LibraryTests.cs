using Maxwell.Agents.Libraries;

namespace Maxwell.Agents.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-libraries-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;
    private readonly string _project;

    public LibraryTests()
    {
        _home = Path.Combine(_root, "home-scripts");
        _project = Path.Combine(_root, "project-scripts");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_project);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private const string DateScript = """
        #!/usr/bin/env bash
        # ---
        # description: Show the current date in one or more time zones.
        # timeout: 30
        # author: angel
        # ---
        # Pass IANA zone names as arguments.
        #
        # With none, prints local time.
        echo "args: $*"
        """;

    // ---- Parsing ------------------------------------------------------------------------------

    [Fact]
    public void Parses_frontmatter_and_instructions_after_a_shebang()
    {
        var (library, problem) = LibraryParser.Parse("/x/show-date.sh", DateScript, LibraryScope.Home);

        Assert.Null(problem);
        Assert.Equal("show-date.sh", library!.Name);
        Assert.Equal("Show the current date in one or more time zones.", library.Description);
        Assert.Equal(30, library.TimeoutSeconds);
        Assert.Equal("angel", library.Metadata["author"]);
        Assert.Equal("Pass IANA zone names as arguments.\n\nWith none, prints local time.", library.Instructions.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Parses_csharp_file_based_apps_with_directives_and_slash_comments()
    {
        const string script = """
            #:package Humanizer@2.14.1
            // ---
            // description: >
            //   Call the billing API and print
            //   the open invoices.
            // interpreter: dotnet run
            // ---
            // Needs BILLING_TOKEN in the environment.
            Console.WriteLine("hi");
            """;

        var (library, problem) = LibraryParser.Parse("/x/call-my-api.cs", script, LibraryScope.Project);

        Assert.Null(problem);
        Assert.Equal("Call the billing API and print the open invoices.", library!.Description);
        Assert.Equal("dotnet run", library.Interpreter);
        Assert.Equal("Needs BILLING_TOKEN in the environment.", library.Instructions);
    }

    [Theory]
    [InlineData("echo hi", "no frontmatter")]
    [InlineData("# ---\n# description: x\necho hi", "not closed")]
    [InlineData("# ---\n# timeout: 5\n# ---\necho hi", "no 'description:'")]
    public void Rejects_scripts_without_usable_frontmatter(string script, string expected)
    {
        var (library, problem) = LibraryParser.Parse("/x/bad.sh", script, LibraryScope.Home);
        Assert.Null(library);
        Assert.Contains(expected, problem);
    }

    // ---- Catalog --------------------------------------------------------------------------------

    [Fact]
    public void Project_libraries_override_home_ones_and_other_files_are_ignored()
    {
        File.WriteAllText(Path.Combine(_home, "show-date.sh"), DateScript);
        File.WriteAllText(Path.Combine(_home, "only-home.py"), "# ---\n# description: home only\n# ---\n");
        File.WriteAllText(Path.Combine(_project, "show-date.sh"), DateScript.Replace("Show the current date", "Project date"));
        File.WriteAllText(Path.Combine(_project, "README.md"), "# not a library");
        File.WriteAllText(Path.Combine(_project, "broken.js"), "console.log('no frontmatter')");

        var catalog = LibraryCatalog.Load(_home, _project);

        Assert.Equal(new[] { "only-home.py", "show-date.sh" }, catalog.Libraries.Select(l => l.Name).ToArray());
        var date = catalog.Libraries.Single(l => l.Name == "show-date.sh");
        Assert.Equal(LibraryScope.Project, date.Scope);
        Assert.StartsWith("Project date", date.Description);
        Assert.Single(catalog.Problems, p => p.FullPath.EndsWith("broken.js") && p.Reason.Contains("no frontmatter"));

        var section = catalog.BuildInstructionsSection()!;
        Assert.Contains("- show-date.sh: Project date", section);
        Assert.Contains("get_library", section);
    }

    [Fact]
    public void Find_accepts_the_name_without_extension_when_unambiguous()
    {
        File.WriteAllText(Path.Combine(_home, "report.py"), "# ---\n# description: py\n# ---\n");
        File.WriteAllText(Path.Combine(_home, "dup.py"), "# ---\n# description: a\n# ---\n");
        File.WriteAllText(Path.Combine(_home, "dup.sh"), "# ---\n# description: b\n# ---\n");
        var catalog = LibraryCatalog.Load(_home, _project);

        Assert.Equal("report.py", catalog.Find("report", out _)!.Name);
        Assert.Equal("report.py", catalog.Find("REPORT.PY", out _)!.Name);
        Assert.Null(catalog.Find("dup", out var ambiguous));
        Assert.Contains("ambiguous", ambiguous);
        Assert.Null(catalog.Find("nope", out var missing));
        Assert.Contains("Available: dup.py, dup.sh, report.py", missing);
    }

    [Fact]
    public void No_libraries_means_no_instructions_section() =>
        Assert.Null(LibraryCatalog.Load(_home, Path.Combine(_root, "missing")).BuildInstructionsSection());

    // ---- Trust --------------------------------------------------------------------------------

    [Fact]
    public void Trust_is_per_version_of_the_script()
    {
        var script = Path.Combine(_project, "deploy.sh");
        File.WriteAllText(script, "v1");
        var store = new LibraryTrustStore(Path.Combine(_root, "trusted.json"));

        Assert.Equal(LibraryTrustStore.Status.Unknown, store.GetStatus(script, LibraryTrustStore.HashFile(script)));
        store.Trust(script, LibraryTrustStore.HashFile(script));
        Assert.Equal(LibraryTrustStore.Status.Trusted, store.GetStatus(script, LibraryTrustStore.HashFile(script)));

        File.WriteAllText(script, "v2");
        Assert.Equal(LibraryTrustStore.Status.Changed, store.GetStatus(script, LibraryTrustStore.HashFile(script)));
    }

    // ---- Commands -------------------------------------------------------------------------------

    [Fact]
    public void Builds_the_command_line_for_each_script_type()
    {
        LibraryDefinition Library(string file, string? interpreter = null) => new()
        {
            Name = file, FullPath = "/s/" + file, Scope = LibraryScope.Home, Description = "d", Interpreter = interpreter,
        };

        Assert.Equal("node /s/a.js x", Command(Library("a.js"), "x"));
        Assert.Equal("dotnet run /s/a.cs -- x", Command(Library("a.cs"), "x"));
        Assert.Equal("pwsh -NoProfile -File /s/a.ps1", Command(Library("a.ps1")));
        Assert.Equal("uv run --with [a b] /s/a.py x", Command(Library("a.py", "uv run --with \"a b\""), "x"));
    }

    // "file arg arg", with arguments that contain spaces in [brackets] so word boundaries show.
    private static string Command(LibraryDefinition library, params string[] args)
    {
        var (file, arguments) = LibraryRunner.BuildCommand(library, args);
        return string.Join(' ', new[] { file }.Concat(arguments).Select(a => a.Contains(' ') ? $"[{a}]" : a));
    }

    // ---- Running (bash; skipped on Windows) ---------------------------------------------------

    [Fact]
    public async Task Runs_a_script_with_arguments_stdin_and_environment()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var library = WriteLibrary(_home, "echo.sh", """
            echo "args: $1 | $2"
            read line; echo "stdin: $line"
            echo "lib: $MAXWELL_LIBRARY_NAME"
            echo "oops" >&2
            exit 3
            """);

        var report = await LibraryRunner.RunAsync(library, ["one", "two words"], _root, "hello", null, CancellationToken.None);

        Assert.Contains("$ echo.sh one \"two words\"", report);
        Assert.Contains("exit code: 3", report);
        Assert.Contains("args: one | two words", report);
        Assert.Contains("stdin: hello", report);
        Assert.Contains("lib: echo.sh", report);
        Assert.Contains("--- stderr ---\noops", report.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Progress_lines_go_to_the_user_live_not_to_the_model()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var library = WriteLibrary(_home, "steps.sh", """
            echo "::progress:: starting ($MAXWELL_PROGRESS)" >&2
            echo "result one"
            echo "::progress-success:: 1/2 done" >&2
            echo "a real warning" >&2
            echo "::progress-failure:: 2/2 broke" >&2
            """);

        var seen = new List<(string, ToolProgressKind)>();
        var report = await LibraryRunner.RunAsync(library, [], _root, null, null, CancellationToken.None, (message, kind) => seen.Add((message, kind)));

        Assert.Equal([("starting (1)", ToolProgressKind.Info), ("1/2 done", ToolProgressKind.Success), ("2/2 broke", ToolProgressKind.Failure)], seen);
        Assert.Contains("--- stderr ---\na real warning", report.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("::progress", report);

        // Nobody to show them to: still left out, and MAXWELL_PROGRESS isn't set.
        var quiet = await LibraryRunner.RunAsync(library, [], _root, null, null, CancellationToken.None);
        Assert.DoesNotContain("::progress", quiet);
        Assert.Contains("result one", quiet);
    }

    [Fact]
    public async Task Kills_a_script_that_runs_past_its_timeout()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var library = WriteLibrary(_home, "slow.sh", "sleep 10");
        var report = await LibraryRunner.RunAsync(library, [], _root, null, timeoutSeconds: 1, CancellationToken.None);
        Assert.Contains("timed out after 1s", report);
    }

    // ---- Tools and trust ----------------------------------------------------------------------

    [Fact]
    public async Task Project_libraries_need_approval_and_home_ones_do_not()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        WriteLibrary(_home, "home.sh", "echo from-home");
        WriteLibrary(_project, "project.sh", "echo from-project");
        var catalog = LibraryCatalog.Load(_home, _project);
        var trust = new LibraryTrustStore(Path.Combine(_root, "trusted.json"));
        var approver = new FakeApprover(answer: false);

        // No one to ask: refused with a way out.
        var unattended = new LibraryTools(catalog, _root, trust, () => null);
        Assert.Contains("maxwell-cli libraries trust project.sh", await unattended.RunLibrary("project.sh"));
        Assert.Contains("from-home", await unattended.RunLibrary("home"));

        // The user says no, then yes; after yes it isn't asked again.
        var tools = new LibraryTools(catalog, _root, trust, () => approver);
        Assert.Contains("declined", await tools.RunLibrary("project.sh"));
        approver.Answer = true;
        Assert.Contains("from-project", await tools.RunLibrary("project.sh", ["a"]));
        Assert.Contains("from-project", await tools.RunLibrary("project.sh"));
        Assert.Equal(2, approver.Requests.Count);
        Assert.Equal(new[] { "a" }, approver.Requests[1].Arguments.ToArray());

        // Changing the script asks again.
        File.AppendAllText(catalog.Find("project.sh", out _)!.FullPath, "\necho changed\n");
        await tools.RunLibrary("project.sh");
        Assert.True(approver.Requests[^1].Changed);
    }

    [Fact]
    public void Get_library_returns_its_instructions()
    {
        File.WriteAllText(Path.Combine(_home, "show-date.sh"), DateScript);
        var tools = new LibraryTools(LibraryCatalog.Load(_home, _project), _root, new LibraryTrustStore(Path.Combine(_root, "t.json")), () => null);

        var text = tools.GetLibrary("show-date");
        Assert.Contains("# show-date.sh", text);
        Assert.Contains("Pass IANA zone names as arguments.", text);
        Assert.Contains("run_library(\"show-date.sh\"", text);
        Assert.Contains("No library named 'x'", tools.GetLibrary("x"));
    }

    private static LibraryDefinition WriteLibrary(string dir, string name, string body)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, $"# ---\n# description: test library {name}\n# ---\n{body}\n");
        return LibraryParser.Parse(path, File.ReadAllText(path), dir.EndsWith("home-scripts") ? LibraryScope.Home : LibraryScope.Project).Library!;
    }

    private sealed class FakeApprover(bool answer) : ILibraryApprover
    {
        public bool Answer { get; set; } = answer;
        public List<LibraryApprovalRequest> Requests { get; } = [];

        public Task<bool> ApproveAsync(LibraryApprovalRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Answer);
        }
    }
}
