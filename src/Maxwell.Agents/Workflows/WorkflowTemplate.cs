using System.Text.RegularExpressions;

namespace Maxwell.Agents.Workflows;

/// <summary>
/// <c>{{inputs.name}}</c>, <c>{{steps.id.result}}</c>, <c>{{run.id}}</c>, <c>{{failure.report}}</c>...
/// in a workflow's texts. A reference that can't be resolved is an error, never an empty string:
/// a typo should stop the workflow before step 1 (see <see cref="WorkflowValidator"/>), not quietly
/// hand an agent a task with a hole in it.
///
/// In <c>run:</c> commands the values are not pasted into the command line: each one becomes a shell
/// variable (<c>"${MAXWELL_VALUE_1}"</c>), so an agent's result or a file name with spaces, quotes or
/// <c>$(...)</c> in it is passed as data and can't change the command.
/// </summary>
public static partial class WorkflowTemplate
{
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.\-]+)\s*\}\}")]
    private static partial Regex ReferencePattern();

    /// <summary>The references in a text, e.g. ["inputs.file", "steps.clean.result"].</summary>
    public static IEnumerable<string> References(string? template) =>
        template is null ? [] : ReferencePattern().Matches(template).Select(m => m.Groups[1].Value);

    /// <summary>Replaces each reference with its value.</summary>
    /// <exception cref="WorkflowTemplateException">A reference has no value.</exception>
    public static string Render(string template, Func<string, string?> resolve) =>
        ReferencePattern().Replace(template, match => Resolve(match.Groups[1].Value, resolve));

    /// <summary>
    /// For bash: each reference becomes <c>"${MAXWELL_VALUE_n}"</c> and its value goes in the returned
    /// environment. Inside double quotes this still works (<c>"a "${X}" b"</c> is one word in bash).
    /// </summary>
    public static (string Command, IReadOnlyDictionary<string, string> Environment) RenderForShell(string template, Func<string, string?> resolve)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);

        var command = ReferencePattern().Replace(template, match =>
        {
            var reference = match.Groups[1].Value;
            if (!names.TryGetValue(reference, out var name))
            {
                name = $"MAXWELL_VALUE_{names.Count + 1}";
                names[reference] = name;
                variables[name] = Resolve(reference, resolve);
            }

            return $"\"${{{name}}}\"";
        });

        return (command, variables);
    }

    private static string Resolve(string reference, Func<string, string?> resolve) =>
        resolve(reference) ?? throw new WorkflowTemplateException($"{{{{{reference}}}}} has no value");
}

public sealed class WorkflowTemplateException(string message) : Exception(message);
