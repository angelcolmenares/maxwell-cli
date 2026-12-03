using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Maxwell.Agents.Workflows;

/// <summary>
/// Reads a workflow file. The shape:
///
/// <code>
/// description: Clean the quarter's Excel, chart it, write the report
/// inputs:
///   file: { description: The quarter's workbook }      # no default: required
///   out:  { default: C:/data/report.md }
/// permissions: ["write(C:/data/**)"]                  # allow rules (permissions.json syntax) for the agent steps
/// steps:
///   - id: clean
///     library: clean-sales.py
///     args: ["{{inputs.file}}", "C:/data/clean.csv"]
///   - id: charts
///     agent: ChartMaker
///     task: Chart @C:/data/clean.csv into C:/data/charts/
///     retries: 1
///   - id: check
///     run: test -s {{inputs.out}}
///     timeout_seconds: 30
/// on_failure:
///   diagnose: Supervisor
///   notify: { library: notify-teams.ps1, args: ["{{failure.report}}"] }
/// </code>
///
/// Only the structure is checked here (keys, one kind per step, unique ids). Whether the agents and
/// libraries exist and the templates resolve is <see cref="WorkflowValidator"/>'s job, since that
/// depends on the rest of the configuration.
/// </summary>
public static partial class WorkflowParser
{
    public static readonly string[] Extensions = [".yaml", ".yml"];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^\s*([A-Za-z0-9][A-Za-z0-9_-]*)\s+is\s+(not\s+)?(.+?)\s*$")]
    private static partial Regex WhenPattern();

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    public static bool IsWorkflowFile(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static (WorkflowDefinition? Workflow, string? Problem) Parse(string fullPath, string yaml, WorkflowScope scope)
    {
        WorkflowFile? file;
        try
        {
            file = Deserializer.Deserialize<WorkflowFile?>(yaml);
        }
        catch (YamlException ex)
        {
            return (null, Describe(ex));
        }

        if (file is null)
        {
            return (null, "the file is empty");
        }

        var errors = new List<string>();

        List<WorkflowInput> inputs = [];
        foreach (var (name, input) in file.Inputs ?? [])
        {
            if (!IdPattern().IsMatch(name))
            {
                errors.Add($"input '{name}': use letters, digits, '-' and '_'");
            }

            inputs.Add(new WorkflowInput(name, input?.Description, input?.Default));
        }

        List<WorkflowStep> steps = [];
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var step in file.Steps ?? [])
        {
            position++;
            var label = string.IsNullOrWhiteSpace(step?.Id) ? $"step {position}" : $"step '{step.Id}'";
            if (step is null)
            {
                errors.Add($"{label} is empty");
                continue;
            }

            if (string.IsNullOrWhiteSpace(step.Id))
            {
                errors.Add($"{label} has no id");
                continue;
            }

            if (!IdPattern().IsMatch(step.Id))
            {
                errors.Add($"{label}: the id may only use letters, digits, '-' and '_'");
            }

            if (!ids.Add(step.Id))
            {
                errors.Add($"{label}: the id is used twice");
            }

            var kinds = new[] { step.Agent, step.Library, step.Run }.Count(v => !string.IsNullOrWhiteSpace(v));
            if (kinds != 1)
            {
                errors.Add($"{label}: give exactly one of agent, library or run");
                continue;
            }

            var kind = !string.IsNullOrWhiteSpace(step.Agent) ? WorkflowStepKind.Agent
                : !string.IsNullOrWhiteSpace(step.Library) ? WorkflowStepKind.Library
                : WorkflowStepKind.Run;

            if (kind == WorkflowStepKind.Agent && string.IsNullOrWhiteSpace(step.Task))
            {
                errors.Add($"{label}: an agent step needs a task");
            }

            if (kind != WorkflowStepKind.Agent && step.Task is not null)
            {
                errors.Add($"{label}: task is only for agent steps");
            }

            if (kind != WorkflowStepKind.Library && step.Args is not null)
            {
                errors.Add($"{label}: args is only for library steps");
            }

            if (kind == WorkflowStepKind.Agent && step.TimeoutSeconds is not null)
            {
                errors.Add($"{label}: timeout_seconds is for library and run steps");
            }

            if (step.Retries is < 0 or > 5)
            {
                errors.Add($"{label}: retries must be between 0 and 5");
            }

            if (step.TimeoutSeconds is <= 0)
            {
                errors.Add($"{label}: timeout_seconds must be positive");
            }

            if (step.Skill is not null && kind != WorkflowStepKind.Agent)
            {
                errors.Add($"{label}: skill is only for agent steps (a skill is instructions an agent applies)");
            }

            var outcomes = ParseOutcomes(step.Outcomes, label, errors);
            var when = ParseWhen(step.When, label, errors);

            steps.Add(new WorkflowStep
            {
                Id = step.Id,
                Kind = kind,
                Agent = step.Agent?.Trim(),
                Task = step.Task,
                Library = step.Library?.Trim(),
                Args = step.Args ?? [],
                Run = step.Run,
                Retries = step.Retries ?? 0,
                TimeoutSeconds = step.TimeoutSeconds,
                Outcomes = outcomes,
                When = when,
                Skill = string.IsNullOrWhiteSpace(step.Skill) ? null : step.Skill.Trim(),
            });
        }

        if (steps.Count == 0 && errors.Count == 0)
        {
            errors.Add("there are no steps");
        }

        WorkflowFailurePolicy? onFailure = null;
        if (file.OnFailure is { } failure)
        {
            WorkflowNotify? notify = null;
            if (failure.Notify is { } n)
            {
                if (string.IsNullOrWhiteSpace(n.Library) == string.IsNullOrWhiteSpace(n.Run))
                {
                    errors.Add("on_failure.notify: give exactly one of library or run");
                }
                else if (n.Run is not null && n.Args is not null)
                {
                    errors.Add("on_failure.notify: args is only for a library");
                }

                notify = new WorkflowNotify(n.Library?.Trim(), n.Args ?? [], n.Run, n.TimeoutSeconds);
            }

            onFailure = new WorkflowFailurePolicy(string.IsNullOrWhiteSpace(failure.Diagnose) ? null : failure.Diagnose.Trim(), notify);
        }

        if (errors.Count > 0)
        {
            return (null, string.Join("; ", errors));
        }

        return (new WorkflowDefinition
        {
            Name = Path.GetFileNameWithoutExtension(fullPath),
            Description = file.Description?.Trim() ?? string.Empty,
            FullPath = fullPath,
            Scope = scope,
            Inputs = inputs,
            Steps = steps,
            Permissions = file.Permissions ?? [],
            OnFailure = onFailure,
        }, null);
    }

