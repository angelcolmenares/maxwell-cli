using System.Text.Json;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Models;
using Maxwell.Agents.Permissions;
using Maxwell.Agents.Storage;
using Maxwell.Agents.Workflows;
using Xunit;

namespace Maxwell.Agents.Tests;

public sealed class WorkflowSmithTests : IDisposable
{
    private const string Report = """
        description: Count the lines of a file and write a summary
        inputs:
          file: { description: The file to count }
          out: { default: out/summary.md }
        permissions: ["write(out/**)"]
        steps:
          - id: count
            run: wc -l < "{{inputs.file}}"
          - id: summary
            agent: Writer
            task: |
              Write a one-line summary to {{inputs.out}}: @{{inputs.file}} has {{steps.count.result}} lines.
          - id: check
            run: test -s "{{inputs.out}}"
        on_failure:
          diagnose: Supervisor
          notify:
            run: echo "{{failure.step}} failed, see {{failure.report}}" >> alerts.log
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-workflowsmith-").FullName;
    private readonly MaxwellPaths _paths;
    private readonly MaxwellSessionService _service;

    public WorkflowSmithTests()
    {
        _paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));
        Directory.CreateDirectory(_paths.WorkingRoot);
        _service = new MaxwellSessionService(_paths);

        // Bootstrapped agents.json plus the two agents the workflow uses.
        var agents = JsonSerializer.Deserialize<List<AgentConfig>>(File.ReadAllText(_paths.AgentsFile), MaxwellJson.Options)!;
        agents.Add(new AgentConfig { Name = "Writer", Connection = "llama-cpp", Model = "gemma" });
        File.WriteAllText(_paths.AgentsFile, JsonSerializer.Serialize(agents, MaxwellJson.Options));
        File.WriteAllText(_paths.GetHomeAgentInstructionsFile("Writer"), "# Writer\n\nWrites short, plain reports from data files.\n");
    }

    private WorkflowAuthoringTools Smith(IPermissionPrompt? prompt, bool allowAll = false) => new(_service, () => prompt, () => allowAll);

    private string ProjectFile(string name) => Path.Combine(_paths.WorkingWorkflowsDir, name + ".yaml");

    [Fact]
    public async Task WriteWorkflow_ShowsTheFile_WritesWhenApproved_AndApprovesThatVersion()
    {
        var prompt = new FakePrompt(PermissionAnswer.Yes);

        var result = await Smith(prompt).WriteWorkflow("line-report", Report);

        var request = Assert.Single(prompt.Requests);
        Assert.Equal(("write", false), (request.Tool, request.OfferAlways));
        Assert.Equal(Report, request.Arguments["content"]);
        Assert.Equal(Report, File.ReadAllText(ProjectFile("line-report")));
        Assert.StartsWith($"Wrote {Path.Combine(".maxwell", "workflows", "line-report.yaml")}.", result);

        // Supervisor doesn't exist yet: reported, and nothing else is.
        Assert.Contains("It can't run yet:\n- on_failure.diagnose: no agent named 'Supervisor' in agents.json", result);
        Assert.DoesNotContain("approve", result);

        var runner = new WorkflowRunner(_service);
        Assert.Equal(LibraryTrustStore.Status.Trusted, runner.TrustStatus(runner.LoadWorkflows().Find("line-report", out _)!));
    }

    [Fact]
    public async Task AValidWorkflow_IsReportedReadyWithItsRunCommand()
    {
        var result = await Smith(new FakePrompt(PermissionAnswer.Yes)).WriteWorkflow("line-report", Report.Replace("  diagnose: Supervisor\n", ""), scope: "home");

        Assert.Contains("OK: 3 steps (count → summary → check), ready to run: `maxwell-cli workflow run line-report -i file=...`", result);
        Assert.True(File.Exists(Path.Combine(_paths.HomeWorkflowsDir, "line-report.yaml")));
    }

    [Theory]
    [InlineData("Report", "steps:\n  - id: a\n    agnet: Writer\n    task: hi", "unknown key 'agnet'")]
    [InlineData("Report", "steps:\n  - id: a\n    run: echo \"ok: done\"", "needs quotes")]
    [InlineData("../escape", "steps:\n  - id: a\n    run: ls", "isn't a workflow name")]
    [InlineData("a/b", "steps:\n  - id: a\n    run: ls", "isn't a workflow name")]
    public async Task WriteWorkflow_RejectsWhatWouldntLoad_WithoutBotheringTheUser(string name, string content, string expected)
    {
        var prompt = new FakePrompt(PermissionAnswer.Yes);

        var result = await Smith(prompt).WriteWorkflow(name == "Report" ? "broken" : name, content);

        Assert.Contains(expected, result);
        Assert.Empty(prompt.Requests);
        Assert.False(Directory.Exists(_paths.WorkingWorkflowsDir) && Directory.EnumerateFiles(_paths.WorkingWorkflowsDir).Any());
    }

    [Fact]
    public async Task NoMeansNo_AndWithNobodyToAskItRefuses_UnlessAllowAll()
    {
        Assert.Contains("the user said no", await Smith(new FakePrompt(PermissionAnswer.No)).WriteWorkflow("w", Report));
        Assert.Contains("there's no user here to approve it", await Smith(prompt: null).WriteWorkflow("w", Report));
        Assert.False(File.Exists(ProjectFile("w")));

        Assert.StartsWith("Wrote", await Smith(prompt: null, allowAll: true).WriteWorkflow("w", Report));
    }

    [Fact]
    public async Task EditWorkflow_ChangesOneExactPassage_AndKeepsItLoadable()
    {
        var smith = Smith(new FakePrompt(PermissionAnswer.Yes));
        await smith.WriteWorkflow("line-report", Report);

        Assert.Contains("wasn't found", await smith.EditWorkflow("line-report", "nope", "x"));
        Assert.Contains("more than once", await smith.EditWorkflow("line-report", "inputs.out", "x"));
        Assert.Contains("wouldn't load", await smith.EditWorkflow("line-report", "agent: Writer", "agent: Writer\n    run: ls"));

        var result = await smith.EditWorkflow("line-report", "  diagnose: Supervisor\n", string.Empty);
        Assert.StartsWith("Changed", result);
        Assert.Contains("OK: 3 steps", result);
        Assert.DoesNotContain("Supervisor", File.ReadAllText(ProjectFile("line-report")));
    }

    [Fact]
    public async Task ValidateWorkflow_SaysWhenAHandEditNeedsApprovalAgain()
    {
        var smith = Smith(new FakePrompt(PermissionAnswer.Yes));
        await smith.WriteWorkflow("line-report", Report.Replace("  diagnose: Supervisor\n", ""));
        Assert.StartsWith("OK:", smith.ValidateWorkflow("line-report"));

        File.AppendAllText(ProjectFile("line-report"), "# edited by hand\n");

        Assert.Contains("the user must approve this version before it runs", smith.ValidateWorkflow("line-report"));
        Assert.Contains("doesn't exist", smith.ValidateWorkflow("missing"));
    }

    [Fact]
    public async Task PreviewWorkflow_ShowsWhatEachStepGets_WithoutRunningAnything()
    {
        var smith = Smith(new FakePrompt(PermissionAnswer.Yes));
        await smith.WriteWorkflow("line-report", Report);

        var preview = smith.PreviewWorkflow("line-report", new Dictionary<string, string> { ["file"] = "data/notes.txt" });

        Assert.Contains("1. count - run", preview);
        Assert.Contains("wc -l < \"data/notes.txt\"", preview);
        Assert.Contains("Writer gets the task:", preview);
        Assert.Contains("Write a one-line summary to out/summary.md: @data/notes.txt has <result of count> lines.", preview);
        Assert.Contains("On failure: Supervisor diagnoses; alert: echo \"<failure step> failed, see <failure report>\" >> alerts.log", preview);
        Assert.Contains("<file>", smith.PreviewWorkflow("line-report"));
        Assert.False(File.Exists(Path.Combine(_paths.WorkingRoot, "alerts.log")));
    }

    [Fact]
    public async Task PreviewWorkflow_ShowsBranchesOutcomesAndSkills()
    {
        var skill = Path.Combine(_paths.HomeSkillsDir, "Writer", "risk-rules");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: risk-rules\ndescription: Grades risk.\n---\nRules.\n");
        var smith = Smith(new FakePrompt(PermissionAnswer.Yes));
        var result = await smith.WriteWorkflow("risk", """
            inputs:
              doc: {}
            steps:
              - id: analyze
                agent: Writer
                skill: risk-rules
                task: Grade @{{inputs.doc}}.
                outcomes: { high: a serious accident, low: nothing relevant }
              - id: call
                when: analyze is high
                run: echo "call about {{steps.analyze.outcome}}"
            """);

        Assert.Contains("Note: no step runs when analyze is low - intended?", result);
        var preview = smith.PreviewWorkflow("risk", new Dictionary<string, string> { ["doc"] = "a.pdf" });
        Assert.Contains("   with the skill risk-rules (its SKILL.md is added to the task)", preview);
        Assert.Contains("   decides: high = a serious accident; low = nothing relevant (given with complete_task)", preview);
        Assert.Contains("2. call - run - only when analyze is high", preview);
        Assert.Contains("echo \"call about <outcome of analyze>\"", preview);
    }

    [Fact]
    public void CompleteTask_NeedsOneOfTheTasksOutcomes()
    {
        var store = new TaskStore(_paths);
        var task = store.Create("p", "Writer", "me", "Grade it.", ["high", "low"]);
        var board = new Tools.TaskBoardTool(store, new MaxwellConfigRepository(_paths), "p", "Writer");

        Assert.Contains("needs an outcome, exactly one of: high, low.", board.CompleteTask(task.Id, "done"));
        Assert.Contains("(not \"medium\")", board.CompleteTask(task.Id, "done", "medium"));
        Assert.Equal(WorkItemStatus.Pending, store.Find("p", task.Id)!.Status);

        Assert.Equal($"Marked {task.Id} as Done, outcome: high.", board.CompleteTask(task.Id, "A serious accident in 2024.", "HIGH"));
        Assert.Equal(("high", "A serious accident in 2024."), (store.Find("p", task.Id)!.Outcome, store.Find("p", task.Id)!.Result));

        // Tasks without outcomes are unchanged.
        var plain = store.Create("p", "Writer", "me", "Do it.");
        Assert.Equal($"Marked {plain.Id} as Done.", board.CompleteTask(plain.Id, "done", "whatever"));
    }

    [Fact]
    public async Task ReadAndList_ShowWhatThereIs()
    {
        var smith = Smith(new FakePrompt(PermissionAnswer.Yes));
        await smith.WriteWorkflow("line-report", Report);

        Assert.Contains("description: Count the lines", smith.ReadWorkflow("line-report.yaml"));
        Assert.Contains("## line-report", smith.ListWorkflows());
        Assert.Contains("- Writer (tools: Filesystem) - Writes short, plain reports from data files.", smith.ListAgents());
        Assert.Contains("- WorkflowSmith (tools: WorkflowAuthoring) - You are WorkflowSmith.", smith.ListAgents());
        Assert.Contains("scope must be", smith.ReadWorkflow("x", scope: "global"));
    }

    [Fact]
    public async Task AnExistingYmlFile_IsTheOneEdited()
    {
        Directory.CreateDirectory(_paths.WorkingWorkflowsDir);
        File.WriteAllText(Path.Combine(_paths.WorkingWorkflowsDir, "old.yml"), "steps:\n  - id: a\n    run: echo one\n");

        await Smith(new FakePrompt(PermissionAnswer.Yes)).EditWorkflow("old", "echo one", "echo two");

        Assert.Contains("echo two", File.ReadAllText(Path.Combine(_paths.WorkingWorkflowsDir, "old.yml")));
        Assert.False(File.Exists(ProjectFile("old")));
    }

    [Fact]
    public void ANewInstall_HasWorkflowSmith_WithTheAuthoringTools()
    {
        var smith = Assert.Single(_service.LoadAgents(), a => a.Name == MaxwellBootstrapper.WorkflowSmithAgentName);
        Assert.Equal("WorkflowAuthoring", smith.ToolProfile);
        Assert.Contains("You are WorkflowSmith", File.ReadAllText(_paths.GetHomeAgentInstructionsFile("WorkflowSmith")));

        var tools = Tools.AgentToolset.CreateWorkflowAuthoringTools(
            new LibraryTools(LibraryCatalog.Load(_paths), _paths.WorkingRoot, new LibraryTrustStore(_paths.TrustedLibrariesFile), () => null),
            Smith(null));
        Assert.Equal(
            ["list_workflows", "list_agents", "list_libraries", "get_library", "read_workflow", "write_workflow", "edit_workflow", "validate_workflow", "preview_workflow"],
            tools.Select(t => t.Name));
    }

    [Fact]
    public void SeededInstructions_AreRefreshed_OnlyIfTheUserNeverEditedThem()
    {
        var file = Path.Combine(_root, "Smith.md");
        const string Old = "You are Smith.\nVersion 1.\n";
        var known = new HashSet<string> { MaxwellBootstrapper.InstructionsHash(Old) };

        File.WriteAllText(file, Old.Replace("\n", "\r\n")); // as written on Windows
        Assert.True(MaxwellBootstrapper.RefreshSeededInstructions(file, "Version 2.", known));
        Assert.Equal("Version 2.", File.ReadAllText(file));

        File.WriteAllText(file, Old + "My own rule.\n");
        Assert.False(MaxwellBootstrapper.RefreshSeededInstructions(file, "Version 2.", known));
        Assert.EndsWith("My own rule.\n", File.ReadAllText(file));
    }

    [Fact]
    public void TheCurrentInstructions_AreNotListedAsPrevious()
    {
        var current = File.ReadAllText(_paths.GetHomeAgentInstructionsFile(MaxwellBootstrapper.WorkflowSmithAgentName));
        Assert.Contains("Branches", current);
        Assert.DoesNotContain(MaxwellBootstrapper.InstructionsHash(current), MaxwellBootstrapper.PreviousWorkflowSmithInstructions);
    }

    [Fact]
    public void AnExistingInstall_GetsWorkflowSmithOnce()
    {
        var paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home2"), workingRoot: _paths.WorkingRoot);
        Directory.CreateDirectory(paths.HomeMaxwellDir);
        File.WriteAllText(paths.AgentsFile, JsonSerializer.Serialize(new List<AgentConfig>
        {
            new() { Name = "Maxwell", Connection = "bosgame", Model = "qwen3-coder", ClientType = "ChatCompletion" },
        }, MaxwellJson.Options));

        new MaxwellBootstrapper(paths).EnsureHomeStructure();
        List<AgentConfig> Agents() => JsonSerializer.Deserialize<List<AgentConfig>>(File.ReadAllText(paths.AgentsFile), MaxwellJson.Options)!;

        var smith = Assert.Single(Agents(), a => a.Name == "WorkflowSmith");
        Assert.Equal(("bosgame", "qwen3-coder", "WorkflowAuthoring"), (smith.Connection, smith.Model, smith.ToolProfile));

        File.WriteAllText(paths.AgentsFile, JsonSerializer.Serialize(Agents().Where(a => a.Name != "WorkflowSmith").ToList(), MaxwellJson.Options));
        new MaxwellBootstrapper(paths).EnsureHomeStructure();
        Assert.DoesNotContain(Agents(), a => a.Name == "WorkflowSmith");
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

    private sealed class FakePrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Requests { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer);
        }
    }
}
