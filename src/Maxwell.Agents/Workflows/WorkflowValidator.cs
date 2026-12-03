using Maxwell.Agents.Libraries;
using Maxwell.Agents.Permissions;

namespace Maxwell.Agents.Workflows;

/// <summary>
/// Everything that can be checked before step 1, so a run doesn't stop halfway through because of a
/// typo: the agents and libraries exist, project libraries are approved, permission rules parse, and
/// every <c>{{...}}</c> refers to something that will have a value when that text is used:
///
/// <list type="bullet">
///   <item>steps: <c>inputs.&lt;declared&gt;</c>, <c>steps.&lt;earlier step&gt;.result</c>, <c>run.id</c>, <c>workflow.name</c>;</item>
///   <item>on_failure.notify: the same minus steps, plus <c>failure.step</c>, <c>failure.error</c>,
///   <c>failure.diagnosis</c>, <c>failure.report</c>.</item>
/// </list>
/// </summary>
public static class WorkflowValidator
{
    public static readonly string[] FailureReferences = ["failure.step", "failure.error", "failure.diagnosis", "failure.report"];

    public static IReadOnlyList<string> Validate(
        WorkflowDefinition workflow,
        IReadOnlyCollection<string> agentNames,
        LibraryCatalog libraries,
        LibraryTrustStore libraryTrust)
    {
        var errors = new List<string>();
        var agents = new HashSet<string>(agentNames, StringComparer.OrdinalIgnoreCase);
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "run.id", "workflow.name" };
        foreach (var input in workflow.Inputs)
        {
            available.Add($"inputs.{input.Name}");
        }

        foreach (var step in workflow.Steps)
        {
            var label = $"step '{step.Id}'";
            switch (step.Kind)
            {
                case WorkflowStepKind.Agent when !agents.Contains(step.Agent!):
                    errors.Add($"{label}: no agent named '{step.Agent}' in agents.json");
                    break;

                case WorkflowStepKind.Library:
                    CheckLibrary(step.Library!, label, libraries, libraryTrust, errors);
                    break;
            }

            IReadOnlyList<string> texts = step.Kind switch
            {
                WorkflowStepKind.Agent => [step.Task ?? string.Empty],
                WorkflowStepKind.Library => step.Args,
                _ => [step.Run ?? string.Empty],
            };
            CheckReferences(texts, label, available, workflow, errors);
            if (step.Kind == WorkflowStepKind.Run)
            {
                CheckShellReferences(step.Run ?? string.Empty, label, errors);
            }

            available.Add($"steps.{step.Id}.result");
        }

        foreach (var rule in workflow.Permissions)
        {
            if (PermissionRule.TryParse(rule) is null)
            {
                errors.Add($"permissions: '{rule}' isn't a rule (e.g. \"write(C:/data/**)\" or \"bash(npm test*)\")");
            }
        }

        if (workflow.OnFailure is { } failure)
        {
            if (failure.Diagnose is { } diagnose && !agents.Contains(diagnose))
            {
                errors.Add($"on_failure.diagnose: no agent named '{diagnose}' in agents.json");
            }

            if (failure.Notify is { } notify)
            {
                if (notify.Library is not null)
                {
                    CheckLibrary(notify.Library, "on_failure.notify", libraries, libraryTrust, errors);
                }

                var notifyAvailable = new HashSet<string>(available.Where(r => !r.StartsWith("steps.", StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
                notifyAvailable.UnionWith(FailureReferences);
                if (notify.Library is not null)
                {
                    CheckReferences(notify.Args, "on_failure.notify", notifyAvailable, workflow, errors);
                }
                else
                {
                    CheckReferences([notify.Run ?? string.Empty], "on_failure.notify", notifyAvailable, workflow, errors);
                    CheckShellReferences(notify.Run ?? string.Empty, "on_failure.notify", errors);
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// Merges the inputs given on the command line with the defaults: every required input must be
    /// given, and only declared inputs may be.
    /// </summary>
    public static (IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Errors) ResolveInputs(
        WorkflowDefinition workflow, IReadOnlyDictionary<string, string> given)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        foreach (var name in given.Keys.Where(k => workflow.Inputs.All(i => !string.Equals(i.Name, k, StringComparison.OrdinalIgnoreCase))))
        {
            errors.Add(workflow.Inputs.Count == 0
                ? $"'{name}' isn't an input: this workflow takes none"
                : $"'{name}' isn't an input of this workflow ({string.Join(", ", workflow.Inputs.Select(i => i.Name))})");
        }

        foreach (var input in workflow.Inputs)
        {
            var match = given.FirstOrDefault(g => string.Equals(g.Key, input.Name, StringComparison.OrdinalIgnoreCase));
            if (match.Key is not null)
            {
                values[input.Name] = match.Value;
            }
            else if (input.Default is not null)
            {
                values[input.Name] = input.Default;
            }
            else
            {
                errors.Add($"missing input '{input.Name}'{(input.Description is { Length: > 0 } d ? $" ({d})" : string.Empty)}: add -i {input.Name}=<value>");
            }
        }

        return (values, errors);
    }

    private static void CheckLibrary(string name, string label, LibraryCatalog libraries, LibraryTrustStore trust, List<string> errors)
    {
        var library = libraries.Find(name, out var problem);
        if (library is null)
        {
            errors.Add($"{label}: {problem}");
            return;
        }

        if (library.Scope == LibraryScope.Project &&
            trust.GetStatus(library.FullPath, LibraryTrustStore.HashFile(library.FullPath)) != LibraryTrustStore.Status.Trusted)
        {
            errors.Add($"{label}: the project library '{library.Name}' isn't approved (this version) - run `maxwell-cli libraries trust {library.Name}`");
        }
    }

    private static void CheckReferences(IReadOnlyList<string> texts, string label, HashSet<string> available, WorkflowDefinition workflow, List<string> errors)
    {
        foreach (var reference in texts.SelectMany(WorkflowTemplate.References).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (available.Contains(reference))
            {
                continue;
            }

            var hint = reference.Split('.') switch
            {
                ["inputs", var name] => $"there is no input '{name}'",
                ["steps", var id, "result"] when workflow.Steps.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
                    => label.StartsWith("on_failure", StringComparison.Ordinal)
                        ? "a step's result isn't available when notifying"
                        : $"step '{id}' doesn't run before this one",
                ["steps", var id, "result"] => $"there is no step '{id}'",
                ["steps", ..] => "use {{steps.<id>.result}}",
                ["failure", ..] => "failure.* is only for on_failure.notify",
                _ => "unknown name",
            };
            errors.Add($"{label}: {{{{{reference}}}}} - {hint}");
        }
    }

    /// <summary>
    /// A reference in a <c>run:</c> command is written to fit where it sits (quoted or not - see
    /// <see cref="WorkflowTemplate.RenderForShell"/>); the one place it can't work is a heredoc with a
    /// quoted delimiter, where bash expands nothing.
    /// </summary>
    private static void CheckShellReferences(string command, string label, List<string> errors)
    {
        foreach (var reference in WorkflowTemplate.UnexpandableReferences(command).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"{label}: {WorkflowTemplate.QuotedHeredocProblem(reference)}");
        }
    }
}