    /// <summary>
    /// <c>outcomes: [high, medium, low]</c>, or with criteria:
    /// <c>outcomes: { high: "a serious accident before", low: "nothing relevant" }</c>.
    /// </summary>
    private static List<WorkflowOutcome> ParseOutcomes(object? value, string label, List<string> errors)
    {
        List<WorkflowOutcome> outcomes = value switch
        {
            null => [],
            IEnumerable<object?> list when value is not IDictionary<object, object?> =>
                list.Select(item => new WorkflowOutcome(item?.ToString()?.Trim() ?? string.Empty, null)).ToList(),
            IDictionary<object, object?> map =>
                map.Select(pair => new WorkflowOutcome(pair.Key.ToString()?.Trim() ?? string.Empty,
                    pair.Value?.ToString()?.Trim() is { Length: > 0 } criterion ? criterion : null)).ToList(),
            _ => [],
        };

        if (value is not null and not IEnumerable<object?> and not IDictionary<object, object?>)
        {
            errors.Add($"{label}: outcomes is a list ([high, low]) or a map of outcome → when to choose it");
            return [];
        }

        if (value is not null && outcomes.Count < 2)
        {
            errors.Add($"{label}: outcomes needs at least two choices");
        }

        foreach (var outcome in outcomes.Where(o => !IdPattern().IsMatch(o.Name)))
        {
            errors.Add($"{label}: outcome '{outcome.Name}' - use letters, digits, '-' and '_' (one word)");
        }

        foreach (var duplicate in outcomes.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            errors.Add($"{label}: outcome '{duplicate.Key}' is listed twice");
        }

        return outcomes;
    }

    /// <summary><c>when: analyze is high</c>, <c>analyze is high, medium</c>, <c>analyze is not low</c>.</summary>
    private static WorkflowCondition? ParseWhen(string? value, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = WhenPattern().Match(value);
        var values = match.Success
            ? match.Groups[3].Value.Split(',').Select(v => v.Trim()).ToList()
            : [];
        if (!match.Success || values.Any(v => v.Length == 0))
        {
            errors.Add($"{label}: when must read \"<step> is <outcome>\" (or \"is a, b\", \"is not c\"), not \"{value.Trim()}\"");
            return null;
        }

        return new WorkflowCondition(match.Groups[1].Value, match.Groups[2].Success, values);
    }

    /// <summary>"line 7: unknown key 'agnet'" rather than YamlDotNet's type names.</summary>
    private static string Describe(YamlException ex)
    {
        var message = (ex.InnerException ?? ex).Message;
        var unknown = Regex.Match(message, "Property '([^']+)' not found on type");
        if (unknown.Success)
        {
            message = $"unknown key '{unknown.Groups[1].Value}'";
        }
        else
        {
            // YamlDotNet prefixes "(Line: 3, Col: 5, Idx: 20) - (Line: ...): " - we say the line ourselves.
            message = Regex.Replace(message, @"^\(Line:[^)]*\)\s*-\s*\(Line:[^)]*\):\s*", string.Empty);
        }

        // The classic YAML trap: an unquoted value with ": " or starting with "{{" ({{x}} reads as a mapping).
        var hint = message.Contains("mapping", StringComparison.OrdinalIgnoreCase) || message.Contains("scalar", StringComparison.OrdinalIgnoreCase)
            ? " (a value with ': ' in it, or starting with '{{', needs quotes - or write it as a block: `run: |` and the command on the next lines)"
            : string.Empty;
        return $"line {ex.Start.Line}: {message}{hint}";
    }

    // The file's shape, for YamlDotNet (snake_case keys). Unknown keys are errors, so typos surface.
    private sealed class WorkflowFile
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public Dictionary<string, InputFile?>? Inputs { get; set; }
        public List<string>? Permissions { get; set; }
        public List<StepFile?>? Steps { get; set; }
        public FailureFile? OnFailure { get; set; }
    }

    private sealed class InputFile
    {
        public string? Description { get; set; }
        public string? Default { get; set; }
    }

    private sealed class StepFile
    {
        public string? Id { get; set; }
        public string? Agent { get; set; }
        public string? Task { get; set; }
        public string? Library { get; set; }
        public List<string>? Args { get; set; }
        public string? Run { get; set; }
        public int? Retries { get; set; }
        public int? TimeoutSeconds { get; set; }
        public object? Outcomes { get; set; }
        public string? When { get; set; }
        public string? Skill { get; set; }
    }

    private sealed class FailureFile
    {
        public string? Diagnose { get; set; }
        public NotifyFile? Notify { get; set; }
    }

    private sealed class NotifyFile
    {
        public string? Library { get; set; }
        public List<string>? Args { get; set; }
        public string? Run { get; set; }
        public int? TimeoutSeconds { get; set; }
    }
}
