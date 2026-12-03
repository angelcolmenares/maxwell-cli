using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Tools;

namespace Maxwell.Agents.Workflows;

/// <summary>
/// list_workflows / run_workflow / resume_workflow: an agent launching a workflow the user defined
/// and approved. Discoverable tools (behind search_tools), for agents with the Filesystem profile.
///
/// run_workflow and resume_workflow are governed by the permission rules like bash: a
/// <c>workflow(name)</c> allow rule, or the user's yes in a chat; in <c>work</c> only a rule or
/// --allow-all. The workflow must already be approved by the user (project workflows) - an agent can
/// never approve one. The call waits for the run to finish, reporting each step as
/// <see cref="ToolProgress"/>, and returns a summary the agent can act on.
/// </summary>
internal sealed class WorkflowAgentTools(MaxwellSessionService service, ToolActivityRelay activity)
{
    [Description(
        "List the workflows this project can run: predefined sequences of steps (agents, libraries, commands) " +
        "the user set up, e.g. a report pipeline. Shows each one's description, steps, inputs, and whether it can run. " +
        "Run one with run_workflow.")]
    public string ListWorkflows()
    {
        var runner = new WorkflowRunner(service);
        var catalog = runner.LoadWorkflows();
        if (catalog.Workflows.Count == 0)
        {
            return "There are no workflows. The user defines them as .yaml files in ~/.maxwell/workflows/ or ./.maxwell/workflows/.";
        }

        var builder = new StringBuilder();
        foreach (var workflow in catalog.Workflows)
        {
            builder.AppendLine($"## {workflow.Name}");
            if (workflow.Description.Length > 0)
            {
                builder.AppendLine(workflow.Description);
            }

            builder.AppendLine($"Steps: {string.Join(" → ", workflow.Steps.Select(s => $"{s.Id} ({s.Summary})"))}");
            builder.AppendLine(workflow.Inputs.Count == 0
                ? "Inputs: none"
                : "Inputs: " + string.Join("; ", workflow.Inputs.Select(i =>
                    $"{i.Name}{(i.Required ? " (required)" : $" (default: {i.Default})")}{(i.Description is { Length: > 0 } d ? $" - {d}" : string.Empty)}")));

            foreach (var step in workflow.Steps.Where(s => s.Outcomes.Count > 0 || s.When is not null))
            {
                builder.AppendLine($"  {step.Id}: " + string.Join("; ", new[]
                {
                    step.Outcomes.Count > 0 ? $"decides {string.Join(" / ", step.Outcomes.Select(o => o.Name))}" : null,
                    step.When is { } w ? $"runs when {w}" : null,
                }.OfType<string>()));
            }

            var problems = Problems(runner, workflow);
            builder.AppendLine(problems.Count == 0 ? "Status: ready" : $"Status: can't run - {string.Join("; ", problems)}");
            builder.AppendLine();
        }

        foreach (var problem in catalog.Problems)
        {
            builder.AppendLine($"(Not loaded: {Path.GetFileName(problem.FullPath)} - {problem.Reason})");
        }

        return builder.ToString().TrimEnd();
    }

    [Description(
        "Run one of the user's workflows (see list_workflows) and wait until it finishes. Maxwell runs its steps " +
        "in order and stops at the first failure. Returns each step's outcome; on failure, the error, a diagnosis " +
        "when the workflow has one, the report file, and the run id to resume it with resume_workflow once the " +
        "cause is fixed. Can take minutes. Only workflows the user approved can run.")]
    public async Task<string> RunWorkflow(
        [Description("The workflow's name, as list_workflows shows it.")] string name,
        [Description("The workflow's inputs as name → value, e.g. {\"file\": \"C:/data/q3.csv\"}. Inputs with a default can be left out.")]
        Dictionary<string, string>? inputs = null,
        CancellationToken cancellationToken = default)
    {
        var runner = new WorkflowRunner(service);
        var workflow = runner.LoadWorkflows().Find(name, out var problem);
        if (workflow is null)
        {
            return $"{problem} Use list_workflows to see them.";
        }

        return await ExecuteAsync("run_workflow", workflow,
            observer => runner.RunAsync(workflow, inputs ?? [], observer, cancellationToken));
    }

    [Description(
        "Continue a failed or stopped workflow run (its run id is in run_workflow's result) after the cause was fixed. " +
        "Steps that already succeeded aren't repeated; the failed step and the ones after it run. Use fromStep to " +
        "start earlier - e.g. when the fix was in data an earlier step read.")]
    public async Task<string> ResumeWorkflow(
        [Description("The run id, e.g. wf-20261202-143000-a1b2.")] string runId,
        [Description("Optional: start again at this step id (it and every step after it run).")] string? fromStep = null,
        [Description("Optional: inputs to change, as name → value; the others keep the run's values.")]
        Dictionary<string, string>? inputs = null,
        CancellationToken cancellationToken = default)
    {
        var runner = new WorkflowRunner(service);
        var run = runner.Runs.Load(runId);
        if (run is null)
        {
            return $"There's no workflow run '{runId}' in this project.";
        }

        var workflow = runner.LoadWorkflows().Find(run.Workflow, out var problem);
        if (workflow is null)
        {
            return problem!;
        }

        return await ExecuteAsync("resume_workflow", workflow,
            observer => runner.ResumeAsync(run, workflow, string.IsNullOrWhiteSpace(fromStep) ? null : fromStep, inputs ?? [], observer, cancellationToken));
    }

