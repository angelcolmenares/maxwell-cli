using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maxwell.Agents.Workflows;

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowRunStatus>))]
public enum WorkflowRunStatus
{
    Running,
    Succeeded,

    /// <summary>A step failed; the run stopped there and can be resumed.</summary>
    Failed,

    /// <summary>Stopped by the user (Ctrl+C); can be resumed.</summary>
    Canceled,
}

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowStepStatus>))]
public enum WorkflowStepStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,

    /// <summary>Its <c>when:</c> didn't match (or the step it depends on was skipped).</summary>
    Skipped,
}

/// <summary>
/// One execution of a workflow, saved after every change to
/// <c>~/.maxwell/projects/{ProjectId}/workflow-runs/{RunId}.json</c>, so <c>workflow resume</c> knows
/// which steps are already done and <c>workflow show</c> can tell what happened.
/// </summary>
public sealed class WorkflowRun
{
    public string RunId { get; set; } = string.Empty;
    public string Workflow { get; set; } = string.Empty;
    public string WorkflowPath { get; set; } = string.Empty;

    /// <summary>SHA-256 of the workflow file the last time this run started or resumed.</summary>
    public string WorkflowSha256 { get; set; } = string.Empty;

    public Dictionary<string, string> Inputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public WorkflowRunStatus Status { get; set; } = WorkflowRunStatus.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>How many times it was resumed.</summary>
    public int Resumes { get; set; }

    public List<WorkflowStepRun> Steps { get; set; } = [];
    public WorkflowFailure? Failure { get; set; }

    public WorkflowStepRun? Step(string id) => Steps.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
}

public sealed class WorkflowStepRun
{
    public string Id { get; set; } = string.Empty;

    /// <summary>"agent Redactor", "library clean.py", "run: ..." - as the step was when it ran.</summary>
    public string Summary { get; set; } = string.Empty;

    public WorkflowStepStatus Status { get; set; } = WorkflowStepStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>What later steps get as <c>{{steps.id.result}}</c>: the agent's complete_task result, or the command's output.</summary>
    public string? Result { get; set; }

    /// <summary>Why the last attempt failed.</summary>
    public string? Error { get; set; }

    /// <summary>The decision it ended with, when it declares outcomes: <c>{{steps.id.outcome}}</c>.</summary>
    public string? Outcome { get; set; }

    /// <summary>For a skipped step: why ("analyze = low").</summary>
    public string? SkipReason { get; set; }

    /// <summary>Agent steps: the task on the board and the session that worked it.</summary>
    public string? TaskId { get; set; }
    public string? SessionId { get; set; }
}

public sealed class WorkflowFailure
{
    public string StepId { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;

    /// <summary>What the on_failure.diagnose agent concluded (null when there's no diagnose agent).</summary>
    public string? Diagnosis { get; set; }
    public string? DiagnosisTaskId { get; set; }
    public string? DiagnosisSessionId { get; set; }

    /// <summary>The Markdown report written next to the run file.</summary>
    public string? ReportPath { get; set; }

    /// <summary>"sent", or why on_failure.notify didn't work; null when there's no notify.</summary>
    public string? Notification { get; set; }
}

/// <summary>Reads and writes the run files.</summary>
public sealed class WorkflowRunStore(string directory)
{
    private static readonly JsonSerializerOptions Json = new(MaxwellJson.Options);

    public string Directory { get; } = directory;

    public string GetRunFile(string runId) => Path.Combine(Directory, $"{runId}.json");
    public string GetReportFile(string runId) => Path.Combine(Directory, $"{runId}-failure.md");

    public static string NewRunId(DateTimeOffset now) => $"wf-{now.ToLocalTime():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    public void Save(WorkflowRun run)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var file = GetRunFile(run.RunId);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(run, Json));
        File.Move(temp, file, overwrite: true);
    }

    public WorkflowRun? Load(string runId)
    {
        // Ids come from models and command lines: only wf-<letters, digits, '-'> is a run, never a path.
        runId = runId.Trim();
        if (!runId.StartsWith("wf-", StringComparison.Ordinal) || !runId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            return null;
        }

        var file = GetRunFile(runId);
        return File.Exists(file) ? JsonSerializer.Deserialize<WorkflowRun>(File.ReadAllText(file), Json) : null;
    }

    /// <summary>All runs, newest first.</summary>
    public IReadOnlyList<WorkflowRun> List()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        List<WorkflowRun> runs = [];
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "wf-*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<WorkflowRun>(File.ReadAllText(file), Json) is { } run)
                {
                    runs.Add(run);
                }
            }
            catch (JsonException)
            {
                // A damaged run file shouldn't hide the others.
            }
        }

        return runs.OrderByDescending(r => r.StartedAt).ToList();
    }
}
