using System.Diagnostics;
using Maxwell.Agents;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Models;
using Maxwell.Agents.Workflows;

using Maxwell.App.Rendering;

namespace Maxwell.App.Commands;

/// <summary><c>maxwell-cli workflow list | trust | run | resume | runs | show</c>.</summary>
internal static class WorkflowConsole
{
    public static async Task<int> RunAsync(MaxwellSessionService service, MaxwellOptions options)
    {
        var runner = new WorkflowRunner(service);
        return options.WorkflowAction switch
        {
            WorkflowAction.List => List(runner),
            WorkflowAction.Trust => Trust(runner, options.WorkflowName!),
            WorkflowAction.Run => await StartAsync(runner, options),
            WorkflowAction.Resume => await ResumeAsync(runner, options),
            WorkflowAction.Runs => ListRuns(runner),
            _ => Show(runner, options.RunId!),
        };
    }

    private static int List(WorkflowRunner runner)
    {
        var catalog = runner.LoadWorkflows();
        if (catalog.Workflows.Count == 0 && catalog.Problems.Count == 0)
        {
            Console.WriteLine("No workflows. Put <name>.yaml files in ~/.maxwell/workflows/ or ./.maxwell/workflows/ (see the README).");
            return 0;
        }

        foreach (var workflow in catalog.Workflows)
        {
            var (label, color) = workflow.Scope == WorkflowScope.Home
                ? ("home", ConsoleColor.DarkGray)
                : runner.TrustStatus(workflow) switch
                {
                    LibraryTrustStore.Status.Trusted => ("project, approved", ConsoleColor.Green),
                    LibraryTrustStore.Status.Changed => ("project, changed since approved", ConsoleColor.Yellow),
                    _ => ("project, not approved yet", ConsoleColor.Yellow),
                };

            Console.Write($"{workflow.Name}  ");
            StreamRenderer.WriteLine($"({label})", color);
            if (workflow.Description.Length > 0)
            {
                StreamRenderer.WriteLine($"    {workflow.Description.ReplaceLineEndings(" ")}", ConsoleColor.DarkGray);
            }

            StreamRenderer.WriteLine($"    steps: {string.Join(" → ", workflow.Steps.Select(s => s.Id))}", ConsoleColor.DarkGray);
            if (workflow.Inputs.Count > 0)
            {
                StreamRenderer.WriteLine(
                    $"    inputs: {string.Join(", ", workflow.Inputs.Select(i => i.Required ? i.Name : $"{i.Name}={i.Default}"))}",
                    ConsoleColor.DarkGray);
            }

            var (_, problems) = runner.Check(workflow, workflow.Inputs.Where(i => i.Required).ToDictionary(i => i.Name, _ => "x"));
            foreach (var problem in problems)
            {
                StreamRenderer.WriteLine($"    ✗ {problem}", ConsoleColor.Yellow);
            }

            foreach (var note in WorkflowValidator.Notes(workflow))
            {
                StreamRenderer.WriteLine($"    note: {note}", ConsoleColor.DarkGray);
            }
        }

        foreach (var problem in catalog.Problems)
        {
            StreamRenderer.WriteLine($"✗ {problem.FullPath}: {problem.Reason}", ConsoleColor.Yellow);
        }

        return catalog.Problems.Count == 0 ? 0 : 1;
    }

    private static int Trust(WorkflowRunner runner, string name)
    {
        var workflow = runner.LoadWorkflows().Find(name, out var problem);
        if (workflow is null)
        {
            Console.Error.WriteLine(problem);
            return 1;
        }

        if (workflow.Scope == WorkflowScope.Home)
        {
            Console.WriteLine($"{workflow.Name} is in your home folder: home workflows always run without asking.");
            return 0;
        }

        PrintDefinition(workflow);
        runner.Approve(workflow);
        StreamRenderer.WriteLine($"✓ {workflow.Name} approved (this version - you'll be asked again if it changes).", ConsoleColor.Green);
        return 0;
    }

    private static async Task<int> StartAsync(WorkflowRunner runner, MaxwellOptions options)
    {
        var workflow = runner.LoadWorkflows().Find(options.WorkflowName!, out var problem);
        if (workflow is null)
        {
            Console.Error.WriteLine(problem);
            return 1;
        }

        if (!EnsureApproved(runner, workflow))
        {
            return 1;
        }

        return await ExecuteAsync(options, workflow, (observer, token) => runner.RunAsync(workflow, options.Inputs, observer, token));
    }

