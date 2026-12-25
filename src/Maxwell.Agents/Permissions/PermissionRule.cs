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
///
/// A bash rule can also say where: <c>bash(npm test*) in C:/code/other/**</c>, <c>bash in tools/**</c>.
/// Then it matches only commands that run in a matching folder (see <see cref="ShellCommand.Directories"/>):
/// the folder is an absolute path, or relative to the project, with the same <c>*</c>/<c>**</c> wildcards.
/// It limits where a command runs, not what it touches.
/// </summary>
public sealed class PermissionRule
{
    private readonly Regex? _pattern;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> _folders = new(StringComparer.Ordinal);

    public string Tool { get; }

    /// <summary>The rule as written.</summary>
    public string Text { get; }

    /// <summary>For <c>bash(...) in &lt;folder&gt;</c>: the folder pattern, as written.</summary>
    public string? Folder { get; }

    private PermissionRule(string text, string tool, Regex? pattern, string? folder = null)
    {
        Text = text;
        Tool = tool;
        _pattern = pattern;
        Folder = folder;
    }

    public static PermissionRule? TryParse(string text)
    {
        text = text.Trim();

        // "<rule> in <folder>" - the last ") in ", or "bash in <folder>"; only bash rules take a folder.
        var scoped = text.LastIndexOf(") in ", StringComparison.Ordinal) is var at and >= 0
            ? (Rule: text[..(at + 1)], Folder: text[(at + 5)..].Trim())
            : text.IndexOf(" in ", StringComparison.Ordinal) is var bare and > 0 && !text.Contains('(')
                ? (Rule: text[..bare], Folder: text[(bare + 4)..].Trim())
                : (Rule: text, Folder: (string?)null);
        if (scoped.Folder is not null)
        {
            if (scoped.Folder.Length == 0 || scoped.Folder.Contains(" in ", StringComparison.Ordinal) ||
                TryParse(scoped.Rule) is not { Folder: null } inner ||
                !inner.Tool.Equals("bash", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new PermissionRule(text, inner.Tool, inner._pattern, scoped.Folder.Trim('"', '\''));
        }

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

    /// <summary>For rules without a folder (a rule with one never matches here: it needs to know where).</summary>
    public bool Matches(string tool, string subject) =>
        Folder is null && Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) && (_pattern is null || _pattern.IsMatch(subject));

    /// <summary>
    /// For a bash command running in <paramref name="directory"/> (normalized, see <see cref="PermissionPaths"/>;
    /// null when it can't be known - then only rules without a folder match).
    /// </summary>
    public bool Matches(string tool, string subject, string? directory, string workingRoot)
    {
        if (!Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) || (_pattern is not null && !_pattern.IsMatch(subject)))
        {
            return false;
        }

        if (Folder is null)
        {
            return true;
        }

        if (directory is null)
        {
            return false;
        }

        var root = workingRoot.Replace('\\', '/');
        var folder = _folders.GetOrAdd(root, r =>
            GlobToRegex(PermissionPaths.Normalize(Folder, PermissionPaths.Normalize(r, null) ?? r) ?? Folder, isPath: true));

        // "C:/code/other/**" also covers C:/code/other itself.
        return folder.IsMatch(directory) || folder.IsMatch(directory + "/");
    }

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
