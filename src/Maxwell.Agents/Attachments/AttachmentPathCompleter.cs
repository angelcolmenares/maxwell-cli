namespace Maxwell.Agents.Attachments;

/// <summary>One file or directory that can complete the @token under the cursor.</summary>
/// <param name="Name">Entry name as it appears on disk (directories without a trailing separator).</param>
/// <param name="IsDirectory">True for directories - they complete with a trailing separator so you can keep going.</param>
public sealed record PathCandidate(string Name, bool IsDirectory)
{
    /// <summary>Name as shown in a candidate list: directories end in "/".</summary>
    public string DisplayName => IsDirectory ? Name + "/" : Name;
}

/// <summary>
/// What Tab should do to the line: replace <c>line[ReplaceStart .. ReplaceStart+ReplaceLength]</c>
/// (the whole @token up to the cursor) with one of the texts produced by <see cref="Render"/>.
/// </summary>
public sealed class PathCompletion
{
    public required int ReplaceStart { get; init; }
    public required int ReplaceLength { get; init; }

    /// <summary>Matching entries, directories first, then alphabetical.</summary>
    public required IReadOnlyList<PathCandidate> Candidates { get; init; }

    /// <summary>The directory part the user already typed, e.g. "src/" in "@src/Ma". Kept verbatim.</summary>
    public required string DirectoryPart { get; init; }

    /// <summary>True when the user opened a quote (<c>@"my fi</c>).</summary>
    public required bool Quoted { get; init; }

    /// <summary>The separator to put after a completed directory: whatever the user typed last, else "/".</summary>
    public required char Separator { get; init; }

    /// <summary>
    /// Longest prefix shared by every candidate (case-insensitive, using the first candidate's
    /// casing). Equal to the typed prefix when Tab can't extend the line on its own.
    /// </summary>
    public required string CommonPrefix { get; init; }

    /// <summary>The name fragment typed after the last separator, e.g. "Ma" in "@src/Ma".</summary>
    public required string TypedPrefix { get; init; }

    /// <summary>
    /// What the completed token starts with: "@" for attachments; "/" for chat commands; "" for a
    /// command's argument (an agent's name, a session id).
    /// </summary>
    public string Sigil { get; init; } = "@";

    /// <summary>False for words that never take quotes (commands, agent names, session ids).</summary>
    public bool Quotable { get; init; } = true;

    /// <summary>True when Tab can extend the typed text (one candidate, or a longer common prefix).</summary>
    public bool CanExtend => Candidates.Count == 1 || CommonPrefix.Length > TypedPrefix.Length;

    /// <summary>
    /// Replacement text for the @token when the user picks <paramref name="candidate"/>.
    /// A file is closed off (closing quote if quoted, then a space) so you can keep typing the
    /// prompt; a directory ends in a separator so the next Tab lists its contents. Paths with
    /// spaces switch to the quoted form <c>@"..."</c> automatically.
    /// </summary>
    public string Render(PathCandidate candidate)
    {
        var path = DirectoryPart + candidate.Name + (candidate.IsDirectory ? Separator.ToString() : string.Empty);
        var quoted = Quotable && (Quoted || path.Contains(' '));
        if (!quoted)
        {
            return Sigil + path + (candidate.IsDirectory ? string.Empty : " ");
        }

        return candidate.IsDirectory ? Sigil + "\"" + path : Sigil + "\"" + path + "\" ";
    }

    /// <summary>Replacement text that extends the token to <see cref="CommonPrefix"/> without picking a candidate.</summary>
    public string RenderCommonPrefix()
    {
        if (Candidates.Count == 1)
        {
            return Render(Candidates[0]);
        }

        var path = DirectoryPart + CommonPrefix;
        return Quotable && (Quoted || path.Contains(' ')) ? Sigil + "\"" + path : Sigil + path;
    }
}

