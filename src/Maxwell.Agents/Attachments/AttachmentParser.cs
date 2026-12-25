using System.Text.RegularExpressions;

namespace Maxwell.Agents.Attachments;

/// <summary>
/// Finds <c>@path</c> references in a user prompt, the way Claude Code, Gemini CLI and
/// others do: <c>describe @docs/diagram.png</c>, <c>summarize @report.pdf and @notes.md</c>,
/// or <c>@"my file with spaces.pdf"</c> for paths with spaces.
///
/// A token only counts as an attachment if it resolves to a file or directory that exists
/// (relative to the working directory, absolute, or <c>~/...</c>), so <c>@Maxwell</c>,
/// e-mail addresses (<c>a@b.com</c> - the @ must start a word) and decorators are left alone.
/// Trailing punctuation is tolerated: in "look at @main.cs, please" the reference is main.cs.
/// The prompt text itself is never rewritten - the model still sees "@main.cs" and can
/// match it to the labelled attachment.
/// </summary>
public static partial class AttachmentParser
{
    // @ at the start of the prompt or after whitespace / an opening bracket, then either a
    // "quoted path" or a run of non-whitespace. Not @@: that's a path reference (PathReferences).
    [GeneratedRegex("""(?<![^\s(\[{])@(?!@)(?:"(?<quoted>[^"]+)"|(?<bare>[^\s"]+))""")]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"\.[A-Za-z0-9]{1,8}$")]
    private static partial Regex ExtensionPattern();

    private const string TrailingPunctuation = ".,;:!?)]}'`>";

    public static ParsedPrompt Parse(string prompt, string workingRoot)
    {
        var references = new List<AttachmentReference>();
        var missing = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (string.IsNullOrEmpty(prompt) || !prompt.Contains('@'))
        {
            return new ParsedPrompt(references, missing);
        }

        foreach (Match match in ReferencePattern().Matches(prompt))
        {
            var quoted = match.Groups["quoted"];
            string? fullPath;
            string token;

            if (quoted.Success)
            {
                token = match.Value;
                fullPath = TryResolve(quoted.Value, workingRoot);
                if (fullPath is null)
                {
                    missing.Add(token);
                    continue;
                }
            }
            else
            {
                var candidate = match.Groups["bare"].Value;
                fullPath = TryResolve(candidate, workingRoot);

                // "@main.cs," / "(@a.png)" / "@file.txt?" - peel punctuation off the end until it exists.
                while (fullPath is null && candidate.Length > 1 && TrailingPunctuation.Contains(candidate[^1]))
                {
                    candidate = candidate[..^1];
                    fullPath = TryResolve(candidate, workingRoot);
                }

                token = "@" + candidate;
                if (fullPath is null)
                {
                    if (LooksLikePath(candidate))
                    {
                        missing.Add(token);
                    }

                    continue;
                }
            }

            if (seen.Add(fullPath))
            {
                references.Add(new AttachmentReference(token, fullPath, Display(workingRoot, fullPath)));
            }
        }

        return new ParsedPrompt(references, missing);
    }

    private static string? TryResolve(string raw, string workingRoot)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var path = raw;
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                path = path.Length == 1 ? home : Path.Combine(home, path[2..]);
            }

            var full = Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(workingRoot, path));
            return File.Exists(full) || Directory.Exists(full) ? full : null;
        }
        catch (Exception)
        {
            // Invalid path characters etc. - just not an attachment.
            return null;
        }
    }

    private static bool LooksLikePath(string candidate) =>
        candidate.Contains('/') || candidate.Contains('\\') || ExtensionPattern().IsMatch(candidate);

    private static string Display(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? fullPath : relative;
    }
}