    private static async Task<int> ResumeAsync(WorkflowRunner runner, MaxwellOptions options)
    {
        var run = runner.Runs.Load(options.RunId!);
        if (run is null)
        {
            Console.Error.WriteLine($"No workflow run '{options.RunId}' in this project (see `maxwell-cli workflow runs`).");
            return 1;
        }

        var workflow = runner.LoadWorkflows().Find(run.Workflow, out var problem);
        if (workflow is null)
        {
            Console.Error.WriteLine(problem);
            return 1;
        }

        if (!EnsureApproved(runner, workflow))
        {
            return 1;
        }

        if (!string.Equals(LibraryTrustStore.HashFile(workflow.FullPath), run.WorkflowSha256, StringComparison.OrdinalIgnoreCase))
        {
            StreamRenderer.WriteLine($"note: {workflow.Name} changed since this run started; the remaining steps follow the file as it is now.", ConsoleColor.DarkGray);
        }

        var done = run.Steps.Where(s => s.Status == WorkflowStepStatus.Succeeded).Select(s => s.Id).ToList();
        StreamRenderer.WriteLine(
            $"resuming {run.RunId}" + (options.FromStep is not null ? $" from {options.FromStep}" : done.Count > 0 ? $" (done: {string.Join(", ", done)})" : string.Empty),
            ConsoleColor.DarkGray);

        return await ExecuteAsync(options, workflow, (observer, token) => runner.ResumeAsync(run, workflow, options.FromStep, options.Inputs, observer, token));
    }

    /// <summary>A project workflow that isn't approved: show it and ask (when someone can answer).</summary>
    private static bool EnsureApproved(WorkflowRunner runner, WorkflowDefinition workflow)
    {
        var status = runner.TrustStatus(workflow);
        if (status == LibraryTrustStore.Status.Trusted)
        {
            return true;
        }

        var why = status == LibraryTrustStore.Status.Changed
            ? $"{workflow.Name} changed since you approved it."
            : $"{workflow.Name} is a project workflow you haven't approved yet.";

        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine($"{why} Review {workflow.FullPath}, then run `maxwell-cli workflow trust {workflow.Name}`.");
            return false;
        }