/// <summary>
/// Tab completion for <c>@path</c> attachment references (see <see cref="AttachmentParser"/>):
/// given the line being edited and the cursor position, finds the @token under the cursor and
/// lists the files/directories that complete it. Pure and console-free so it can be tested.
///
/// Rules: the @ must start a word (start of line, after whitespace or an opening bracket), as in
/// the parser; paths resolve relative to the working directory, absolute, or <c>~/</c>; hidden
/// entries (".git", ".maxwell", ...) only show once you type the leading dot.
///
/// Matching is smart-case (like bash's completion-ignore-case / zsh's matcher-list): names that
/// start with exactly what was typed win; only when there are none does it fall back to a
/// case-insensitive match. So on Linux "@Read" offers "Readme.md" but not "README.md" when both
/// exist, while "@readme" still finds "README.md" when nothing starts with "readme".
/// </summary>
public static class AttachmentPathCompleter
{
    /// <summary>Cap on candidates collected, so Tab in a huge directory stays instant.</summary>
    public const int MaxCandidates = 500;

    public static PathCompletion? Complete(string line, int cursor, string workingRoot)
    {
        if (string.IsNullOrEmpty(line) || cursor <= 0 || cursor > line.Length)
        {
            return null;
        }

        var token = FindToken(line, cursor);
        if (token is null)
        {
            return null;
        }

        var (start, quoted, sigil) = token.Value;
        var typed = line[(start + sigil.Length + (quoted ? 1 : 0))..cursor];

        var lastSeparator = typed.LastIndexOfAny(['/', '\\']);
        var directoryPart = lastSeparator >= 0 ? typed[..(lastSeparator + 1)] : string.Empty;
        var namePrefix = lastSeparator >= 0 ? typed[(lastSeparator + 1)..] : typed;
        var separator = lastSeparator >= 0 ? typed[lastSeparator] : '/';

        var directory = ResolveDirectory(directoryPart, workingRoot);
        if (directory is null)
        {
            return null;
        }

        var candidates = ListCandidates(directory, namePrefix);
        if (candidates.Count == 0)
        {
            return null;
        }

        return new PathCompletion
        {
            ReplaceStart = start,
            ReplaceLength = cursor - start,
            Candidates = candidates,
            DirectoryPart = directoryPart,
            Quoted = quoted,
            Separator = separator,
            CommonPrefix = LongestCommonPrefix(candidates, namePrefix),
            TypedPrefix = namePrefix,
            Sigil = sigil,
        };
    }

    /// <summary>Index of the @ that starts the token under the cursor, and whether it's the quoted form.</summary>
    /// <summary>
    /// The path being typed at the cursor, and what it starts with: <c>@</c> (attach), <c>@@</c> (a path
    /// reference - the agent gets the path, not the file), or nothing for a bare path that already
    /// looks like one (<c>/home/x</c>, <c>~/x</c>, <c>./x</c>, <c>../x</c>, <c>C:\x</c>, <c>C:/x</c>) - completed and
    /// sent as typed.
    /// </summary>
    private static (int Start, bool Quoted, string Sigil)? FindToken(string line, int cursor)
    {
        // Quoted form first: if the last quote before the cursor opens a token (it can't be closed -
        // it's the last one), the token is everything after it, spaces included.
        var lastQuote = line.LastIndexOf('"', cursor - 1);
        if (lastQuote >= 0 && line.IndexOf('"', lastQuote + 1, cursor - lastQuote - 1) < 0 && line.Take(lastQuote).Count(c => c == '"') % 2 == 0)
        {
            if (lastQuote >= 2 && line[lastQuote - 1] == '@' && line[lastQuote - 2] == '@' && StartsWord(line, lastQuote - 2))
            {
                return (lastQuote - 2, true, "@@");
            }

            if (lastQuote >= 1 && line[lastQuote - 1] == '@' && StartsWord(line, lastQuote - 1))
            {
                return (lastQuote - 1, true, "@");
            }

            if (StartsWord(line, lastQuote) && LooksLikePathStart(line[(lastQuote + 1)..cursor]))
            {
                return (lastQuote, true, string.Empty);
            }
        }

        // Bare form: walk back to the start of the current word.
        var wordStart = cursor;
        while (wordStart > 0 && !char.IsWhiteSpace(line[wordStart - 1]))
        {
            wordStart--;
        }

        // "(@src/Ma" - the word may begin with opening brackets before the @.
        while (wordStart < cursor && line[wordStart] is '(' or '[' or '{')
        {
            wordStart++;
        }

        var word = line[wordStart..cursor];
        if (word.Contains('"'))
        {
            return null;
        }

        if (word.StartsWith("@@", StringComparison.Ordinal))
        {
            return (wordStart, false, "@@");
        }

        if (word.StartsWith('@'))
        {
            return (wordStart, false, "@");
        }

        return LooksLikePathStart(word) ? (wordStart, false, string.Empty) : null;
    }

