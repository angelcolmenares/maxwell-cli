using System.Text;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Models;
using Maxwell.Agents.Tools;
using Maxwell.Agents.Work;

namespace Maxwell.Agents.Workflows;

/// <summary>Progress of a workflow run. All methods are optional.</summary>
public interface IWorkflowObserver
{
    void OnStepStarted(WorkflowStep step, int attempt, int attempts) { }

    /// <summary>An agent started a task: a step's, or the diagnosis.</summary>
    void OnAgentStarted(WorkItem task) { }

    /// <summary>What that agent's turn reports (text, reasoning, tool calls...).</summary>
    void OnAgentEvent(WorkItem task, StreamEvent streamEvent) { }

    void OnAgentFinished(WorkItem task) { }

    /// <summary>A line printed by a library/run step or the notification.</summary>
    void OnOutput(string line, bool isError) { }

    void OnStepFinished(WorkflowStep step, WorkflowStepRun result) { }

    /// <summary>A step whose <c>when:</c> didn't match; <paramref name="reason"/> says why ("analyze = low").</summary>
    void OnStepSkipped(WorkflowStep step, string reason) { }

    void OnDiagnosisStarted(string agentName) { }

    void OnNotifying(string description) { }
}

/// <summary>The workflow can't start: invalid, not approved, or missing inputs. Nothing ran.</summary>
public sealed class WorkflowNotRunnableException(string workflow, IReadOnlyList<string> problems)
    : Exception($"Workflow '{workflow}' can't run: {string.Join("; ", problems)}")
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>
/// Runs workflows: the steps in order, each until it succeeds or runs out of retries, saving the
/// run after every change. Maxwell decides what runs next - no model is asked - so a step can't be
/// skipped, repeated or reported done when it failed.
///
/// <list type="bullet">
///   <item><b>agent</b> steps become a task on the board, run at once exactly like <c>maxwell-cli work</c>
///   runs one (fresh session, unattended, must end with complete_task / fail_task). The workflow's
///   <c>permissions:</c> are added to that session's allow rules. <c>work</c> never sees these tasks
///   pending: they're started as soon as they're created.</item>
///   <item><b>library</b> and <b>run</b> steps succeed with exit code 0; their output is their result.</item>
/// </list>
///
/// When a step fails for good the run stops, and: the <c>on_failure.diagnose</c> agent (if any)
/// investigates without changing anything - it gets no workflow permissions and no --allow-all - a
/// Markdown report is written next to the run file, and <c>on_failure.notify</c> (if any) sends the
/// alert. <see cref="ResumeAsync"/> continues from the failed step without repeating the ones done.
/// </summary>
public sealed class WorkflowRunner(MaxwellSessionService service)
{
    public const int DefaultRunTimeoutSeconds = 600;
    public const int MaxTimeoutSeconds = 3600;

    /// <summary>How much of a step's output its result keeps (what {{steps.id.result}} gives).</summary>
    private const int MaxResultChars = 8_000;

    // True inside a run (and everything it awaits: its agent steps' tool calls), so a step can't
    // launch another workflow. AsyncLocal: it follows the run's async flow, not a thread.
    private static readonly AsyncLocal<bool> Running = new();

    /// <summary>Whether the current code runs as part of a workflow (e.g. an agent step's tool call).</summary>
    public static bool IsInsideWorkflow => Running.Value;

    public WorkflowRunStore Runs => new(service.Paths.GetWorkflowRunsDir(service.GetProjectId()));

    public LibraryTrustStore Trust => new(service.Paths.TrustedWorkflowsFile);

    public WorkflowCatalog LoadWorkflows() => WorkflowCatalog.Load(service.Paths);

    /// <summary>Is this version of the workflow allowed to run? Home workflows always are.</summary>
    public LibraryTrustStore.Status TrustStatus(WorkflowDefinition workflow) =>
        workflow.Scope == WorkflowScope.Home
            ? LibraryTrustStore.Status.Trusted
            : Trust.GetStatus(workflow.FullPath, LibraryTrustStore.HashFile(workflow.FullPath));