    private static List<string> Problems(WorkflowRunner runner, WorkflowDefinition workflow)
    {
        var placeholders = workflow.Inputs.Where(i => i.Required).ToDictionary(i => i.Name, _ => "x");
        var problems = runner.Check(workflow, placeholders).Problems.ToList();
        switch (runner.TrustStatus(workflow))
        {
            case LibraryTrustStore.Status.Changed:
                problems.Add($"it changed since the user approved it (the user runs `maxwell-cli workflow trust {workflow.Name}`)");
                break;
            case LibraryTrustStore.Status.Unknown:
                problems.Add($"the user hasn't approved this project workflow (they run `maxwell-cli workflow trust {workflow.Name}`)");
                break;
        }

        return problems;
    }

    private async Task<string> ExecuteAsync(string toolName, WorkflowDefinition workflow, Func<IWorkflowObserver, Task<WorkflowRun>> execute)
    {
        WorkflowRun run;
        try
        {
            run = await execute(new ProgressObserver(toolName, workflow.Steps, activity));
        }
        catch (WorkflowNotRunnableException ex)
        {
            var approval = ex.Problems.Any(p => p.Contains("workflow trust", StringComparison.Ordinal))
                ? " Only the user can approve a workflow; tell them."
                : string.Empty;
            return $"Workflow {workflow.Name} can't run:\n- {string.Join("\n- ", ex.Problems)}{approval}";
        }

        return Summarize(run);
    }

    internal static string Summarize(WorkflowRun run)
    {
        var builder = new StringBuilder();
        switch (run.Status)
        {
            case WorkflowRunStatus.Succeeded:
                builder.AppendLine($"Workflow {run.Workflow}: SUCCEEDED (run {run.RunId}).");
                break;
            case WorkflowRunStatus.Canceled:
                builder.AppendLine($"Workflow {run.Workflow}: STOPPED by the user (run {run.RunId}). It can be continued with resume_workflow.");
                break;
            default:
                builder.AppendLine($"Workflow {run.Workflow}: FAILED at step {run.Failure?.StepId} (run {run.RunId}).");
                break;
        }

        builder.AppendLine("Steps:");
        foreach (var step in run.Steps)
        {
            var detail = step.Status switch
            {
                WorkflowStepStatus.Succeeded => (step.Outcome is not null ? $"outcome {step.Outcome}. " : string.Empty) + Shorten(step.Result, 400),
                WorkflowStepStatus.Failed => Shorten(step.Error, 400),
                WorkflowStepStatus.Skipped => step.SkipReason,
                _ => null,
            };
            builder.AppendLine($"- {step.Id} ({step.Summary}): {step.Status.ToString().ToLowerInvariant()}" +
                               (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" - {detail}"));
        }

        if (run is { Status: WorkflowRunStatus.Failed, Failure: { } failure })
        {
            builder.AppendLine();
            builder.AppendLine($"Error: {failure.Error}");
            if (failure.Diagnosis is { } diagnosis)
            {
                builder.AppendLine();
                builder.AppendLine("Diagnosis:");
                builder.AppendLine(diagnosis.Trim());
            }

            builder.AppendLine();
            if (failure.ReportPath is not null)
            {
                builder.AppendLine($"Report: {failure.ReportPath}");
            }

            if (failure.Notification is not null)
            {
                builder.AppendLine($"Alert: {failure.Notification}");
            }

            builder.AppendLine($"Once the cause is fixed, continue with resume_workflow(runId: \"{run.RunId}\") " +
                               $"- or the user runs `maxwell-cli workflow resume {run.RunId}`.");
        }

        return builder.ToString().TrimEnd();
    }

    private static string? Shorten(string? text, int max)
    {
        if (text is null)
        {
            return null;
        }

        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..max] + "…";
    }

    /// <summary>Step-level progress as <see cref="ToolProgress"/> lines under the tool's running line.</summary>
    private sealed class ProgressObserver(string toolName, IReadOnlyList<WorkflowStep> steps, ToolActivityRelay activity) : IWorkflowObserver
    {
        private readonly Stopwatch _timer = new();

        private void Report(string message, ToolProgressKind kind = ToolProgressKind.Info) =>
            activity.Publish(new ToolProgress(toolName, message, kind));

        public void OnStepStarted(WorkflowStep step, int attempt, int attempts)
        {
            _timer.Restart();
            Report($"▶ [{WorkflowStepPosition.Of(steps, step)}/{steps.Count}] {step.Id} → {Shorten(step.Summary, 80)}" +
                   (attempts > 1 ? $" (attempt {attempt}/{attempts})" : string.Empty));
        }

        public void OnStepFinished(WorkflowStep step, WorkflowStepRun result)
        {
            var elapsed = $"{_timer.Elapsed.TotalSeconds:0.0}s";
            if (result.Status == WorkflowStepStatus.Succeeded)
            {
                Report($"✔ {step.Id} ({elapsed})" + (result.Outcome is not null ? $" → {result.Outcome}" : string.Empty), ToolProgressKind.Success);
            }
            else
            {
                Report($"✘ {step.Id} ({elapsed}): {Shorten((result.Error ?? "failed").Split('\n')[0], 120)}", ToolProgressKind.Failure);
            }
        }

        public void OnStepSkipped(WorkflowStep step, string reason) =>
            Report($"⤼ [{WorkflowStepPosition.Of(steps, step)}/{steps.Count}] {step.Id} skipped ({reason})");

        public void OnDiagnosisStarted(string agentName) => Report($"🔎 {agentName} is diagnosing the failure…");

        public void OnNotifying(string description) => Report($"📣 sending the alert: {Shorten(description, 80)}");
    }
}
