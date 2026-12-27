using System.CommandLine;
using System.Runtime.CompilerServices;
using Maxwell.App;

namespace Maxwell.Agents.Tests;

/// <summary>The shared command line accepts exactly what maxwell-cli accepted before System.CommandLine.</summary>
public sealed class MaxwellCommandLineTests
{
    [Fact]
    public async Task No_arguments_is_a_new_chat()
    {
        var options = await Run();
        Assert.Equal(new MaxwellOptions(), options);
    }

    [Theory]
    [InlineData("--session", "121313", "--agent", "MyAgent")]
    [InlineData("-s", "121313", "-a", "MyAgent")]
    [InlineData("--agent", "MyAgent", "--session", "121313")]
    public async Task Chat_takes_session_and_agent(params string[] args)
    {
        var options = await Run(args);
        Assert.Equal(MaxwellCommand.Chat, options.Command);
        Assert.Equal("121313", options.SessionId);
        Assert.Equal("MyAgent", options.AgentName);
        Assert.False(options.AllowAll);
    }

    [Fact]
    public async Task Allow_all_applies_to_chat_and_work()
    {
        Assert.True((await Run("--allow-all")).AllowAll);
        Assert.True((await Run("work", "--allow-all")).AllowAll);
    }

    [Fact]
    public async Task Work_takes_agent_and_max_tasks()
    {
        var options = await Run("work", "--agent", "ExcelExpert", "-n", "5");
        Assert.Equal(MaxwellCommand.Work, options.Command);
        Assert.Equal("ExcelExpert", options.AgentName);
        Assert.Equal(5, options.MaxTasks);

        Assert.Equal(MaxwellOptions.DefaultMaxTasks, (await Run("work")).MaxTasks);
    }

    [Fact]
    public async Task Tasks_and_libraries()
    {
        Assert.Equal(MaxwellCommand.Tasks, (await Run("tasks")).Command);

        var list = await Run("libraries");
        Assert.Equal(MaxwellCommand.Libraries, list.Command);
        Assert.Null(list.TrustLibrary);

        var trust = await Run("libraries", "trust", "deploy.sh");
        Assert.Equal(MaxwellCommand.Libraries, trust.Command);
        Assert.Equal("deploy.sh", trust.TrustLibrary);
    }

    [Fact]
    public async Task Prompt_file_and_single_turn()
    {
        var options = await Run("-p", "review @diff.txt", "-f", "notes.md", "-t", "--agent", "Writer");

        Assert.Equal(MaxwellCommand.Chat, options.Command);
        Assert.Equal(("review @diff.txt", "notes.md", true, "Writer"), (options.Prompt, options.PromptFile, options.SingleTurn, options.AgentName));

        var longForms = await Run("--prompt", "hi", "--file", "-", "--single-turn", "--session", "session-1");
        Assert.Equal(("hi", "-", true, "session-1"), (longForms.Prompt, longForms.PromptFile, longForms.SingleTurn, longForms.SessionId));

        // -t is its own option, not "-s t".
        var turn = await Run("-t", "-p", "x");
        Assert.True(turn.SingleTurn);
        Assert.Null(turn.SessionId);

        Assert.False((await Run("-p", "hi")).SingleTurn);
    }

    [Fact]
    public async Task Workflow_run_takes_inputs_and_allow_all()
    {
        var options = await Run("workflow", "run", "report", "-i", "file=C:\\data\\q3.xlsx", "--input", "note=a=b", "--allow-all");

        Assert.Equal(MaxwellCommand.Workflow, options.Command);
        Assert.Equal(WorkflowAction.Run, options.WorkflowAction);
        Assert.Equal("report", options.WorkflowName);
        Assert.Equal("C:\\data\\q3.xlsx", options.Inputs["file"]);
        Assert.Equal("a=b", options.Inputs["note"]); // only the first = splits
        Assert.True(options.AllowAll);
    }

    [Fact]
    public async Task Workflow_resume_show_and_the_rest()
    {
        var resume = await Run("workflow", "resume", "wf-1", "--from", "charts");
        Assert.Equal((WorkflowAction.Resume, "wf-1", "charts"), (resume.WorkflowAction, resume.RunId, resume.FromStep));

        Assert.Equal(WorkflowAction.Show, (await Run("workflow", "show", "wf-1")).WorkflowAction);
        Assert.Equal(WorkflowAction.Runs, (await Run("workflow", "runs")).WorkflowAction);
        Assert.Equal(WorkflowAction.List, (await Run("workflow", "list")).WorkflowAction);
        Assert.Equal("report", (await Run("workflow", "trust", "report")).WorkflowName);
    }