    public void Approve(WorkflowDefinition workflow) =>
        Trust.Trust(workflow.FullPath, LibraryTrustStore.HashFile(workflow.FullPath));

    /// <summary>What would stop the workflow from running with these inputs (empty: it can run).</summary>
    public (IReadOnlyDictionary<string, string> Inputs, IReadOnlyList<string> Problems) Check(
        WorkflowDefinition workflow, IReadOnlyDictionary<string, string> givenInputs)
    {
        var problems = WorkflowValidator.Validate(
            workflow, service.LoadAgents().Select(a => a.Name).ToList(), service.LoadLibraries(), service.LibraryTrust,
            (agent, skill) => service.FindAgentSkill(agent, skill) is not null).ToList();
        var (inputs, inputProblems) = WorkflowValidator.ResolveInputs(workflow, givenInputs);
        problems.AddRange(inputProblems);
        return (inputs, problems);
    }

    public async Task<WorkflowRun> RunAsync(
        WorkflowDefinition workflow,
        IReadOnlyDictionary<string, string> givenInputs,
        IWorkflowObserver observer,
        CancellationToken cancellationToken = default)
    {
        var inputs = Prepare(workflow, givenInputs);
        var now = DateTimeOffset.UtcNow;
        var run = new WorkflowRun
        {
            RunId = WorkflowRunStore.NewRunId(now),
            Workflow = workflow.Name,
            WorkflowPath = workflow.FullPath,
            WorkflowSha256 = LibraryTrustStore.HashFile(workflow.FullPath),
            Inputs = new Dictionary<string, string>(inputs, StringComparer.OrdinalIgnoreCase),
            StartedAt = now,
            Steps = workflow.Steps.Select(s => new WorkflowStepRun { Id = s.Id, Summary = s.Summary }).ToList(),
        };

        return await ExecuteAsync(workflow, run, observer, cancellationToken);
    }

    /// <summary>
    /// Continues a failed or canceled run with the workflow as it is now (it may have been fixed):
    /// steps that succeeded before <paramref name="fromStep"/> (or before the first one that didn't)
    /// keep their results; the rest run again. Inputs given here replace the run's.
    /// </summary>
    public async Task<WorkflowRun> ResumeAsync(
        WorkflowRun run,
        WorkflowDefinition workflow,
        string? fromStep,
        IReadOnlyDictionary<string, string> inputOverrides,
        IWorkflowObserver observer,
        CancellationToken cancellationToken = default)
    {
        if (run.Status is WorkflowRunStatus.Succeeded)
        {
            throw new WorkflowNotRunnableException(workflow.Name, [$"run {run.RunId} already succeeded - start a new one with `workflow run {workflow.Name}`"]);
        }

        var fromIndex = fromStep is null ? -1 : workflow.Steps.ToList().FindIndex(s => string.Equals(s.Id, fromStep, StringComparison.OrdinalIgnoreCase));
        if (fromStep is not null && fromIndex < 0)
        {
            throw new WorkflowNotRunnableException(workflow.Name, [$"there is no step '{fromStep}' (steps: {string.Join(", ", workflow.Steps.Select(s => s.Id))})"]);
        }

        var merged = new Dictionary<string, string>(run.Inputs, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in inputOverrides)
        {
            merged[name] = value;
        }

        var inputs = Prepare(workflow, merged);

        // Rebuild the step list from the workflow as it is now: steps keep a success only if every
        // step before them did too (and they come before --from).
        List<WorkflowStepRun> steps = [];
        var keep = true;
        for (var i = 0; i < workflow.Steps.Count; i++)
        {
            var step = workflow.Steps[i];
            var previous = run.Step(step.Id);
            keep = keep && (fromIndex < 0 || i < fromIndex) && previous is { Status: WorkflowStepStatus.Succeeded or WorkflowStepStatus.Skipped };
            steps.Add(keep ? previous! : new WorkflowStepRun { Id = step.Id, Summary = step.Summary });
        }

        run.Steps = steps;
        run.Inputs = new Dictionary<string, string>(inputs, StringComparer.OrdinalIgnoreCase);
        run.WorkflowPath = workflow.FullPath;
        run.WorkflowSha256 = LibraryTrustStore.HashFile(workflow.FullPath);
        run.Status = WorkflowRunStatus.Running;
        run.FinishedAt = null;
        run.Failure = null;
        run.Resumes++;

        return await ExecuteAsync(workflow, run, observer, cancellationToken);
    }

