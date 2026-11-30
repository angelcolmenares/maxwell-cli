using System.Text;
using System.Text.RegularExpressions;

namespace Maxwell.Agents.Permissions;

/// <summary>
/// One allow/deny rule: <c>tool</c> or <c>tool(pattern)</c>, e.g. <c>bash(git status*)</c>,
/// <c>bash(dotnet test*)</c>, <c>edit(src/**)</c>, <c>write(*.md)</c>, <c>bash</c> (every command).
///
/// For <c>bash</c> the pattern is matched against each simple command of the command line
/// (<c>*</c> = anything). For <c>write</c>/<c>edit</c> it is matched against the file path relative to
/// the project (with <c>/</c> separators; absolute for files outside it): <c>*</c> stays within one
/// folder, <c>**</c> crosses folders.
/// </summary>
public sealed class PermissionRule
{
    private readonly Regex? _pattern;

    public string Tool { get; }

    /// <summary>The rule as written.</summary>
    public string Text { get; }

    private PermissionRule(string text, string tool, Regex? pattern)
    {
        Text = text;
        Tool = tool;
        _pattern = pattern;
    }

    public static PermissionRule? TryParse(string text)
    {
        text = text.Trim();
        var open = text.IndexOf('(');
        if (open < 0)
        {
            return text.Length > 0 && text.All(c => char.IsLetterOrDigit(c) || c is '_' or '-')
                ? new PermissionRule(text, text, null)
                : null;
        }

        if (!text.EndsWith(')') || open == 0)
        {
            return null;
        }

        var tool = text[..open].Trim();
        var pattern = text[(open + 1)..^1];
        var isPath = !tool.Equals("bash", StringComparison.OrdinalIgnoreCase);
        return new PermissionRule(text, tool, GlobToRegex(pattern, isPath));
    }

    public bool Matches(string tool, string subject) =>
        Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) && (_pattern is null || _pattern.IsMatch(subject));

    private static Regex GlobToRegex(string glob, bool isPath)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                // "**/" also matches no folder at all: src/**/x.cs matches src/x.cs.
                var slash = i + 2 < glob.Length && glob[i + 2] == '/';
                regex.Append(slash ? "(.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*')
            {
                regex.Append(isPath ? "[^/]*" : ".*");
            }
            else if (c == '?')
            {
                regex.Append(isPath ? "[^/]" : ".");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        regex.Append('$');
        var options = RegexOptions.CultureInvariant | RegexOptions.Singleline;
        if (isPath && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
        {
            options |= RegexOptions.IgnoreCase; // case-insensitive file systems
        }

        return new Regex(regex.ToString(), options);
    }

    public override string ToString() => Text;
}
