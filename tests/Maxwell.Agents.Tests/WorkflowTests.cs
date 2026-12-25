using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Models;
using Maxwell.Agents.Workflows;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>Parsing, templates and validation of workflow files.</summary>
public sealed class WorkflowDefinitionTests
{
    private static WorkflowDefinition Parse(string yaml, WorkflowScope scope = WorkflowScope.Home)
    {
        var (workflow, problem) = WorkflowParser.Parse("/w/.maxwell/workflows/report.yaml", yaml, scope);
        Assert.True(workflow is not null, problem);
        return workflow!;
    }

    private static string ParseError(string yaml)
    {
        var (workflow, problem) = WorkflowParser.Parse("/w/report.yaml", yaml, WorkflowScope.Home);
        Assert.Null(workflow);
        return problem!;
    }

    [Fact]
    public void AFullFile_IsRead()
    {
        var workflow = Parse("""
            description: Clean, chart, write
            inputs:
              file: { description: The workbook }
              out: { default: out/report.md }
            permissions: ["write(out/**)"]
            steps:
              - id: clean
                library: clean.py
                args: ["{{inputs.file}}", "clean.csv"]
                timeout_seconds: 30
              - id: charts
                agent: ChartMaker
                task: |
                  Chart @clean.csv.
                  Cleaning said: {{steps.clean.result}}
                retries: 2
              - id: check
                run: test -s out/report.md
            on_failure:
              diagnose: Supervisor
              notify: { run: echo failed }
            """);

        Assert.Equal("report", workflow.Name);
        Assert.Equal("Clean, chart, write", workflow.Description);
        Assert.True(workflow.Inputs[0].Required);
        Assert.Equal("out/report.md", workflow.Inputs[1].Default);
        Assert.Equal([WorkflowStepKind.Library, WorkflowStepKind.Agent, WorkflowStepKind.Run], workflow.Steps.Select(s => s.Kind));
        Assert.Equal(["{{inputs.file}}", "clean.csv"], workflow.Steps[0].Args);
        Assert.Equal(30, workflow.Steps[0].TimeoutSeconds);
        Assert.Equal(2, workflow.Steps[1].Retries);
        Assert.Contains("{{steps.clean.result}}", workflow.Steps[1].Task);
        Assert.Equal(["write(out/**)"], workflow.Permissions);
        Assert.Equal("Supervisor", workflow.OnFailure!.Diagnose);
        Assert.Equal("echo failed", workflow.OnFailure.Notify!.Run);
    }

    [Theory]
    [InlineData("steps:\n  - id: a\n    agent: X\n    run: ls", "step 'a': give exactly one of agent, library or run")]
    [InlineData("steps:\n  - id: a\n    run: ls\n  - id: a\n    run: ls", "step 'a': the id is used twice")]
    [InlineData("steps:\n  - id: a\n    agent: X", "step 'a': an agent step needs a task")]
    [InlineData("steps:\n  - run: ls", "step 1 has no id")]
    [InlineData("description: nothing", "there are no steps")]
    [InlineData("steps:\n  - id: a\n    agnet: X\n    task: t", "unknown key 'agnet'")]
    [InlineData("steps:\n  - id: a\n    run: ls\n    retries: 9", "retries must be between 0 and 5")]
    [InlineData("steps:\n  - id: a\n    run: ls\non_failure:\n  notify: { run: x, library: y }", "on_failure.notify: give exactly one of library or run")]
    public void Mistakes_AreReportedClearly(string yaml, string expected)
    {
        Assert.Contains(expected, ParseError(yaml));
    }

    [Fact]
    public void AnUnquotedColon_GetsAHint()
    {
        // Quotes inside an unquoted value don't protect its ": " - the line YAML users trip on.
        var problem = ParseError("steps:\n  - id: a\n    run: echo \"ok: done\"");
        Assert.StartsWith("line 3:", problem);
        Assert.Contains("needs quotes", problem);
    }

    [Fact]
    public void Templates_RenderAndFailLoudly()
    {
        string? Resolve(string r) => r == "inputs.name" ? "Ana" : null;

        Assert.Equal("Hola Ana!", WorkflowTemplate.Render("Hola {{ inputs.name }}!", Resolve));
        var ex = Assert.Throws<WorkflowTemplateException>(() => WorkflowTemplate.Render("{{inputs.nope}}", Resolve));
        Assert.Contains("{{inputs.nope}} has no value", ex.Message);
        Assert.Equal(["inputs.name", "steps.a.result"], WorkflowTemplate.References("{{inputs.name}} {{steps.a.result}}"));
    }

    [Fact]
    public void ForTheShell_ValuesBecomeVariables()
    {
        var (command, environment) = WorkflowTemplate.RenderForShell(
            "echo {{inputs.x}} \"q: {{inputs.x}}\" {{inputs.y}}", r => r == "inputs.x" ? "$(rm -rf /)" : "b");

        // Unquoted: quoted for you. Inside the author's double quotes: bare, so it doesn't close them.
        Assert.Equal("echo \"${MAXWELL_VALUE_1}\" \"q: ${MAXWELL_VALUE_1}\" \"${MAXWELL_VALUE_2}\"", command);
        Assert.Equal("$(rm -rf /)", environment["MAXWELL_VALUE_1"]);
        Assert.Equal("b", environment["MAXWELL_VALUE_2"]);
    }