    [Theory]
    [InlineData("workflow", "run")]                         // missing the name
    [InlineData("workflow", "run", "x", "-i", "novalue")]   // not name=value
    [InlineData("workflow", "run", "x", "-i", "=v")]
    [InlineData("workflow", "list", "--allow-all")]
    [InlineData("workflow", "show")]
    [InlineData("workflow", "run", "x", "--from", "a")]     // --from is for resume
    [InlineData("work", "--prompt", "x")]           // --prompt/--file/--single-turn are chat only
    [InlineData("work", "-t")]
    [InlineData("-p")]                              // --prompt needs its text
    [InlineData("work", "--session", "1")]          // --session is chat only
    [InlineData("tasks", "--allow-all")]            // nothing to allow in a listing
    [InlineData("tasks", "--agent", "X")]
    [InlineData("libraries", "--agent", "X")]
    [InlineData("libraries", "trust")]              // missing the name
    [InlineData("work", "--max-tasks", "0")]
    [InlineData("work", "--max-tasks", "lots")]
    [InlineData("--max-tasks", "3")]                // work only
    [InlineData("--session")]                       // missing the id
    [InlineData("chat")]                            // unknown command
    [InlineData("convert")]                         // nothing to convert
    [InlineData("image", "resize", "fotos")]        // no size
    [InlineData("image", "resize", "--max-side", "10", "--width", "5", "fotos")] // two sizes
    [InlineData("image", "resize", "--max-side", "0", "fotos")]
    [InlineData("image", "resize", "--max-side", "10")] // no path
    [InlineData("image", "resize", "--max-side", "10", "--quality", "101", "fotos")]
    [InlineData("image", "resize", "--max-side", "10", "--format", "tiff", "fotos")]
    public void Rejects_what_makes_no_sense(params string[] args)
    {
        var result = Create(out _).Parse(args);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task Image_resize_carries_the_whole_request()
    {
        var options = await Run("image", "resize", "--width", "800", "-o", "web", "--format", "jpeg", "-q", "80", "-r", "--overwrite", "a.png", "fotos");

        Assert.Equal(MaxwellCommand.Image, options.Command);
        var request = options.ImageResize!;
        Assert.Equal(["a.png", "fotos"], request.Sources);
        Assert.Equal((Maxwell.Agents.Images.ResizeLimit.Width, 800L, "web"), (request.Limit, request.Size, request.OutputDirectory));
        Assert.Equal((Maxwell.Agents.Attachments.ImageFormat.Jpeg, 80, true, true), (request.Format, request.Quality, request.Recursive, request.Overwrite));

        var defaults = (await Run("image", "resize", "--max-side", "1600", "fotos")).ImageResize!;
        Assert.Equal((Maxwell.Agents.Images.ResizeLimit.MaxSide, 1600L, null, null, 90, false), (defaults.Limit, defaults.Size, defaults.OutputDirectory, defaults.Format, defaults.Quality, defaults.Recursive));
    }

    [Fact]
    public async Task Convert_carries_the_request()
    {
        var options = await Run("convert", "-r", "-o", "kb", "--overwrite", "docs", "a.pdf");
        Assert.Equal(MaxwellCommand.Convert, options.Command);
        Assert.Equal(["docs", "a.pdf"], options.Convert!.Sources);
        Assert.Equal(("kb", true, true), (options.Convert.OutputDirectory, options.Convert.Recursive, options.Convert.Overwrite));

        var defaults = (await Run("convert", "docs")).Convert!;
        Assert.Equal((null, false, false), (defaults.OutputDirectory, defaults.Recursive, defaults.Overwrite));
    }

    private static async Task<MaxwellOptions> Run(params string[] args)
    {
        var root = Create(out var captured);
        var result = root.Parse(args);
        Assert.Empty(result.Errors);
        Assert.Equal(0, await result.InvokeAsync(MaxwellCommandLine.InvocationConfiguration()));
        return captured.Value!;
    }

    private static RootCommand Create(out StrongBox<MaxwellOptions?> captured)
    {
        var box = new StrongBox<MaxwellOptions?>();
        captured = box;
        return MaxwellCommandLine.Create("test", (options, _) =>
        {
            box.Value = options;
            return Task.FromResult(0);
        });
    }
}