    private IReadOnlyDictionary<string, string> Prepare(WorkflowDefinition workflow, IReadOnlyDictionary<string, string> givenInputs)
    {
        if (IsInsideWorkflow)
        {
            throw new WorkflowNotRunnableException(workflow.Name, ["a workflow step can't start another workflow - make it a step of this one instead"]);
        }

        var (inputs, problems) = Check(workflow, givenInputs);
        var trust = TrustStatus(workflow);
        if (trust != LibraryTrustStore.Status.Trusted)
        {
            problems = [.. problems, trust == LibraryTrustStore.Status.Changed
                ? $"the workflow file changed since it was approved - review it, then `maxwell-cli workflow trust {workflow.Name}`"
                : $"this project workflow isn't approved yet - review it, then `maxwell-cli workflow trust {workflow.Name}`"];
        }

        return problems.Count > 0 ? throw new WorkflowNotRunnableException(workflow.Name, problems) : inputs;
    }

    /// <summary>
    /// Runs the run's remaining steps. Workflows are unattended wherever they're started from - the
    /// CLI, or run_workflow in a chat: nothing asks in the middle of a run, so the permission prompt and
    /// the library approver are off meanwhile (agent steps get "no one here to ask", as in `work`).
    /// </summary>
    private async Task<WorkflowRun> ExecuteAsync(WorkflowDefinition workflow, WorkflowRun run, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        var prompt = service.PermissionPrompt;
        var approver = service.LibraryApprover;
        var passwords = service.PasswordPrompt;
        service.PermissionPrompt = null;
        service.LibraryApprover = null;
        service.PasswordPrompt = null;
        Running.Value = true;
        try
        {
            return await ExecuteStepsAsync(workflow, run, observer, cancellationToken);
        }
        finally
        {
            Running.Value = false;
            service.PermissionPrompt = prompt;
            service.LibraryApprover = approver;
            service.PasswordPrompt = passwords;
        }
    }

