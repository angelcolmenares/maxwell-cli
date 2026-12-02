using System.Text.RegularExpressions;

namespace Maxwell.Agents.Workflows;

/// <summary>
/// <c>{{inputs.name}}</c>, <c>{{steps.id.result}}</c>, <c>{{run.id}}</c>, <c>{{failure.report}}</c>...
/// in a workflow's texts. A reference that can't be resolved is an error, never an empty string:
/// a typo should stop the workflow before step 1 (see <see cref="WorkflowValidator"/>), not quietly
/// hand an agent a task with a hole in it.
///
/// In <c>run:</c> commands the values are not pasted into the command line: each one becomes a shell
/// variable, so an agent's result or a file name with spaces, quotes or <c>$(...)</c> in it is passed
/// as data and can't change the command. How the variable is written depends on where the reference
/// sits (see <see cref="RenderForShell"/>), so quoting it or not are both right.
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
    /// For bash: each reference becomes a variable (<c>MAXWELL_VALUE_n</c>, its value in the returned
    /// environment), written so that it is exactly one word, the value, wherever it sits:
    /// <list type="bullet">
    ///   <item>unquoted, or inside <c>$(...)</c> / backticks: <c>"${V}"</c>;</item>
    ///   <item>inside "double quotes": <c>${V}</c> - the author's quotes already protect it (writing
    ///   <c>"${V}"</c> there would <i>close</i> them and leave the value unquoted, split at spaces);</item>
    ///   <item>inside 'single quotes': <c>'"${V}"'</c> - close, the value, reopen (bash expands nothing
    ///   between single quotes); likewise <c>'"${V}"$'</c> inside <c>$'...'</c>;</item>
    ///   <item>in a heredoc body: <c>${V}</c> - bodies aren't split, and quotes there would be literal.</item>
    /// </list>
    /// </summary>
    /// <exception cref="WorkflowTemplateException">A reference has no value, or sits where bash can't
    /// expand anything (a heredoc with a quoted delimiter - <see cref="UnexpandableReferences"/>).</exception>
    public static (string Command, IReadOnlyDictionary<string, string> Environment) RenderForShell(string template, Func<string, string?> resolve)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var command = new System.Text.StringBuilder();
        var position = 0;

        foreach (var (match, context) in ShellReferences.Locate(template, ReferencePattern()))
        {
            command.Append(template, position, match.Index - position);
            position = match.Index + match.Length;

            var reference = match.Groups[1].Value;
            if (context == ShellContext.QuotedHeredoc)
            {
                throw new WorkflowTemplateException(QuotedHeredocProblem(reference));
            }

            if (!names.TryGetValue(reference, out var name))
            {
                name = $"MAXWELL_VALUE_{names.Count + 1}";
                names[reference] = name;
                variables[name] = Resolve(reference, resolve);
            }

            command.Append(context switch
            {
                ShellContext.DoubleQuoted or ShellContext.Heredoc => $"${{{name}}}",
                ShellContext.SingleQuoted => $"'\"${{{name}}}\"'",
                ShellContext.AnsiCQuoted => $"'\"${{{name}}}\"$'",
                _ => $"\"${{{name}}}\"",
            });
        }

        command.Append(template, position, template.Length - position);
        return (command.ToString(), variables);
    }

    /// <summary>
    /// References a command can't receive: those in a heredoc whose delimiter is quoted (<c>&lt;&lt;'EOF'</c>),
    /// where bash expands nothing. <see cref="WorkflowValidator"/> reports them before step 1.
    /// </summary>
    public static IEnumerable<string> UnexpandableReferences(string? template) =>
        template is null
            ? []
            : ShellReferences.Locate(template, ReferencePattern())
                .Where(r => r.Context == ShellContext.QuotedHeredoc)
                .Select(r => r.Match.Groups[1].Value);

    internal static string QuotedHeredocProblem(string reference) =>
        $"{{{{{reference}}}}} is in a heredoc with a quoted delimiter (<<'EOF'), where bash expands nothing - " +
        "use an unquoted delimiter (<<EOF) there";

    private static string Resolve(string reference, Func<string, string?> resolve) =>
        resolve(reference) ?? throw new WorkflowTemplateException($"{{{{{reference}}}}} has no value");
}

public sealed class WorkflowTemplateException(string message) : Exception(message);
