using System.Diagnostics;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Storage;

namespace Maxwell.Agents.Tests;

/// <summary>vision.sh, the library that ships with Maxwell, and MAXWELL_CLI, which lets it start the same Maxwell.</summary>
public sealed class VisionLibraryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-vision-").FullName;
    private readonly MaxwellPaths _paths;

    public VisionLibraryTests() => _paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));

    private string Vision => Path.Combine(_paths.HomeScriptsDir, "vision.sh");

    [Fact]
    public void Ships_as_a_home_library_every_agent_can_find()
    {
        Assert.Contains("vision.sh", new BuiltInLibrarySeeder(_paths).Seed());

        var content = File.ReadAllText(Vision);
        Assert.DoesNotContain("\r", content);
        var library = LibraryCatalog.Load(_paths).Find("vision.sh", out var problem);
        Assert.Null(problem);
        Assert.Equal(LibraryScope.Home, library!.Scope); // trusted: no approval prompt
        Assert.Equal(600, library.TimeoutSeconds);
        Assert.Contains("--together", library.Instructions);
    }

    [Fact]
    public void Inside_Maxwell_it_reports_each_image_as_its_answer_comes()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Images("a.png", "b.png");
        var (_, output) = RunVision(progress: true, "--agent", "Nobody", "q", "a.png", "b.png");
        Assert.Contains("::progress:: asking Nobody about 2 images, one at a time", output);
        Assert.Contains("::progress-failure:: 1/2 a.png: No agent named 'Nobody'", output);

        var (_, fine) = RunVision(progress: true, "How many cats?", "a.png");
        Assert.Contains("::progress-success:: 1/1 a.png (", fine);
        Assert.Contains("s): agent=ImageAssistant -t prompt:", fine); // the answer's start

        Assert.DoesNotContain("::progress", RunVision("How many cats?", "a.png").Output); // not outside Maxwell
    }

    [Fact]
    public void An_untouched_library_is_updated_an_edited_one_is_not()
    {
        var seeded = Path.Combine(_paths.HomeMaxwellDir, "seeded-libraries.txt");
        var seeder = new BuiltInLibrarySeeder(_paths);
        seeder.Seed();
        var current = File.ReadAllText(Vision);

        // As if an older Maxwell had written "old version" and recorded its hash.
        File.WriteAllText(Vision, "old version\n");
        File.WriteAllLines(seeded, File.ReadAllLines(seeded).Select(l => l.StartsWith("vision.sh\t") ? "vision.sh\t" + BuiltInLibrarySeeder.Hash("old version\n") : l));
        Assert.Equal(["vision.sh"], seeder.Seed());
        Assert.Equal(current, File.ReadAllText(Vision));

        // Edited since: yours.
        File.WriteAllLines(seeded, File.ReadAllLines(seeded).Select(l => l.StartsWith("vision.sh\t") ? "vision.sh\t" + BuiltInLibrarySeeder.Hash("old version\n") : l));
        File.WriteAllText(Vision, "old version, edited\n");
        Assert.Empty(seeder.Seed());
        Assert.Equal("old version, edited\n", File.ReadAllText(Vision));
    }

    [Fact]
    public void An_install_from_before_hashes_is_updated_when_it_is_a_shipped_version()
    {
        // seeded-libraries.txt with names only, and vision.sh exactly as PR #31 shipped it.
        Directory.CreateDirectory(_paths.HomeScriptsDir);
        File.WriteAllText(Path.Combine(_paths.HomeMaxwellDir, "seeded-libraries.txt"), "vision.sh\n");
        File.WriteAllText(Vision, ShippedVision());
        Assert.Contains("vision.sh", new BuiltInLibrarySeeder(_paths).Seed());
        Assert.Contains("::progress", File.ReadAllText(Vision));

        // The same, edited: left alone.
        File.WriteAllText(Path.Combine(_paths.HomeMaxwellDir, "seeded-libraries.txt"), "vision.sh\n");
        File.WriteAllText(Vision, ShippedVision() + "# my change\n");
        Assert.DoesNotContain("vision.sh", new BuiltInLibrarySeeder(_paths).Seed());
        Assert.EndsWith("# my change\n", File.ReadAllText(Vision));
    }

    /// <summary>vision.sh as first shipped (its hash is one ShippedBeforeHashes knows), from git.</summary>
    private static string ShippedVision([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var file = Path.Combine(Path.GetDirectoryName(source)!, "Fixtures", "vision-v1.sh");
        return File.ReadAllText(file).Replace("\r\n", "\n");
    }

    [Fact]
    public void An_edited_or_deleted_library_is_left_alone()
    {
        var seeder = new BuiltInLibrarySeeder(_paths);
        seeder.Seed();
        File.WriteAllText(Vision, "# mine\n");
        Assert.Empty(seeder.Seed());
        Assert.Equal("# mine\n", File.ReadAllText(Vision)); // edited: never overwritten

        File.Delete(Vision);
        Assert.Empty(seeder.Seed());
        Assert.False(File.Exists(Vision)); // deleted: stays deleted
    }

    [Fact]
    public void A_users_own_vision_sh_wins()
    {
        Directory.CreateDirectory(_paths.HomeScriptsDir);
        File.WriteAllText(Vision, "# mine\n");
        Assert.DoesNotContain("vision.sh", new BuiltInLibrarySeeder(_paths).Seed());
        Assert.Equal("# mine\n", File.ReadAllText(Vision));
    }

    [Fact]
    public void Convert_docs_ships_too()
    {
        Assert.Contains("convert-docs.sh", new BuiltInLibrarySeeder(_paths).Seed());
        var library = LibraryCatalog.Load(_paths).Find("convert-docs.sh", out var problem);
        Assert.Null(problem);
        Assert.Equal(LibraryScope.Home, library!.Scope);
        Assert.Contains("informe.pdf.md", library.Instructions);
    }

    [Fact]
    public void Resize_images_ships_too()
    {
        Assert.Contains("resize-images.sh", new BuiltInLibrarySeeder(_paths).Seed());
        var library = LibraryCatalog.Load(_paths).Find("resize-images.sh", out var problem);
        Assert.Null(problem);
        Assert.Equal(LibraryScope.Home, library!.Scope);
        Assert.Contains("--max-side", library.Instructions);
        Assert.DoesNotContain("\r", File.ReadAllText(Path.Combine(_paths.HomeScriptsDir, "resize-images.sh")));
    }

    [Theory]
    [InlineData("/opt/tools/maxwell-cli", new string[0], "/opt/tools/maxwell-cli")] // the executable itself
    [InlineData("/usr/bin/dotnet", new[] { "maxwell-cli" }, "BASE/maxwell-cli")] // dotnet maxwell-cli.dll, apphost beside it
    [InlineData("/usr/bin/dotnet", new[] { "maxwell-cli.dll" }, "BASE/maxwell-cli.dll")] // no apphost: the dll
    [InlineData("/usr/bin/dotnet", new string[0], null)] // tests, the TUI without the CLI next to it
    public void MAXWELL_CLI_points_at_this_same_Maxwell(string processPath, string[] files, string? expected)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the cases use Unix names (maxwell-cli.exe on Windows)
        }

        var cli = NestedRun.ResolveCli(processPath, "BASE", path => files.Any(f => path == Path.Combine("BASE", f)));
        Assert.Equal(expected?.Replace("BASE/", "BASE" + Path.DirectorySeparatorChar), cli);
    }

    // The script itself, with MAXWELL_CLI pointing at a stand-in that prints what it was asked.
    private (int ExitCode, string Output) RunVision(params string[] arguments) => RunVision(progress: false, arguments);

    private (int ExitCode, string Output) RunVision(bool progress, params string[] arguments)
    {
        new BuiltInLibrarySeeder(_paths).Seed();
        Directory.CreateDirectory(_paths.WorkingRoot);
        var fake = Path.Combine(_root, "fake-maxwell");
        File.WriteAllText(fake, """
            #!/usr/bin/env bash
            [ "$2" = Nobody ] && { echo "No agent named 'Nobody'" >&2; exit 1; }
            echo "agent=$2 $3 prompt: ${5//$'\n'/ | }"
            """.Replace("\r", ""));
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var start = new ProcessStartInfo("bash") { WorkingDirectory = _paths.WorkingRoot, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Vision);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["MAXWELL_CLI"] = fake;
        start.Environment.Remove("MAXWELL_VISION_AGENT");
        if (progress)
        {
            start.Environment["MAXWELL_PROGRESS"] = "1";
        }
        else
        {
            start.Environment.Remove("MAXWELL_PROGRESS");
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private void Images(params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(_paths.WorkingRoot, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
        }
    }

    [Fact]
    public void Asks_about_each_image_separately_and_labels_the_answers()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Images("photos/a.png", "photos/B.JPG", "photos/deeper/c.png", "my photo.webp");
        File.WriteAllText(Path.Combine(_paths.WorkingRoot, "photos", "notes.txt"), "x");

        var (exitCode, output) = RunVision("How many cats?", "photos", "my photo.webp", "missing.png");

        Assert.Equal(1, exitCode); // missing.png
        Assert.Contains("### photos/a.png\nagent=ImageAssistant -t prompt:", output);
        Assert.Contains("Question: How many cats? |  | Image to examine: @\"photos/a.png\"", output);
        Assert.Contains("### photos/B.JPG", output);
        Assert.Contains("Image to examine: @\"my photo.webp\"", output);
        Assert.DoesNotContain("deeper", output); // a folder means the images directly in it
        Assert.DoesNotContain("notes.txt", output);
        Assert.Contains("- missing.png: not found", output);
    }

    [Fact]
    public void Together_sends_every_image_and_the_references_in_one_request()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Images("ref.png", "a.png", "b.png");

        var (exitCode, output) = RunVision("--together", "--agent", "Vision", "--ref", "ref.png", "Is the person here?", "a.png", "b.png");

        Assert.Equal(0, exitCode);
        Assert.Contains("### 2 images together\nagent=Vision", output);
        Assert.Contains("Reference image (what or who to look for): @\"ref.png\" | Image to examine: @\"a.png\" | Image to examine: @\"b.png\"", output);
    }

    [Fact]
    public void The_same_error_twice_stops_and_usage_errors_exit_2()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Images("a.png", "b.png", "c.png");

        var (exitCode, output) = RunVision("--agent", "Nobody", "q", "a.png", "b.png", "c.png");
        Assert.Equal(1, exitCode);
        Assert.Contains("FAILED (exit code 1): No agent named 'Nobody'", output);
        Assert.Contains("Stopped after the same error twice", output);
        Assert.DoesNotContain("### c.png", output);

        Assert.Equal(2, RunVision("only a question").ExitCode);
        Assert.Equal(2, RunVision("q", "missing.png").ExitCode); // nothing to examine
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
