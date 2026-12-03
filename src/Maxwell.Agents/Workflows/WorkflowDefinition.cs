namespace Maxwell.Agents.Workflows;

public enum WorkflowScope
{
    /// <summary><c>~/.maxwell/workflows/</c>: the user's own, run without approval.</summary>
    Home,

    /// <summary><c>{WorkingDirectory}/.maxwell/workflows/</c>: approved once per version, like project libraries.</summary>
    Project,
}

public enum WorkflowStepKind
{
    /// <summary>An agent does the step, as a task it must finish with complete_task / fail_task.</summary>
    Agent,

    /// <summary>A library script; success is exit code 0.</summary>
    Library,

    /// <summary>A shell command (bash); success is exit code 0.</summary>
    Run,
}

/// <summary>
/// A workflow: steps run in order by Maxwell (not by a model), stopping at the first failure.
/// Parsed from <c>.maxwell/workflows/{name}.yaml</c> by <see cref="WorkflowParser"/>.
/// </summary>
public sealed class WorkflowDefinition
{
    /// <summary>The file name without extension: what <c>maxwell-cli workflow run &lt;name&gt;</c> takes.</summary>
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;
    public required string FullPath { get; init; }
    public required WorkflowScope Scope { get; init; }
    public IReadOnlyList<WorkflowInput> Inputs { get; init; } = [];
    public IReadOnlyList<WorkflowStep> Steps { get; init; } = [];

    /// <summary>Allow rules (permissions.json syntax) for bash/write/edit during this workflow's agent steps.</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    public WorkflowFailurePolicy? OnFailure { get; init; }
}

/// <param name="Name">Referenced as <c>{{inputs.name}}</c>.</param>
/// <param name="Default">Null means the input is required.</param>
public sealed record WorkflowInput(string Name, string? Description, string? Default)
{
    public bool Required => Default is null;
}

public sealed class WorkflowStep
{
    public required string Id { get; init; }
    public required WorkflowStepKind Kind { get; init; }

    /// <summary>Agent steps: the agent's name, and the task text (a template).</summary>
    public string? Agent { get; init; }
    public string? Task { get; init; }

    /// <summary>Library steps: the library's file name, and its arguments (templates, one argv entry each).</summary>
    public string? Library { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Run steps: the bash command (a template; values are passed as shell variables, see <see cref="WorkflowTemplate"/>).</summary>
    public string? Run { get; init; }

    /// <summary>Extra attempts after a failure (0 = none).</summary>
    public int Retries { get; init; }

    /// <summary>Library and run steps only; agent steps are bounded by the model calls themselves.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>
    /// The decision this step ends with (empty: none). An agent gives one with complete_task; a library
    /// or command prints one as its last line. Later steps branch on it with <see cref="When"/>.
    /// </summary>
    public IReadOnlyList<WorkflowOutcome> Outcomes { get; init; } = [];

    /// <summary>Run this step only if an earlier step's outcome matches; otherwise it's skipped.</summary>
    public WorkflowCondition? When { get; init; }

    /// <summary>Agent steps: a skill of that agent, loaded into the task (the agent applies it).</summary>
    public string? Skill { get; init; }

    /// <summary>One line for displays: "agent Redactor", "library clean.py", "run: test -s …".</summary>
    public string Summary => Kind switch
    {
        WorkflowStepKind.Agent => Skill is null ? $"agent {Agent}" : $"agent {Agent}, skill {Skill}",
        WorkflowStepKind.Library => $"library {Library}",
        _ => $"run: {Run!.ReplaceLineEndings(" ").Trim()}",
    };
}

/// <param name="Name">What the step decides, e.g. "alto"; compared case-insensitively.</param>
/// <param name="Criterion">When to choose it (shown to the agent), if given.</param>
public sealed record WorkflowOutcome(string Name, string? Criterion);

/// <summary><c>when: analyze is high</c> / <c>is high, medium</c> / <c>is not low</c>.</summary>
public sealed record WorkflowCondition(string StepId, bool Negated, IReadOnlyList<string> Values)
{
    public bool IsMetBy(string? outcome) =>
        outcome is not null && Values.Contains(outcome, StringComparer.OrdinalIgnoreCase) != Negated;

    public override string ToString() => $"{StepId} is {(Negated ? "not " : string.Empty)}{string.Join(", ", Values)}";
}

/// <summary>What happens after a step fails (beyond stopping, the report and the console message).</summary>
/// <param name="Diagnose">An agent that investigates the failure without changing anything.</param>
/// <param name="Notify">A library or command that sends the alert.</param>
public sealed record WorkflowFailurePolicy(string? Diagnose, WorkflowNotify? Notify);

/// <summary>Either a library with arguments, or a bash command. Templates may use <c>{{failure.*}}</c>.</summary>
public sealed record WorkflowNotify(string? Library, IReadOnlyList<string> Args, string? Run, int? TimeoutSeconds);

/// <summary>A workflow file that couldn't be loaded, and why.</summary>
public sealed record WorkflowProblem(string FullPath, string Reason);

/// <summary>A step's 1-based position in its workflow, for "[2/4]" displays (also right when a resume skips steps).</summary>
public static class WorkflowStepPosition
{
    public static int Of(IReadOnlyList<WorkflowStep> steps, WorkflowStep step)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (ReferenceEquals(steps[i], step) || string.Equals(steps[i].Id, step.Id, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }
        }

        return 0;
    }
}