    /// <summary>A word that is obviously a path without any marker: absolute, home-, or dot-relative.</summary>
    internal static bool LooksLikePathStart(string word) =>
        word.StartsWith('/') || word.StartsWith("~/", StringComparison.Ordinal) || word.StartsWith(@"~\", StringComparison.Ordinal) ||
        word.StartsWith("./", StringComparison.Ordinal) || word.StartsWith(@".\", StringComparison.Ordinal) ||
        word.StartsWith("../", StringComparison.Ordinal) || word.StartsWith(@"..\", StringComparison.Ordinal) ||
        word.StartsWith(@"\\", StringComparison.Ordinal) ||
        (word.Length >= 3 && char.IsAsciiLetter(word[0]) && word[1] == ':' && word[2] is '/' or '\\');

    private static bool StartsWord(string line, int index) =>
        index == 0 || char.IsWhiteSpace(line[index - 1]) || line[index - 1] is '(' or '[' or '{';

    private static string? ResolveDirectory(string directoryPart, string workingRoot)
    {
        try
        {
            var path = directoryPart;
            if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
            }

            var full = path.Length == 0
                ? workingRoot
                : Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(workingRoot, path));

            return Directory.Exists(full) ? full : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Entries starting with <paramref name="namePrefix"/>: the exact-case ones if any, else all case-insensitive ones.</summary>
    private static List<PathCandidate> ListCandidates(string directory, string namePrefix)
    {
        var showHidden = namePrefix.StartsWith('.');
        var results = new List<PathCandidate>();
        var exact = new List<PathCandidate>();

        try
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var name = entry.Name;
                if (!name.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!showHidden && (name.StartsWith('.') || IsHiddenOnWindows(entry)))
                {
                    continue;
                }

                var candidate = new PathCandidate(name, entry is DirectoryInfo);
                results.Add(candidate);
                if (name.StartsWith(namePrefix, StringComparison.Ordinal))
                {
                    exact.Add(candidate);
                }

                if (results.Count >= MaxCandidates)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            // Unreadable directory - no completions.
        }

        var chosen = exact.Count > 0 ? exact : results;
        chosen.Sort((a, b) => a.IsDirectory != b.IsDirectory
            ? (a.IsDirectory ? -1 : 1)
            : CompareNames(a.Name, b.Name));
        return chosen;
    }

    private static bool IsHiddenOnWindows(FileSystemInfo entry)
    {
        try
        {
            return OperatingSystem.IsWindows() && entry.Attributes.HasFlag(FileAttributes.Hidden);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Case-insensitive order, with an ordinal tie-break so "README.md" / "Readme.md" sort deterministically.
    private static int CompareNames(string a, string b)
    {
        var byName = StringComparer.OrdinalIgnoreCase.Compare(a, b);
        return byName != 0 ? byName : StringComparer.Ordinal.Compare(a, b);
    }

    /// <summary>
    /// Longest prefix every candidate shares exactly (ordinal), so the text Tab inserts is a real
    /// prefix of all of them on a case-sensitive file system. It can still replace the typed casing
    /// ("@readme" with README.md + README.txt → "@README."), but if the candidates disagree on case
    /// within what was typed (Readme.md + README.txt), Tab doesn't extend and lists them instead.
    /// </summary>
    private static string LongestCommonPrefix(IReadOnlyList<PathCandidate> candidates, string typed)
    {
        var first = candidates[0].Name;
        var length = first.Length;
        foreach (var candidate in candidates.Skip(1))
        {
            var max = Math.Min(length, candidate.Name.Length);
            var i = 0;
            while (i < max && first[i] == candidate.Name[i])
            {
                i++;
            }

            length = i;
        }

        return length >= typed.Length ? first[..length] : typed;
    }
}