        StreamRenderer.WriteLine(why + " It will run:", ConsoleColor.Yellow);
        PrintDefinition(workflow);
        Console.Write("Approve this version and run it? [y/N] ");
        var answer = Console.ReadLine()?.Trim();
        if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Not approved; nothing ran.");
            return false;
        }

        runner.Approve(workflow);
        return true;
    }

    private static void PrintDefinition(WorkflowDefinition workflow)
    {
        StreamRenderer.WriteLine($"  {workflow.FullPath}", ConsoleColor.DarkGray);
        var position = 0;
        foreach (var step in workflow.Steps)
        {
            Console.WriteLine($"  {++position}. {step.Id}: {Shorten(step.Summary, 110)}");
        }

        if (workflow.Permissions.Count > 0)
        {
            Console.WriteLine($"  permissions for its agent steps: {string.Join(", ", workflow.Permissions)}");
        }

        if (workflow.OnFailure?.Notify is { } notify)
        {
            Console.WriteLine($"  on failure, notifies with: {(notify.Library is not null ? $"library {notify.Library}" : Shorten(notify.Run!, 100))}");
        }
    }

    private static async Task<int> ExecuteAsync(
        MaxwellOptions options, WorkflowDefinition workflow, Func<IWorkflowObserver, CancellationToken, Task<WorkflowRun>> execute)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            // Stop cleanly: the running step goes back to pending, and `workflow resume` picks it up.
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        StreamRenderer.WriteLine(
            options.AllowAll
                ? "permissions: --allow-all - the agent steps' bash/write/edit run without allow rules (deny rules still apply)"
                : "permissions: the agent steps' bash/write/edit run only where your allow rules or the workflow's permissions permit",
            ConsoleColor.DarkGray);

        try
        {
            var observer = new ConsoleWorkflowObserver(workflow.Steps);
            WorkflowRun run;
            try
            {
                run = await execute(observer, cts.Token);
            }
            catch (WorkflowNotRunnableException ex)
            {
                StreamRenderer.WriteLine($"Workflow '{workflow.Name}' can't run:", ConsoleColor.Red);
                foreach (var problem in ex.Problems)
                {
                    StreamRenderer.WriteLine($"  ✗ {problem}", ConsoleColor.Red);
                }

                return 1;
            }

            observer.Finish();
            Console.WriteLine();
            PrintOutcome(run);
            return run.Status == WorkflowRunStatus.Succeeded ? 0 : 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static void PrintOutcome(WorkflowRun run)
    {
        var elapsed = RunningTime(run);
        switch (run.Status)
        {
            case WorkflowRunStatus.Succeeded:
                var skipped = run.Steps.Count(s => s.Status == WorkflowStepStatus.Skipped);
                var ran = run.Steps.Count - skipped;
                StreamRenderer.WriteLine(
                    $"✔ {run.Workflow} succeeded - {ran} step{(ran == 1 ? "" : "s")}" + (skipped > 0 ? $" ran, {skipped} skipped," : string.Empty) +
                    $" in {FormatDuration(elapsed)} (run {run.RunId})", ConsoleColor.Green);
                break;

            case WorkflowRunStatus.Canceled:
                StreamRenderer.WriteLine($"■ {run.Workflow} canceled (run {run.RunId}). Continue with: maxwell-cli workflow resume {run.RunId}", ConsoleColor.Yellow);
                break;

            default:
                PrintFailure(run);
                break;
        }
    }

    private static void PrintFailure(WorkflowRun run)
    {
        var failure = run.Failure!;
        StreamRenderer.WriteLine($"✘ {run.Workflow} failed at step {failure.StepId} (run {run.RunId})", ConsoleColor.Red);
        foreach (var line in failure.Error.Split('\n').Take(12))
        {
            StreamRenderer.WriteLine($"  {line.TrimEnd('\r')}", ConsoleColor.Red);
        }

        if (failure.Diagnosis is { } diagnosis)
        {
            Console.WriteLine();
            StreamRenderer.WriteLine("Diagnosis:", ConsoleColor.Cyan);
            foreach (var line in diagnosis.Trim().Split('\n'))
            {
                Console.WriteLine($"  {line.TrimEnd('\r')}");
            }
        }

        Console.WriteLine();
        if (failure.ReportPath is not null)
        {
            StreamRenderer.WriteLine($"report: {failure.ReportPath}", ConsoleColor.DarkGray);
        }

        if (failure.Notification is { } notification)
        {
            StreamRenderer.WriteLine($"alert: {notification}", notification == "sent" ? ConsoleColor.DarkGray : ConsoleColor.Yellow);
        }

        Console.WriteLine($"Fix the cause, then continue with: maxwell-cli workflow resume {run.RunId}");
    }

    private static int ListRuns(WorkflowRunner runner)
    {
        var runs = runner.Runs.List();
        if (runs.Count == 0)
        {
            Console.WriteLine("No workflow runs in this project yet.");
            return 0;
        }

        foreach (var run in runs)
        {
            var color = ColorFor(run.Status);
            Console.Write($"{run.RunId}  ");
            StreamRenderer.WriteLine($"{run.Status,-9}", color);
            var where = run.Status is WorkflowRunStatus.Failed && run.Failure is { } f ? $", stopped at {f.StepId}" : string.Empty;
            var done = run.Steps.Count(s => s.Status == WorkflowStepStatus.Succeeded);
            StreamRenderer.WriteLine(
                $"    {run.Workflow}: {done}/{run.Steps.Count} steps{where} - {run.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}" +
                (run.Resumes > 0 ? $", resumed {run.Resumes}x" : string.Empty),
                ConsoleColor.DarkGray);
        }

        return 0;
    }

    private static int Show(WorkflowRunner runner, string runId)
    {
        var run = runner.Runs.Load(runId);
        if (run is null)
        {
            Console.Error.WriteLine($"No workflow run '{runId}' in this project (see `maxwell-cli workflow runs`).");
            return 1;
        }

        Console.Write($"{run.RunId}  {run.Workflow}  ");
        StreamRenderer.WriteLine(run.Status.ToString(), ColorFor(run.Status));
        StreamRenderer.WriteLine($"  started {run.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}" +
                                 (run.FinishedAt is not null ? $", steps ran {FormatDuration(RunningTime(run))}" : string.Empty) +
                                 (run.Resumes > 0 ? $", resumed {run.Resumes}x" : string.Empty), ConsoleColor.DarkGray);
        foreach (var (name, value) in run.Inputs)
        {
            StreamRenderer.WriteLine($"  input {name} = {value}", ConsoleColor.DarkGray);
        }

        Console.WriteLine();
        foreach (var step in run.Steps)
        {
            var (mark, color) = step.Status switch
            {
                WorkflowStepStatus.Succeeded => ("✔", ConsoleColor.Green),
                WorkflowStepStatus.Failed => ("✘", ConsoleColor.Red),
                WorkflowStepStatus.Running => ("…", ConsoleColor.Yellow),
                WorkflowStepStatus.Skipped => ("⤼", ConsoleColor.DarkGray),
                _ => ("·", ConsoleColor.DarkGray),
            };

            StreamRenderer.WriteLine($"{mark} {step.Id}  {Shorten(step.Summary, 90)}" + (step.Attempts > 1 ? $"  ({step.Attempts} attempts)" : string.Empty), color);
            if (step.SessionId is not null)
            {
                StreamRenderer.WriteLine($"    session: {step.SessionId}", ConsoleColor.DarkGray);
            }

            if (step.Outcome is not null)
            {
                StreamRenderer.WriteLine($"    outcome: {step.Outcome}", ConsoleColor.Cyan);
            }

            var text = step.Status switch
            {
                WorkflowStepStatus.Failed => step.Error,
                WorkflowStepStatus.Skipped => $"skipped: {step.SkipReason}",
                _ => step.Result,
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                StreamRenderer.WriteLine($"    {Shorten(text, 300)}", ConsoleColor.DarkGray);
            }
        }

        if (run.Status == WorkflowRunStatus.Failed && run.Failure is not null)
        {
            Console.WriteLine();
            PrintFailure(run);
        }

        return 0;
    }

    /// <summary>Time the steps actually ran - not the wall clock, which for a resumed run includes the pause to fix things.</summary>
    private static TimeSpan RunningTime(WorkflowRun run) =>
        run.Steps.Where(s => s is { StartedAt: not null, FinishedAt: not null })
            .Aggregate(TimeSpan.Zero, (total, s) => total + (s.FinishedAt!.Value - s.StartedAt!.Value));

    private static ConsoleColor ColorFor(WorkflowRunStatus status) => status switch
    {
        WorkflowRunStatus.Succeeded => ConsoleColor.Green,
        WorkflowRunStatus.Failed => ConsoleColor.Red,
        _ => ConsoleColor.Yellow,
    };

    private static string FormatDuration(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 60 ? $"{elapsed.TotalSeconds:0.0}s"
        : elapsed.TotalMinutes < 60 ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s"
        : $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";

    private static string Shorten(string text, int max)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..max] + "…";
    }

    private sealed class ConsoleWorkflowObserver(IReadOnlyList<WorkflowStep> steps) : IWorkflowObserver
    {
        private readonly Stopwatch _stepTimer = new();
        private StreamRenderer? _renderer;

        public void OnStepStarted(WorkflowStep step, int attempt, int attempts)
        {
            _stepTimer.Restart();
            Console.WriteLine();
            StreamRenderer.WriteLine(
                $"▶ [{WorkflowStepPosition.Of(steps, step)}/{steps.Count}] {step.Id} → {Shorten(step.Summary, 100)}" + (attempts > 1 ? $"  (attempt {attempt}/{attempts})" : string.Empty),
                ConsoleColor.Yellow);
        }

        public void OnAgentStarted(WorkItem task) => _renderer = new StreamRenderer(task.AssignedAgent);

        public void OnAgentEvent(WorkItem task, StreamEvent streamEvent) => _renderer?.Handle(streamEvent);

        public void OnAgentFinished(WorkItem task) => Finish();

        public void OnOutput(string line, bool isError) =>
            StreamRenderer.WriteLine($"  │ {line}", isError ? ConsoleColor.DarkYellow : ConsoleColor.DarkGray);

        public void OnStepFinished(WorkflowStep step, WorkflowStepRun result)
        {
            var elapsed = FormatDuration(_stepTimer.Elapsed);
            if (result.Status == WorkflowStepStatus.Succeeded)
            {
                StreamRenderer.WriteLine($"✔ {step.Id} ({elapsed})" + (result.Outcome is not null ? $" → {result.Outcome}" : string.Empty), ConsoleColor.Green);
            }
            else
            {
                var firstLine = (result.Error ?? "failed").Split('\n')[0].Trim();
                StreamRenderer.WriteLine($"✘ {step.Id} ({elapsed}): {Shorten(firstLine, 200)}", ConsoleColor.Red);
            }
        }

        public void OnStepSkipped(WorkflowStep step, string reason)
        {
            Console.WriteLine();
            StreamRenderer.WriteLine($"⤼ [{WorkflowStepPosition.Of(steps, step)}/{steps.Count}] {step.Id} skipped ({reason})", ConsoleColor.DarkGray);
        }

        public void OnDiagnosisStarted(string agentName)
        {
            Console.WriteLine();
            StreamRenderer.WriteLine($"🔎 {agentName} is diagnosing the failure (read-only)…", ConsoleColor.Cyan);
        }

        public void OnNotifying(string description)
        {
            Console.WriteLine();
            StreamRenderer.WriteLine($"📣 sending the alert: {Shorten(description, 100)}", ConsoleColor.Cyan);
        }

        public void Finish()
        {
            _renderer?.EndTurn();
            _renderer = null;
        }
    }
}