    private async Task<WorkflowRun> ExecuteStepsAsync(WorkflowDefinition workflow, WorkflowRun run, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        var store = Runs;
        store.Save(run);

        foreach (var step in workflow.Steps)
        {
            var record = run.Step(step.Id)!;
            if (record.Status is WorkflowStepStatus.Succeeded or WorkflowStepStatus.Skipped)
            {
                continue;
            }

            if (step.When is { } when && SkipReason(run, when) is { } reason)
            {
                record.Summary = step.Summary;
                record.Status = WorkflowStepStatus.Skipped;
                record.SkipReason = reason;
                record.Result = record.Error = record.Outcome = null;
                record.Attempts = 0;
                record.StartedAt = record.FinishedAt = null;
                store.Save(run);
                observer.OnStepSkipped(step, reason);
                continue;
            }

            var attempts = 1 + step.Retries;
            record.Summary = step.Summary;
            record.Attempts = 0;
            record.Error = null;
            record.Result = null;
            record.Outcome = null;
            record.SkipReason = null;

            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                record.Status = WorkflowStepStatus.Running;
                record.Attempts = attempt;
                record.StartedAt = DateTimeOffset.UtcNow;
                record.FinishedAt = null;
                store.Save(run);
                observer.OnStepStarted(step, attempt, attempts);

                try
                {
                    var (succeeded, result, error) = await RunStepAsync(workflow, run, step, record, observer, cancellationToken);
                    record.Result = result;
                    record.Error = error;
                    record.Status = succeeded ? WorkflowStepStatus.Succeeded : WorkflowStepStatus.Failed;

                    // A library or command decides with the last line of its output.
                    if (succeeded && step.Outcomes.Count > 0 && step.Kind != WorkflowStepKind.Agent)
                    {
                        var last = (result ?? string.Empty).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? string.Empty;
                        record.Outcome = step.Outcomes.FirstOrDefault(o => string.Equals(o.Name, last, StringComparison.OrdinalIgnoreCase))?.Name;
                        if (record.Outcome is null)
                        {
                            record.Status = WorkflowStepStatus.Failed;
                            record.Error = $"the last line of its output was \"{last}\"; it must be one of: {string.Join(", ", step.Outcomes.Select(o => o.Name))}";
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    record.Status = WorkflowStepStatus.Pending;
                    record.Error = "canceled";
                    run.Status = WorkflowRunStatus.Canceled;
                    run.FinishedAt = DateTimeOffset.UtcNow;
                    store.Save(run);
                    return run;
                }
                catch (Exception ex)
                {
                    // Includes timeouts surfacing as OperationCanceledException without a user cancel.
                    record.Status = WorkflowStepStatus.Failed;
                    record.Error = ex.Message;
                }

                record.FinishedAt = DateTimeOffset.UtcNow;
                store.Save(run);
                observer.OnStepFinished(step, record);

                if (record.Status == WorkflowStepStatus.Succeeded)
                {
                    break;
                }
            }

            if (record.Status == WorkflowStepStatus.Failed)
            {
                run.Status = WorkflowRunStatus.Failed;
                run.FinishedAt = DateTimeOffset.UtcNow;
                run.Failure = new WorkflowFailure { StepId = step.Id, Error = record.Error ?? "failed" };
                store.Save(run);

                await HandleFailureAsync(workflow, run, step, record, store, observer, cancellationToken);
                return run;
            }
        }

        run.Status = WorkflowRunStatus.Succeeded;
        run.FinishedAt = DateTimeOffset.UtcNow;
        store.Save(run);
        return run;
    }

    private async Task<(bool Succeeded, string? Result, string? Error)> RunStepAsync(
        WorkflowDefinition workflow, WorkflowRun run, WorkflowStep step, WorkflowStepRun record, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        string? Resolve(string reference) => ResolveReference(workflow, run, reference, failure: null);

        switch (step.Kind)
        {
            case WorkflowStepKind.Agent:
            {
                var description = BuildAgentTask(step, WorkflowTemplate.Render(step.Task!, Resolve));
                var task = service.Tasks.Create(
                    service.GetProjectId(), step.Agent!, $"workflow {workflow.Name} ({run.RunId})", description,
                    step.Outcomes.Select(o => o.Name).ToList());
                record.TaskId = task.Id;

                var finished = await RunAgentTaskAsync(task, workflow.Permissions, allowAll: null, observer, cancellationToken);
                record.SessionId = finished.SessionId;
                record.Outcome = finished.Outcome;
                return finished.Status == WorkItemStatus.Done
                    ? (true, finished.Result, null)
                    : (false, null, finished.Result ?? "the agent failed the task");
            }

            case WorkflowStepKind.Library:
            {
                var library = service.LoadLibraries().Find(step.Library!, out var problem)
                              ?? throw new InvalidOperationException(problem);
                var arguments = step.Args.Select(a => WorkflowTemplate.Render(a, Resolve)).ToList();
                var outcome = await RunLibraryAsync(library, arguments, Environment(workflow, run, step.Id), step.TimeoutSeconds, observer, cancellationToken);
                return Describe(outcome, step.TimeoutSeconds ?? library.TimeoutSeconds ?? LibraryRunner.DefaultTimeoutSeconds);
            }

            default:
            {
                var (command, variables) = WorkflowTemplate.RenderForShell(step.Run!, Resolve);
                var environment = new Dictionary<string, string>(Environment(workflow, run, step.Id));
                foreach (var (name, value) in variables)
                {
                    environment[name] = value;
                }

                var timeout = Math.Clamp(step.TimeoutSeconds ?? DefaultRunTimeoutSeconds, 1, MaxTimeoutSeconds);
                var outcome = await WorkflowProcess.RunAsync(
                    ShellLocator.Bash, ["-c", command], service.Paths.WorkingRoot, environment, timeout, observer.OnOutput, cancellationToken);
                return Describe(outcome, timeout);
            }
        }
    }

    /// <summary>
    /// Runs a task through <see cref="WorkRunner"/> with the given extra allow rules (and, when not null,
    /// --allow-all forced to that value), restoring the service's settings afterwards. A cancel marks
    /// the task Failed: left InProgress or Pending, `work` could pick a workflow's step up on its own.
    /// </summary>
    private async Task<WorkItem> RunAgentTaskAsync(
        WorkItem task, IReadOnlyList<string> allowRules, bool? allowAll, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        var previousRules = service.ExtraAllowRules;
        var previousAllowAll = service.AllowAllTools;
        service.ExtraAllowRules = allowRules;
        service.AllowAllTools = allowAll ?? previousAllowAll;

        try
        {
            var finished = await new WorkRunner(service).RunTaskAsync(task, new AgentObserver(observer), cancellationToken);
            observer.OnAgentFinished(finished);
            return finished;
        }
        catch (OperationCanceledException)
        {
            service.Tasks.Update(service.GetProjectId(), task.Id, t =>
            {
                t.Status = WorkItemStatus.Failed;
                t.CompletedAt = DateTimeOffset.UtcNow;
                t.Result = "Canceled with its workflow run.";
            });
            throw;
        }
        finally
        {
            service.ExtraAllowRules = previousRules;
            service.AllowAllTools = previousAllowAll;
        }
    }

    private async Task<ProcessOutcome> RunLibraryAsync(
        LibraryDefinition library, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
        int? timeoutSeconds, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        var (fileName, commandArguments) = LibraryRunner.BuildCommand(library, arguments);
        var variables = new Dictionary<string, string>(environment)
        {
            ["MAXWELL_WORKING_DIR"] = service.Paths.WorkingRoot,
            ["MAXWELL_LIBRARY_DIR"] = Path.GetDirectoryName(library.FullPath)!,
            ["MAXWELL_LIBRARY_NAME"] = library.Name,
        };

        var timeout = Math.Clamp(timeoutSeconds ?? library.TimeoutSeconds ?? LibraryRunner.DefaultTimeoutSeconds, 1, MaxTimeoutSeconds);
        return await WorkflowProcess.RunAsync(fileName, commandArguments, service.Paths.WorkingRoot, variables, timeout, observer.OnOutput, cancellationToken);
    }

    private static (bool Succeeded, string? Result, string? Error) Describe(ProcessOutcome outcome, int timeoutSeconds)
    {
        if (outcome.StartError is not null)
        {
            return (false, null, outcome.StartError);
        }

        if (outcome.Succeeded)
        {
            return (true, Tail(outcome.Output, MaxResultChars), null);
        }

        var error = new StringBuilder(outcome.TimedOut ? $"timed out after {timeoutSeconds}s" : $"exit code {outcome.ExitCode}");
        var detail = outcome.ErrorOutput.Length > 0 ? outcome.ErrorOutput : outcome.Output;
        if (detail.Length > 0)
        {
            error.Append(":\n").Append(Tail(detail, 2_000));
        }

        return (false, null, error.ToString());
    }

    private static Dictionary<string, string> Environment(WorkflowDefinition workflow, WorkflowRun run, string stepId) => new()
    {
        ["MAXWELL_WORKFLOW"] = workflow.Name,
        ["MAXWELL_RUN_ID"] = run.RunId,
        ["MAXWELL_STEP"] = stepId,
    };

    private static string? ResolveReference(WorkflowDefinition workflow, WorkflowRun run, string reference, IReadOnlyDictionary<string, string>? failure)
    {
        var parts = reference.Split('.');
        return parts switch
        {
            ["inputs", var name] => run.Inputs.TryGetValue(name, out var value) ? value : null,
            // A skipped step (a branch not taken) has an empty result and outcome.
            ["steps", var id, "result"] => run.Step(id) switch
            {
                { Status: WorkflowStepStatus.Succeeded } step => step.Result ?? string.Empty,
                { Status: WorkflowStepStatus.Skipped } => string.Empty,
                _ => null,
            },
            ["steps", var id, "outcome"] => run.Step(id) switch
            {
                { Status: WorkflowStepStatus.Succeeded } step => step.Outcome ?? string.Empty,
                { Status: WorkflowStepStatus.Skipped } => string.Empty,
                _ => null,
            },
            ["run", "id"] => run.RunId,
            ["workflow", "name"] => workflow.Name,
            ["failure", var key] when failure is not null => failure.TryGetValue(key, out var value) ? value : null,
            _ => null,
        };
    }

    /// <summary>Null when the condition holds; otherwise why the step is skipped.</summary>
    private static string? SkipReason(WorkflowRun run, WorkflowCondition when)
    {
        var decider = run.Step(when.StepId);
        return decider switch
        {
            { Status: WorkflowStepStatus.Succeeded } when when.IsMetBy(decider.Outcome) => null,
            { Status: WorkflowStepStatus.Succeeded } => $"{decider.Id} = {decider.Outcome ?? "(none)"}",
            { Status: WorkflowStepStatus.Skipped } => $"{decider.Id} was skipped",
            _ => $"{when.StepId} didn't run",
        };
    }

    /// <summary>
    /// The agent's task: the step's text, then the skill to apply (its SKILL.md, loaded here so the
    /// agent doesn't have to decide to load it), then the decision it must end with.
    /// </summary>
    private string BuildAgentTask(WorkflowStep step, string task)
    {
        var builder = new StringBuilder(task.TrimEnd());
        if (step.Skill is { } skill && service.FindAgentSkill(step.Agent!, skill) is { } skillFile)
        {
            builder.AppendLine().AppendLine();
            builder.AppendLine($"## Skill: {skill}");
            builder.AppendLine();
            builder.AppendLine($"Apply this skill to the task - it's part of your instructions for it. Files it mentions are in {Path.GetDirectoryName(skillFile)}.");
            builder.AppendLine();
            builder.AppendLine(File.ReadAllText(skillFile).Trim());
        }

        if (step.Outcomes.Count > 0)
        {
            builder.AppendLine().AppendLine();
            builder.AppendLine("## Decision");
            builder.AppendLine();
            builder.AppendLine("This task ends with a decision. When you call complete_task, set outcome to exactly one of:");
            foreach (var outcome in step.Outcomes)
            {
                builder.AppendLine(outcome.Criterion is null ? $"- {outcome.Name}" : $"- {outcome.Name}: {outcome.Criterion}");
            }

            builder.AppendLine("Put your reasoning - what you found and why that outcome - in result.");
        }

        return builder.ToString().TrimEnd();
    }

    private async Task HandleFailureAsync(
        WorkflowDefinition workflow, WorkflowRun run, WorkflowStep step, WorkflowStepRun record,
        WorkflowRunStore store, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        var failure = run.Failure!;

        try
        {
            if (workflow.OnFailure?.Diagnose is { } diagnoser)
            {
                observer.OnDiagnosisStarted(diagnoser);
                var task = service.Tasks.Create(
                    service.GetProjectId(), diagnoser, $"workflow {workflow.Name} ({run.RunId})", BuildDiagnosisTask(workflow, run, step, record));
                failure.DiagnosisTaskId = task.Id;
                store.Save(run);

                // Diagnosing only: none of the workflow's permissions, and --allow-all doesn't reach it.
                var finished = await RunAgentTaskAsync(task, [], allowAll: false, observer, cancellationToken);
                failure.DiagnosisSessionId = finished.SessionId;
                failure.Diagnosis = finished.Status == WorkItemStatus.Done
                    ? finished.Result
                    : $"(The diagnosis didn't finish: {finished.Result})";
                store.Save(run);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            failure.Diagnosis = "(The diagnosis was canceled.)";
        }

        failure.ReportPath = store.GetReportFile(run.RunId);
        File.WriteAllText(failure.ReportPath, BuildReport(workflow, run, step, record));
        store.Save(run);

        if (workflow.OnFailure?.Notify is { } notify && !cancellationToken.IsCancellationRequested)
        {
            failure.Notification = await NotifyAsync(workflow, run, notify, observer, cancellationToken);
            store.Save(run);
        }
    }

    private async Task<string> NotifyAsync(WorkflowDefinition workflow, WorkflowRun run, WorkflowNotify notify, IWorkflowObserver observer, CancellationToken cancellationToken)
    {
        var failure = run.Failure!;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["step"] = failure.StepId,
            ["error"] = failure.Error,
            ["diagnosis"] = failure.Diagnosis ?? string.Empty,
            ["report"] = failure.ReportPath ?? string.Empty,
        };
        string? Resolve(string reference) => ResolveReference(workflow, run, reference, values);

        var environment = new Dictionary<string, string>(Environment(workflow, run, failure.StepId))
        {
            ["MAXWELL_FAILED_STEP"] = failure.StepId,
            ["MAXWELL_FAILURE_REPORT"] = failure.ReportPath ?? string.Empty,
        };

        try
        {
            ProcessOutcome outcome;
            int timeout;
            if (notify.Library is not null)
            {
                observer.OnNotifying($"library {notify.Library}");
                var library = service.LoadLibraries().Find(notify.Library, out var problem) ?? throw new InvalidOperationException(problem);
                timeout = notify.TimeoutSeconds ?? library.TimeoutSeconds ?? LibraryRunner.DefaultTimeoutSeconds;
                outcome = await RunLibraryAsync(library, notify.Args.Select(a => WorkflowTemplate.Render(a, Resolve)).ToList(), environment, notify.TimeoutSeconds, observer, cancellationToken);
            }
            else
            {
                observer.OnNotifying($"run: {notify.Run!.ReplaceLineEndings(" ").Trim()}");
                var (command, variables) = WorkflowTemplate.RenderForShell(notify.Run!, Resolve);
                foreach (var (name, value) in variables)
                {
                    environment[name] = value;
                }

                timeout = Math.Clamp(notify.TimeoutSeconds ?? 120, 1, MaxTimeoutSeconds);
                outcome = await WorkflowProcess.RunAsync(ShellLocator.Bash, ["-c", command], service.Paths.WorkingRoot, environment, timeout, observer.OnOutput, cancellationToken);
            }

            var (succeeded, _, error) = Describe(outcome, timeout);
            return succeeded ? "sent" : $"failed: {error}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "canceled";
        }
        catch (Exception ex)
        {
            return $"failed: {ex.Message}";
        }
    }

    private string BuildDiagnosisTask(WorkflowDefinition workflow, WorkflowRun run, WorkflowStep step, WorkflowStepRun record)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"The workflow \"{workflow.Name}\" (run {run.RunId}) stopped because step \"{step.Id}\" failed. Find out why.");
        builder.AppendLine();
        builder.AppendLine("You are diagnosing only: do NOT change, fix, delete or re-run anything - the user decides what to do with your diagnosis.");
        builder.AppendLine();
        AppendFailureDetails(builder, workflow, run, step, record);
        builder.AppendLine();
        builder.AppendLine("Look at the files, outputs and logs involved (read; bash only for read-only commands such as ls, cat or git status). " +
                           "Then call complete_task with your diagnosis as the result: the most likely cause, the evidence, and what the user " +
                           $"should change before resuming (`maxwell-cli workflow resume {run.RunId}`). Keep it short - about 10 lines.");
        return builder.ToString();
    }

    private string BuildReport(WorkflowDefinition workflow, WorkflowRun run, WorkflowStep step, WorkflowStepRun record)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"# Workflow {workflow.Name} failed at step {step.Id}");
        builder.AppendLine();
        builder.AppendLine($"- Run: {run.RunId} (started {run.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss})");
        builder.AppendLine($"- Workflow file: {workflow.FullPath}");
        builder.AppendLine($"- Working directory: {service.Paths.WorkingRoot}");
        builder.AppendLine();
        AppendFailureDetails(builder, workflow, run, step, record);

        if (run.Failure!.Diagnosis is { } diagnosis)
        {
            builder.AppendLine();
            builder.AppendLine($"## Diagnosis ({workflow.OnFailure!.Diagnose})");
            builder.AppendLine();
            builder.AppendLine(diagnosis.Trim());
        }

        builder.AppendLine();
        builder.AppendLine("## Next");
        builder.AppendLine();
        builder.AppendLine($"Fix the cause, then continue from the failed step: `maxwell-cli workflow resume {run.RunId}`");
        builder.AppendLine($"(steps already done are not repeated; `--from <step>` starts earlier).");
        return builder.ToString();
    }

    private void AppendFailureDetails(StringBuilder builder, WorkflowDefinition workflow, WorkflowRun run, WorkflowStep step, WorkflowStepRun record)
    {
        builder.AppendLine("## Failed step");
        builder.AppendLine();
        builder.AppendLine($"- Step: {step.Id} ({step.Summary}), {record.Attempts} attempt{(record.Attempts == 1 ? "" : "s")}");
        switch (step.Kind)
        {
            case WorkflowStepKind.Agent:
                builder.AppendLine($"- Task {record.TaskId}; the agent's session: {record.SessionId ?? "(none)"}" +
                                   (record.SessionId is not null
                                       ? $" (transcript: {service.Paths.GetSessionFile(service.GetProjectId(), record.SessionId)})"
                                       : string.Empty));
                builder.AppendLine("- Task given to the agent:");
                builder.AppendLine();
                builder.AppendLine(Indent(SafeRender(step.Task!, workflow, run)));
                break;

            case WorkflowStepKind.Library:
                builder.AppendLine($"- Arguments: {string.Join(" ", step.Args.Select(a => SafeRender(a, workflow, run)))}");
                break;

            default:
                builder.AppendLine("- Command:");
                builder.AppendLine();
                builder.AppendLine(Indent(step.Run!));
                break;
        }

        builder.AppendLine();
        builder.AppendLine("Error:");
        builder.AppendLine();
        builder.AppendLine(Indent(record.Error ?? "(none)"));

        if (run.Inputs.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## Inputs");
            builder.AppendLine();
            foreach (var (name, value) in run.Inputs)
            {
                builder.AppendLine($"- {name}: {value}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## Steps");
        builder.AppendLine();
        foreach (var s in run.Steps)
        {
            var detail = s.Status switch
            {
                WorkflowStepStatus.Succeeded => (s.Outcome is not null ? $" → {s.Outcome}" : string.Empty) +
                                                (!string.IsNullOrWhiteSpace(s.Result) ? $" - {Shorten(s.Result, 200)}" : string.Empty),
                WorkflowStepStatus.Skipped => $" ({s.SkipReason})",
                _ => string.Empty,
            };
            builder.AppendLine($"- {s.Id} ({s.Summary}): {s.Status}{detail}");
        }
    }

    private static string SafeRender(string template, WorkflowDefinition workflow, WorkflowRun run)
    {
        try
        {
            return WorkflowTemplate.Render(template, r => ResolveReference(workflow, run, r, failure: null));
        }
        catch (WorkflowTemplateException)
        {
            return template;
        }
    }

    private static string Indent(string text) => string.Join('\n', text.TrimEnd().Split('\n').Select(l => "    " + l.TrimEnd('\r')));

    private static string Shorten(string text, int max)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..max] + "…";
    }

    private static string Tail(string text, int max) => text.Length <= max ? text : "…" + text[^max..];

    /// <summary>Adapts the task observer of <see cref="WorkRunner"/> to the workflow's.</summary>
    private sealed class AgentObserver(IWorkflowObserver observer) : IWorkObserver
    {
        public void OnTaskStarted(WorkItem task) => observer.OnAgentStarted(task);
        public void OnEvent(WorkItem task, StreamEvent streamEvent) => observer.OnAgentEvent(task, streamEvent);
    }
}