    [Fact]
    public void TheValidator_ChecksNamesReferencesAndApprovals()
    {
        var root = Path.Combine(Path.GetTempPath(), "maxwell-wfv-" + Guid.NewGuid().ToString("N"));
        var projectScripts = Path.Combine(root, "project");
        Directory.CreateDirectory(projectScripts);
        File.WriteAllText(Path.Combine(projectScripts, "clean.py"), "# ---\n# description: Cleans.\n# ---\nprint(1)\n");

        try
        {
            var workflow = Parse("""
                inputs:
                  file: {}
                permissions: ["write(out/**", "bash(npm test*)"]
                steps:
                  - id: one
                    agent: Ghost
                    task: "{{inputs.file}} {{inputs.missing}} {{steps.two.result}} {{failure.step}}"
                  - id: two
                    library: clean.py
                    args: ["{{steps.one.result}}"]
                  - id: three
                    library: nope.sh
                on_failure:
                  diagnose: Nobody
                  notify: { run: "echo {{failure.report}} {{steps.one.result}}" }
                """);

            var libraries = LibraryCatalog.Load(Path.Combine(root, "home"), projectScripts);
            var problems = WorkflowValidator.Validate(workflow, ["Maxwell"], libraries, new LibraryTrustStore(Path.Combine(root, "trusted.json")));

            Assert.Contains("step 'one': no agent named 'Ghost' in agents.json", problems);
            Assert.Contains("step 'one': {{inputs.missing}} - there is no input 'missing'", problems);
            Assert.Contains("step 'one': {{steps.two.result}} - step 'two' doesn't run before this one", problems);
            Assert.Contains("step 'one': {{failure.step}} - failure.* is only for on_failure.notify", problems);
            Assert.Contains(problems, p => p.StartsWith("step 'two': the project library 'clean.py' isn't approved", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("step 'three':", StringComparison.Ordinal) && p.Contains("nope.sh"));
            Assert.Contains(problems, p => p.StartsWith("permissions: 'write(out/**'", StringComparison.Ordinal));
            Assert.Contains("on_failure.diagnose: no agent named 'Nobody' in agents.json", problems);
            Assert.Contains("on_failure.notify: {{steps.one.result}} - a step's result isn't available when notifying", problems);
            Assert.DoesNotContain(problems, p => p.Contains("failure.report"));
            Assert.Equal(9, problems.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Spaces, a glob, quotes, and command substitution: all of it must arrive as one plain word.
    private const string NastyValue = "C:/my docs/*.pdf \"q\" it's $(touch maxwell-pwned) `touch maxwell-pwned`";

    [Theory]
    [InlineData("printf '[%s]\\n' {{x}}", "[V]")]
    [InlineData("printf '[%s]\\n' \"{{x}}\"", "[V]")]
    [InlineData("printf '[%s]\\n' \"report: {{x}}\"", "[report: V]")]
    [InlineData("printf '[%s]\\n' \"{{x}} | {{x}}\"", "[V | V]")]
    [InlineData("printf '[%s]\\n' --out=\"{{x}}\"", "[--out=V]")]
    [InlineData("printf '[%s]\\n' --out={{x}}", "[--out=V]")]
    [InlineData("printf '[%s]\\n' '{{x}}'", "[V]")]
    [InlineData("printf '[%s]\\n' 'pre {{x}} post'", "[pre V post]")]
    [InlineData("printf '[%s]\\n' $'tab\\t{{x}}'", "[tab\tV]")]
    [InlineData("printf '[%s]\\n' \"\\\"{{x}}\\\"\"", "[\"V\"]")]
    [InlineData("printf '[%s]\\n' \"$(printf '%s' \"{{x}}\")\"", "[V]")]
    [InlineData("printf '[%s]\\n' \"$(printf '%s' {{x}})\"", "[V]")]
    [InlineData("# don't be fooled by this quote\nprintf '[%s]\\n' \"{{x}}\"", "[V]")]
    [InlineData("cat <<EOF\nline: {{x}}\nEOF", "line: V")]
    [InlineData("cat <<-EOF\n\tline: \"{{x}}\"\n\tEOF\nprintf '[%s]\\n' '{{x}}'", "line: \"V\"\n[V]")]
    public void InARun_AReferenceIsOneWord_QuotedOrNot(string template, string expected)
    {
        var (command, environment) = WorkflowTemplate.RenderForShell(template, _ => NastyValue);
        var output = RunBash(command, environment);

        Assert.Equal(expected.Replace("V", NastyValue), output);
    }

    [Fact]
    public void InAQuotedHeredoc_AReferenceCantWork_AndTheValidatorSaysSo()
    {
        var root = Path.Combine(Path.GetTempPath(), "maxwell-wfq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var workflow = Parse("""
            inputs:
              out: { default: out/report.md }
            steps:
              - id: quoted
                run: test -s "{{inputs.out}}"
              - id: single
                run: printf %s '{{inputs.out}}'
              - id: heredoc
                run: |
                  cat <<EOF
                  {{inputs.out}}
                  EOF
              - id: frozen
                run: |
                  cat <<'EOF'
                  {{inputs.out}}
                  EOF
            on_failure:
              notify:
                run: |
                  cat > alert.txt <<"END"
                  {{failure.step}}
                  END
            """);

        try
        {
            var problems = WorkflowValidator.Validate(workflow, [], LibraryCatalog.Load(root, root),
                new LibraryTrustStore(Path.Combine(root, "trusted.json")));

            Assert.Equal(
            [
                "step 'frozen': {{inputs.out}} is in a heredoc with a quoted delimiter (<<'EOF'), where bash expands nothing - use an unquoted delimiter (<<EOF) there",
                "on_failure.notify: {{failure.step}} is in a heredoc with a quoted delimiter (<<'EOF'), where bash expands nothing - use an unquoted delimiter (<<EOF) there",
            ], problems);
            Assert.Throws<WorkflowTemplateException>(() => WorkflowTemplate.RenderForShell(workflow.Steps[3].Run!, _ => "x"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string RunBash(string command, IReadOnlyDictionary<string, string> environment)
    {
        var directory = Path.Combine(Path.GetTempPath(), "maxwell-sh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "a.pdf"), ""); // something for a stray glob to match
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Tools.ShellLocator.Bash)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.True(process.ExitCode == 0, $"bash failed ({process.ExitCode}): {error}\n{command}");
            Assert.False(File.Exists(Path.Combine(directory, "maxwell-pwned")), "a value ran as a command");
            return output.ReplaceLineEndings("\n").TrimEnd('\n');
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void OutcomesWhenAndSkill_AreRead()
    {
        var workflow = Parse("""
            steps:
              - id: analyze
                agent: Analyst
                skill: risk-rules
                task: Grade it.
                outcomes: { high: "a serious accident", medium: one factor, low: }
              - id: call
                when: analyze is high
                run: echo call
              - id: either
                when: "analyze is not low , medium"
                run: echo x
            """);

        Assert.Equal(["high", "medium", "low"], workflow.Steps[0].Outcomes.Select(o => o.Name));
        Assert.Equal(["a serious accident", "one factor", null], workflow.Steps[0].Outcomes.Select(o => o.Criterion));
        Assert.Equal("risk-rules", workflow.Steps[0].Skill);
        Assert.Equal("agent Analyst, skill risk-rules", workflow.Steps[0].Summary);
        Assert.Equal("analyze is high", workflow.Steps[1].When!.ToString());
        Assert.Equal("analyze is not low, medium", workflow.Steps[2].When!.ToString());
        Assert.True(workflow.Steps[2].When!.IsMetBy("HIGH"));
        Assert.False(workflow.Steps[2].When!.IsMetBy("Medium"));
        Assert.False(workflow.Steps[2].When!.IsMetBy(null));
    }

    [Theory]
    [InlineData("steps:\n  - id: a\n    run: ls\n    outcomes: [only]", "step 'a': outcomes needs at least two choices")]
    [InlineData("steps:\n  - id: a\n    run: ls\n    outcomes: [yes, YES]", "step 'a': outcome 'yes' is listed twice")]
    [InlineData("steps:\n  - id: a\n    run: ls\n    outcomes: [very high, low]", "step 'a': outcome 'very high' - use letters")]
    [InlineData("steps:\n  - id: a\n    run: ls\n    outcomes: high", "step 'a': outcomes is a list")]
    [InlineData("steps:\n  - id: a\n    run: ls\n    when: a == high", "step 'a': when must read")]
    [InlineData("steps:\n  - id: a\n    run: ls\n    skill: x", "step 'a': skill is only for agent steps")]
    public void BranchingMistakes_AreReported(string yaml, string expected)
    {
        Assert.Contains(expected, ParseError(yaml));
    }

    [Fact]
    public void TheValidator_ChecksConditionsOutcomesAndSkills()
    {
        var root = Path.Combine(Path.GetTempPath(), "maxwell-wfb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var workflow = Parse("""
                steps:
                  - id: early
                    when: analyze is high
                    run: echo too early
                  - id: plain
                    run: echo "{{steps.plain2.outcome}}"
                  - id: analyze
                    agent: Analyst
                    skill: risk-rules
                    task: Grade it.
                    outcomes: [high, medium, low]
                  - id: typo
                    when: analyze is hihg
                    run: echo "{{steps.analyze.outcome}} {{steps.plain.outcome}}"
                  - id: plain2
                    when: plain is done
                    run: echo x
                  - id: ghost
                    when: nobody is x
                    agent: Analyst
                    skill: other-skill
                    task: hi
                """);

            var problems = WorkflowValidator.Validate(workflow, ["Analyst"], LibraryCatalog.Load(root, root),
                new LibraryTrustStore(Path.Combine(root, "t.json")), (agent, skill) => skill == "risk-rules");

            Assert.Equal(
            [
                "step 'early': when - step 'analyze' doesn't run before this one",
                "step 'plain': {{steps.plain2.outcome}} - step 'plain2' declares no outcomes",
                "step 'typo': when - 'hihg' isn't an outcome of 'analyze' (high, medium, low)",
                "step 'typo': {{steps.plain.outcome}} - step 'plain' declares no outcomes",
                "step 'plain2': when - step 'plain' declares no outcomes (add outcomes: [...] to it)",
                "step 'ghost': when - there is no step 'nobody'",
                "step 'ghost': Analyst has no skill 'other-skill' (skills/Analyst/other-skill/SKILL.md, in ~/.maxwell or the project)",
            ], problems);

            // medium and low have no step - a note, not an error ("typo" matches nothing; "early" handles high).
            Assert.Equal(["no step runs when analyze is medium or low - intended?"], WorkflowValidator.Notes(workflow));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Inputs_UseDefaults_AndMustBeDeclared()
    {
        var workflow = Parse("inputs:\n  file: { description: The workbook }\n  out: { default: o.md }\nsteps:\n  - id: a\n    run: ls");

        var (values, errors) = WorkflowValidator.ResolveInputs(workflow, new Dictionary<string, string> { ["FILE"] = "q3.xlsx" });
        Assert.Empty(errors);
        Assert.Equal("q3.xlsx", values["file"]);
        Assert.Equal("o.md", values["out"]);

        (_, errors) = WorkflowValidator.ResolveInputs(workflow, new Dictionary<string, string> { ["fiel"] = "x" });
        Assert.Contains("'fiel' isn't an input of this workflow (file, out)", errors);
        Assert.Contains("missing input 'file' (The workbook): add -i file=<value>", errors);
    }
}

/// <summary>Running workflows through the real session service: commands, libraries, and agents against a fake model server.</summary>
public sealed partial class WorkflowRunTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-wf-" + Guid.NewGuid().ToString("N"));
    // Only the agent test needs a model server; the others don't start one.
    private FakeAgentServer? _server;
    private string Home => Path.Combine(_root, "home");
    private string Work => Path.Combine(_root, "work");

    private MaxwellSessionService CreateService()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".maxwell", "workflows"));
        Directory.CreateDirectory(Work);
        File.WriteAllText(Path.Combine(Home, ".maxwell", "connections.json"), JsonSerializer.Serialize(new[]
        {
            new { name = "fake", clientType = "OpenAI", options = new { apiKey = "no-key", endpoint = _server?.Endpoint ?? "http://127.0.0.1:9/v1" } },
        }));
        File.WriteAllText(Path.Combine(Home, ".maxwell", "agents.json"), JsonSerializer.Serialize(
            new[] { "Maxwell", "Writer", "Supervisor" }.Select(name => new { name, connection = "fake", model = "fake", libraries = false })));

        return new MaxwellSessionService(new MaxwellPaths(homeRoot: Home, workingRoot: Work));
    }

    private WorkflowDefinition Define(string yaml, string name = "flow", bool project = false)
    {
        var dir = project ? Path.Combine(Work, ".maxwell", "workflows") : Path.Combine(Home, ".maxwell", "workflows");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".yaml");
        File.WriteAllText(path, yaml);
        var (workflow, problem) = WorkflowParser.Parse(path, yaml, project ? WorkflowScope.Project : WorkflowScope.Home);
        Assert.True(workflow is not null, problem);
        return workflow!;
    }

    private static Dictionary<string, string> Inputs(params (string Name, string Value)[] values) =>
        values.ToDictionary(v => v.Name, v => v.Value);

    [Fact]
    public async Task Steps_RunInOrder_AndPassResultsAlong()
    {
        var service = CreateService();
        var workflow = Define("""
            inputs:
              name: {}
            steps:
              - id: first
                run: echo "hello {{inputs.name}}"
              - id: second
                run: echo "got [{{steps.first.result}}]" > out.txt && cat out.txt
            """);

        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(("name", "Ana")), new Recorder());

        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Equal("hello Ana", run.Step("first")!.Result);
        Assert.Equal("got [hello Ana]", File.ReadAllText(Path.Combine(Work, "out.txt")).Trim());

        // Saved, and listed.
        var saved = new WorkflowRunner(service).Runs.Load(run.RunId)!;
        Assert.Equal(WorkflowRunStatus.Succeeded, saved.Status);
        Assert.Equal(run.RunId, Assert.Single(new WorkflowRunner(service).Runs.List()).RunId);
    }

    [Fact]
    public async Task AFailure_StopsTheRun_WritesTheReport_AndNotifies()
    {
        var service = CreateService();
        var workflow = Define("""
            steps:
              - id: ok
                run: echo fine
              - id: broken
                run: echo "boom" >&2; exit 3
              - id: never
                run: touch never.txt
            on_failure:
              notify:
                run: 'echo "$MAXWELL_FAILED_STEP|$MAXWELL_FAILURE_REPORT|$MAXWELL_RUN_ID" > alert.txt'
            """);

        var recorder = new Recorder();
        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), recorder);

        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Equal(WorkflowStepStatus.Pending, run.Step("never")!.Status);
        Assert.False(File.Exists(Path.Combine(Work, "never.txt")));
        Assert.Equal("broken", run.Failure!.StepId);
        Assert.Equal("exit code 3:\nboom", run.Failure.Error);
        Assert.Equal("sent", run.Failure.Notification);

        var alert = File.ReadAllText(Path.Combine(Work, "alert.txt")).Trim().Split('|');
        Assert.Equal("broken", alert[0]);
        Assert.Equal(run.Failure.ReportPath, alert[^2]);
        Assert.Equal(run.RunId, alert[^1]);

        var report = File.ReadAllText(run.Failure.ReportPath!);
        Assert.Contains("# Workflow flow failed at step broken", report);
        Assert.Contains("    boom", report);
        Assert.Contains($"maxwell-cli workflow resume {run.RunId}", report);
        Assert.Contains("boom", recorder.Output);
    }

    [Fact]
    public async Task Retries_GiveAStepMoreAttempts()
    {
        var service = CreateService();
        var workflow = Define("""
            steps:
              - id: flaky
                run: n=$(cat n 2>/dev/null || echo 0); echo $((n+1)) > n; test $n -ge 2
                retries: 2
            """);

        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), new Recorder());

        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Equal(3, run.Step("flaky")!.Attempts);
    }

    [Fact]
    public async Task Resume_SkipsStepsAlreadyDone_AndFromStartsEarlier()
    {
        var service = CreateService();
        var yaml = """
            steps:
              - id: count
                run: echo x >> count.txt
              - id: gate
                run: test -f ready
              - id: after
                run: echo done
            """;
        var workflow = Define(yaml);
        var runner = new WorkflowRunner(service);
        var run = await runner.RunAsync(workflow, Inputs(), new Recorder());
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);

        File.WriteAllText(Path.Combine(Work, "ready"), "");
        run = await runner.ResumeAsync(runner.Runs.Load(run.RunId)!, workflow, fromStep: null, Inputs(), new Recorder());
        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Equal(1, run.Resumes);
        Assert.Single(File.ReadAllLines(Path.Combine(Work, "count.txt"))); // "count" wasn't repeated

        var again = await Assert.ThrowsAsync<WorkflowNotRunnableException>(() =>
            runner.ResumeAsync(run, workflow, fromStep: null, Inputs(), new Recorder()));
        Assert.Contains("already succeeded", again.Problems[0]);

        // A failed run resumed --from the first step repeats everything.
        File.Delete(Path.Combine(Work, "ready"));
        var second = await runner.RunAsync(workflow, Inputs(), new Recorder());
        File.WriteAllText(Path.Combine(Work, "ready"), "");
        await runner.ResumeAsync(second, workflow, fromStep: "count", Inputs(), new Recorder());
        Assert.Equal(3, File.ReadAllLines(Path.Combine(Work, "count.txt")).Length);
    }

    [Fact]
    public async Task Cancel_PutsTheStepBack_ForResume()
    {
        var service = CreateService();
        var workflow = Define("steps:\n  - id: slow\n    run: sleep 20\n  - id: next\n    run: echo next");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), new Recorder(), cts.Token);

        Assert.Equal(WorkflowRunStatus.Canceled, run.Status);
        Assert.Equal(WorkflowStepStatus.Pending, run.Step("slow")!.Status);
    }

    [Fact]
    public async Task ProjectWorkflows_NeedApproval_AndInvalidOnesDontStart()
    {
        var service = CreateService();
        var runner = new WorkflowRunner(service);

        var project = Define("steps:\n  - id: a\n    run: touch ran.txt", name: "proj", project: true);
        var ex = await Assert.ThrowsAsync<WorkflowNotRunnableException>(() => runner.RunAsync(project, Inputs(), new Recorder()));
        Assert.Contains("isn't approved yet", ex.Problems.Single());

        runner.Approve(project);
        Assert.Equal(WorkflowRunStatus.Succeeded, (await runner.RunAsync(project, Inputs(), new Recorder())).Status);

        File.AppendAllText(project.FullPath, "\n# edited\n");
        ex = await Assert.ThrowsAsync<WorkflowNotRunnableException>(() => runner.RunAsync(project, Inputs(), new Recorder()));
        Assert.Contains("changed since it was approved", ex.Problems.Single());

        var invalid = Define("steps:\n  - id: a\n    agent: Ghost\n    task: hi", name: "bad");
        ex = await Assert.ThrowsAsync<WorkflowNotRunnableException>(() => runner.RunAsync(invalid, Inputs(), new Recorder()));
        Assert.Contains("no agent named 'Ghost'", ex.Problems.Single());
        Assert.DoesNotContain(runner.Runs.List(), r => r.Workflow == "bad");
    }

    [Fact]
    public async Task AgentSteps_AreTasks_WithTheWorkflowsPermissions_AndAFailureIsDiagnosed()
    {
        _server = FakeAgentServer.Start();
        var service = CreateService();
        var workflow = Define("""
            permissions: ["write(out/**)"]
            steps:
              - id: write
                agent: Writer
                task: "WRITE:out/report.md Write the report."
              - id: chart
                agent: Writer
                task: "FAILME Chart it. Report said: {{steps.write.result}}"
            on_failure:
              diagnose: Supervisor
            """);

        var recorder = new Recorder();
        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), recorder);

        // Step 1: the write was allowed by the workflow's rule (nobody could have been asked), and complete_task's result is the step's.
        Assert.Equal("# Report", File.ReadAllText(Path.Combine(Work, "out", "report.md")));
        Assert.Equal("Report written to out/report.md", run.Step("write")!.Result);
        Assert.NotNull(run.Step("write")!.SessionId);

        // Step 2 failed with the agent's reason; its task text had step 1's result in it.
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Equal("the data has no rows", run.Failure!.Error);
        Assert.Contains(_server!.Prompts, p => p.Contains("Report said: Report written to out/report.md"));

        // The diagnosis: a task for Supervisor, without the workflow's permissions.
        Assert.Equal("Cause: no rows. Fix: export the data again.", run.Failure.Diagnosis);
        var diagnosisPrompt = Assert.Single(_server.Prompts, p => p.Contains("Find out why"));
        Assert.Contains("do NOT change, fix, delete or re-run anything", diagnosisPrompt);
        Assert.Contains("the data has no rows", diagnosisPrompt);
        Assert.Contains("## Diagnosis (Supervisor)", File.ReadAllText(run.Failure.ReportPath!));
        Assert.Null(service.ExtraAllowRules);

        // The board has the tasks, finished - `work` has nothing left to pick up.
        var tasks = service.Tasks.Load(service.GetProjectId());
        Assert.Equal(3, tasks.Count);
        Assert.All(tasks, t => Assert.StartsWith($"workflow flow ({run.RunId})", t.CreatedBy));
        Assert.DoesNotContain(tasks, t => t.Status is WorkItemStatus.Pending or WorkItemStatus.InProgress);

        Assert.Equal(["Writer", "Writer", "Supervisor"], recorder.Agents);

        // Their sessions are marked as task sessions: /sessions lists them only with "all".
        Assert.All(service.ListSessions(), summary => Assert.True(summary.IsTask));
    }

    [Fact]
    public async Task AStep_CantStartAnotherWorkflow()
    {
        var service = CreateService();
        var outer = Define("steps:\n  - id: a\n    run: echo outer", name: "outer");
        var inner = Define("steps:\n  - id: b\n    run: touch inner.txt", name: "inner");
        var runner = new WorkflowRunner(service);

        WorkflowNotRunnableException? nested = null;
        var observer = new Recorder
        {
            // Runs inside the outer run's flow, like an agent step's tool call would.
            OnStart = () => nested = Assert.ThrowsAsync<WorkflowNotRunnableException>(() => runner.RunAsync(inner, Inputs(), new Recorder())).GetAwaiter().GetResult(),
        };

        Assert.False(WorkflowRunner.IsInsideWorkflow);
        var run = await runner.RunAsync(outer, Inputs(), observer);

        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Contains("a workflow step can't start another workflow", nested!.Problems.Single());
        Assert.False(File.Exists(Path.Combine(Work, "inner.txt")));
        Assert.False(WorkflowRunner.IsInsideWorkflow);
    }

    [Fact]
    public async Task AgentSteps_RunUnattended_EvenWhenSomeoneCouldBeAsked()
    {
        _server = FakeAgentServer.Start();
        var service = CreateService();
        var prompt = new CountingPrompt();
        service.PermissionPrompt = prompt;

        // No permissions: in the workflow, so the agent's write isn't allowed - and nobody is asked.
        var workflow = Define("steps:\n  - id: write\n    agent: Writer\n    task: \"WRITE:out/report.md Write it.\"");
        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), new Recorder());

        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status); // the fake agent completes anyway
        Assert.False(File.Exists(Path.Combine(Work, "out", "report.md")));
        Assert.Equal(0, prompt.Asked);
        Assert.Same(prompt, service.PermissionPrompt); // restored after the run
    }

    [Fact]
    public async Task TheAgentTools_ListRunAndResume_WithProgress()
    {
        var service = CreateService();
        Define("description: Two steps\ninputs:\n  name: {}\nsteps:\n  - id: hello\n    run: echo \"hi {{inputs.name}}\"\n  - id: gate\n    run: test -f ready", name: "greet");
        var events = System.Threading.Channels.Channel.CreateUnbounded<StreamEvent>();
        var relay = new Tools.ToolActivityRelay();
        relay.Attach(events.Writer);
        var tools = new WorkflowAgentTools(service, relay);

        var list = tools.ListWorkflows();
        Assert.Contains("## greet", list);
        Assert.Contains("Inputs: name (required)", list);
        Assert.Contains("Status: ready", list);

        var missing = await tools.RunWorkflow("greet");
        Assert.Contains("missing input 'name'", missing);

        var failed = await tools.RunWorkflow("greet", new Dictionary<string, string> { ["name"] = "Ana" });
        Assert.StartsWith("Workflow greet: FAILED at step gate", failed);
        Assert.Contains("- hello (run: echo \"hi {{inputs.name}}\"): succeeded - hi Ana", failed);
        var runId = new WorkflowRunner(service).Runs.List().Single().RunId;
        Assert.Contains($"resume_workflow(runId: \"{runId}\")", failed);

        File.WriteAllText(Path.Combine(Work, "ready"), "");
        var resumed = await tools.ResumeWorkflow(runId);
        Assert.StartsWith($"Workflow greet: SUCCEEDED (run {runId})", resumed);

        Assert.Contains("There's no workflow run", await tools.ResumeWorkflow("../../etc/passwd"));
        Assert.Contains("No workflow named 'nope'", await tools.RunWorkflow("nope"));

        relay.Detach();
        events.Writer.Complete();
        var progress = new List<string>();
        await foreach (var e in events.Reader.ReadAllAsync())
        {
            progress.Add(((ToolProgress)e).Message);
        }

        Assert.Equal("▶ [1/2] hello → run: echo \"hi {{inputs.name}}\"", progress[0]);
        Assert.StartsWith("✘ gate", progress[3]);
        Assert.Equal("▶ [2/2] gate → run: test -f ready", progress[4]); // the resume skipped step 1, still "2/2"
    }

    [Fact]
    public async Task TheAgentTools_NeverApproveAProjectWorkflow()
    {
        var service = CreateService();
        Define("steps:\n  - id: a\n    run: touch ran.txt", name: "proj", project: true);
        var tools = new WorkflowAgentTools(service, new Tools.ToolActivityRelay());

        Assert.Contains("the user hasn't approved this project workflow", tools.ListWorkflows());
        var result = await tools.RunWorkflow("proj");

        Assert.Contains("isn't approved yet", result);
        Assert.Contains("Only the user can approve a workflow", result);
        Assert.False(File.Exists(Path.Combine(Work, "ran.txt")));
        Assert.Equal(LibraryTrustStore.Status.Unknown, new WorkflowRunner(service).TrustStatus(new WorkflowRunner(service).LoadWorkflows().Find("proj", out _)!));
    }

    [Fact]
    public async Task ACommandsLastLine_PicksTheBranch_AndOtherBranchesAreSkipped()
    {
        var service = CreateService();
        var workflow = Define("""
            inputs:
              score: {}
            steps:
              - id: classify
                run: |
                  echo "score {{inputs.score}}"
                  if [ "{{inputs.score}}" -ge 70 ]; then echo HIGH; elif [ "{{inputs.score}}" -ge 30 ]; then echo medium; else echo low; fi
                outcomes: [high, medium, low]
              - id: call
                when: classify is high
                run: echo calling; echo calling > branch.txt
              - id: mail
                when: classify is medium, high
                run: echo "mail after [{{steps.call.result}}]" >> branch.txt
              - id: policy
                when: classify is not high, medium
                run: echo policy > branch.txt
              - id: after-policy
                when: policy is never, ever
                run: echo unreachable
              - id: log
                run: echo "{{steps.classify.outcome}}|{{steps.policy.result}}" > log.txt
            """.Replace("policy is never, ever", "classify is low"));
        var runner = new WorkflowRunner(service);
        var recorder = new Recorder();

        var run = await runner.RunAsync(workflow, Inputs(("score", "50")), recorder);

        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Equal("medium", run.Step("classify")!.Outcome);
        Assert.Equal(["call", "policy", "after-policy"], run.Steps.Where(s => s.Status == WorkflowStepStatus.Skipped).Select(s => s.Id));
        Assert.Equal("classify = medium", run.Step("call")!.SkipReason);
        Assert.Equal("mail after []", File.ReadAllText(Path.Combine(Work, "branch.txt")).Trim()); // a skipped step's result is empty
        Assert.Equal("medium|", File.ReadAllText(Path.Combine(Work, "log.txt")).Trim());
        Assert.Equal(["call", "policy", "after-policy"], recorder.Skipped);

        // "HIGH" matches "high" (case doesn't matter); the outcome is stored as declared.
        run = await runner.RunAsync(workflow, Inputs(("score", "90")), new Recorder());
        Assert.Equal("high", run.Step("classify")!.Outcome);
        Assert.Equal("mail after [calling]", File.ReadAllLines(Path.Combine(Work, "branch.txt"))[^1]);
    }

    [Fact]
    public async Task AnUnknownLastLine_FailsTheStep()
    {
        var service = CreateService();
        var workflow = Define("steps:\n  - id: classify\n    run: echo maybe\n    outcomes: [yes, no]\n  - id: next\n    when: classify is yes\n    run: echo x");

        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), new Recorder());

        Assert.Equal(WorkflowRunStatus.Failed, run.Status);
        Assert.Equal("the last line of its output was \"maybe\"; it must be one of: yes, no", run.Failure!.Error);
    }

    [Fact]
    public async Task Resume_KeepsTheBranchesTaken_AndFromTheDeciderChoosesAgain()
    {
        var service = CreateService();
        var workflow = Define("""
            steps:
              - id: decide
                run: cat decision.txt
                outcomes: [a, b]
              - id: on-a
                when: decide is a
                run: echo a >> trail.txt
              - id: on-b
                when: decide is b
                run: echo b >> trail.txt
              - id: gate
                run: test -f ready
            """);
        File.WriteAllText(Path.Combine(Work, "decision.txt"), "a\n");
        var runner = new WorkflowRunner(service);

        var run = await runner.RunAsync(workflow, Inputs(), new Recorder());
        Assert.Equal(WorkflowRunStatus.Failed, run.Status);

        // Plain resume: the decision and the skipped branch are kept; nothing runs twice.
        File.WriteAllText(Path.Combine(Work, "ready"), "");
        run = await runner.ResumeAsync(run, workflow, fromStep: null, Inputs(), new Recorder());
        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Equal(["a"], File.ReadAllLines(Path.Combine(Work, "trail.txt")));

        // From the decider, with a different decision: the other branch runs.
        File.Delete(Path.Combine(Work, "ready"));
        var second = await runner.RunAsync(workflow, Inputs(), new Recorder());
        File.WriteAllText(Path.Combine(Work, "decision.txt"), "b\n");
        File.WriteAllText(Path.Combine(Work, "ready"), "");
        second = await runner.ResumeAsync(second, workflow, fromStep: "decide", Inputs(), new Recorder());
        Assert.Equal("b", second.Step("decide")!.Outcome);
        Assert.Equal(WorkflowStepStatus.Skipped, second.Step("on-a")!.Status);
        Assert.Equal(["a", "a", "b"], File.ReadAllLines(Path.Combine(Work, "trail.txt")));
    }

    [Fact]
    public async Task AnAgentDecides_WithItsSkill_AndMustGiveAValidOutcome()
    {
        _server = FakeAgentServer.Start();
        var service = CreateService();
        var skill = Path.Combine(Home, ".maxwell", "skills", "Writer", "risk-rules");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: risk-rules\ndescription: How to grade risk.\n---\nHIGH means a serious accident in 5 years.\n");

        var workflow = Define("""
            steps:
              - id: analyze
                agent: Writer
                skill: risk-rules
                task: "Grade the applicant. DECIDE:medium"
                outcomes:
                  high: a serious accident in the last five years
                  medium: one risk factor
                  low: nothing relevant
              - id: phone
                when: analyze is high
                run: echo phone > action.txt
              - id: mail
                when: analyze is medium
                run: echo "mail - {{steps.analyze.result}}" > action.txt
            """);

        var run = await new WorkflowRunner(service).RunAsync(workflow, Inputs(), new Recorder());

        Assert.Equal(WorkflowRunStatus.Succeeded, run.Status);
        Assert.Equal("medium", run.Step("analyze")!.Outcome);
        Assert.Equal("mail - Checked against the criteria.", File.ReadAllText(Path.Combine(Work, "action.txt")).Trim());

        // The task carried the skill and the decision with its criteria; the first complete_task (no outcome) was refused.
        var prompt = Assert.Single(_server!.Prompts, p => p.Contains("Grade the applicant", StringComparison.Ordinal));
        Assert.Contains("## Skill: risk-rules", prompt);
        Assert.Contains("HIGH means a serious accident in 5 years.", prompt);
        Assert.Contains("- medium: one risk factor", prompt);
        var task = service.Tasks.Load(service.GetProjectId()).Single();
        Assert.Equal(("medium", WorkItemStatus.Done), (task.Outcome, task.Status));
    }

    private sealed class CountingPrompt : Permissions.IPermissionPrompt
    {
        public int Asked { get; private set; }

        public Task<Permissions.PermissionAnswer> AskAsync(Permissions.PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(Permissions.PermissionAnswer.Yes);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class Recorder : IWorkflowObserver
    {
        private readonly StringBuilder _output = new();
        public Action? OnStart { get; init; }
        public List<string> Skipped { get; } = [];
        public void OnStepSkipped(WorkflowStep step, string reason) => Skipped.Add(step.Id);
        public void OnStepStarted(WorkflowStep step, int attempt, int attempts) => OnStart?.Invoke();
        public List<string> Agents { get; } = [];
        public string Output { get { lock (_output) return _output.ToString(); } }
        public void OnOutput(string line, bool isError) { lock (_output) _output.AppendLine(line); }
        public void OnAgentStarted(WorkItem task) => Agents.Add(task.AssignedAgent);
    }

    /// <summary>
    /// An OpenAI-style server whose "agent" follows markers in its task: WRITE:path writes a file then
    /// completes; FAILME calls fail_task; a diagnosis task ("Find out why") completes with a diagnosis.
    /// </summary>
    private sealed partial class FakeAgentServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public string Endpoint { get; }
        public ConcurrentBag<string> Prompts { get; } = [];

        private FakeAgentServer(int port)
        {
            Endpoint = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        /// <summary>On a free port; another test can grab the port between the probe and the bind, so try again.</summary>
        public static FakeAgentServer Start()
        {
            for (var attempt = 1; ; attempt++)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                try
                {
                    return new FakeAgentServer(port);
                }
                catch (HttpListenerException) when (attempt < 10)
                {
                }
            }
        }

        [GeneratedRegex(@"task id: (task-[0-9a-f]+)")]
        private static partial Regex TaskId();

        [GeneratedRegex(@"WRITE:(\S+)")]
        private static partial Regex WriteMarker();

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }

                try { await HandleAsync(context); }
                catch (Exception) { /* the client went away */ }
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            var response = context.Response;
            if (context.Request.HttpMethod == "GET")
            {
                await WriteAsync(response, "application/json", """{"default_generation_settings":{"n_ctx":32768}}""");
                return;
            }

            string body;
            using (var reader = new StreamReader(context.Request.InputStream))
            {
                body = await reader.ReadToEndAsync();
            }

            var messages = JsonNode.Parse(body)!["messages"]!.AsArray();
            var firstUser = messages.First(m => (string?)m!["role"] == "user")!["content"]!;
            var prompt = firstUser is JsonValue ? (string)firstUser! : firstUser.ToJsonString();
            var toolsDone = messages.Count(m => (string?)m!["role"] == "tool");
            var finished = messages.Any(m => m!["tool_calls"]?.ToJsonString() is { } calls && (calls.Contains("complete_task") || calls.Contains("fail_task")));
            if (toolsDone == 0)
            {
                Prompts.Add(prompt);
            }

            var taskId = TaskId().Match(prompt).Groups[1].Value;
            var write = WriteMarker().Match(prompt);

            var sse = new StringBuilder();
            void Chunk(object delta, string finish) => sse.Append("data: ").Append(JsonSerializer.Serialize(new
            {
                id = "x", @object = "chat.completion.chunk", created = 0, model = "fake",
                choices = new[] { new { index = 0, delta, finish_reason = finish } },
            })).Append("\n\n");
            void Call(string name, object arguments) => Chunk(new
            {
                role = "assistant",
                tool_calls = new[] { new { index = 0, id = $"c{messages.Count}", type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } } },
            }, "tool_calls");

            var lastTool = messages.LastOrDefault(m => (string?)m!["role"] == "tool")?["content"]?.ToString() ?? string.Empty;
            var decision = Regex.Match(prompt, @"DECIDE:(\w+)");

            if (prompt.Contains("## Decision", StringComparison.Ordinal) && toolsDone == 0)
            {
                // First, forget the outcome: complete_task must refuse.
                Call("complete_task", new { taskId, result = "Looked at it." });
            }
            else if (prompt.Contains("## Decision", StringComparison.Ordinal) && lastTool.Contains("Not completed", StringComparison.Ordinal))
            {
                Call("complete_task", new { taskId, result = "Checked against the criteria.", outcome = decision.Success ? decision.Groups[1].Value : "low" });
            }
            else if (finished)
            {
                Chunk(new { role = "assistant", content = "Done." }, "stop");
            }
            else if (prompt.Contains("Find out why", StringComparison.Ordinal))
            {
                Call("complete_task", new { taskId, result = "Cause: no rows. Fix: export the data again." });
            }
            else if (prompt.Contains("FAILME", StringComparison.Ordinal))
            {
                Call("fail_task", new { taskId, reason = "the data has no rows" });
            }
            else if (write.Success && toolsDone == 0)
            {
                Call("write", new { path = write.Groups[1].Value, content = "# Report" });
            }
            else
            {
                Call("complete_task", new { taskId, result = write.Success ? $"Report written to {write.Groups[1].Value}" : "done" });
            }

            sse.Append("data: [DONE]\n\n");
            await WriteAsync(response, "text/event-stream", sse.ToString());
        }

        private static async Task WriteAsync(HttpListenerResponse response, string contentType, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            response.ContentType = contentType;
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
            response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            try { await _loop; } catch (Exception) { }
        }
    }
}
