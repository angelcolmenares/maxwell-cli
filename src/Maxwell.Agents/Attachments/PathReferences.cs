using System.Text;
using System.Text.RegularExpressions;

namespace Maxwell.Agents.Attachments;

/// <summary>One <c>@@path</c> in a prompt: the agent gets the path, not the file.</summary>
/// <param name="Token">As typed: <c>@@images/</c>, <c>@@"C:\my docs\"</c>.</param>
/// <param name="FullPath">Where it points, absolute.</param>
/// <param name="Exists">False for a path the agent is meant to create (<c>save it to @@out/report.md</c>).</param>
public sealed record PathReference(string Token, string FullPath, bool Exists, bool IsDirectory);

/// <summary>
/// <c>@@path</c> - a path reference: "send every image in @@/home/me/project/ to me@mail.com". Unlike
/// <c>@path</c>, nothing is read or attached; the agent gets the path, made absolute (relative ones
/// resolve against the working directory, <c>~</c> to the home folder), and acts on it with its tools,
/// skills or libraries. The prompt the model sees has each <c>@@token</c> replaced by that path (in
/// quotes when it has spaces); the transcript keeps what was typed.
/// </summary>
public static partial class PathReferences
{
    // @@ at the start of the prompt or after whitespace / an opening bracket, then a "quoted path" or a word.
    [GeneratedRegex("""(?<![^\s(\[{])@@(?:"(?<quoted>[^"]+)"|(?<bare>[^\s"]+))""")]
    private static partial Regex ReferencePattern();

    private const string TrailingPunctuation = ".,;:!?)]}'`>";

    public static (string Prompt, IReadOnlyList<PathReference> References) Expand(string prompt, string workingRoot)
    {
        if (string.IsNullOrEmpty(prompt) || !prompt.Contains("@@", StringComparison.Ordinal))
        {
            return (prompt, []);
        }

        var references = new List<PathReference>();
        var rewritten = new StringBuilder();
        var position = 0;

        foreach (Match match in ReferencePattern().Matches(prompt))
        {
            var quoted = match.Groups["quoted"];
            string raw;
            string tail = string.Empty;

            if (quoted.Success)
            {
                raw = quoted.Value;
            }
            else
            {
                // "@@out/report.md." / "(@@images/)" - peel punctuation off the end, preferring a path that exists.
                raw = match.Groups["bare"].Value;
                var peeled = raw;
                while (peeled.Length > 1 && TrailingPunctuation.Contains(peeled[^1]) && !Exists(peeled, workingRoot))
                {
                    peeled = peeled[..^1];
                }

                if (Exists(peeled, workingRoot) || peeled != raw)
                {
                    tail = raw[peeled.Length..];
                    raw = peeled;
                }
            }

            if (Resolve(raw, workingRoot) is not { } full)
            {
                continue; // not a path at all: left as typed
            }

            var isDirectory = Directory.Exists(full);
            var exists = isDirectory || File.Exists(full);
            var token = quoted.Success ? match.Value : "@@" + raw;
            references.Add(new PathReference(token, full, exists, isDirectory));

            // A folder keeps its trailing separator, so "all images in /x/" still reads as a folder.
            var shown = isDirectory && (raw.EndsWith('/') || raw.EndsWith('\\')) ? Path.TrimEndingDirectorySeparator(full) + Path.DirectorySeparatorChar : full;
            rewritten.Append(prompt, position, match.Index - position);
            rewritten.Append(shown.Contains(' ') ? $"\"{shown}\"" : shown).Append(tail);
            position = match.Index + match.Length;
        }

        rewritten.Append(prompt, position, prompt.Length - position);
        return (rewritten.ToString(), references);
    }

    private static bool Exists(string raw, string workingRoot) =>
        Resolve(raw, workingRoot) is { } full && (File.Exists(full) || Directory.Exists(full));

    private static string? Resolve(string raw, string workingRoot)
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

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workingRoot, path)));
        }
        catch (Exception)
        {
            return null; // invalid path characters etc.
        }
    }
}
