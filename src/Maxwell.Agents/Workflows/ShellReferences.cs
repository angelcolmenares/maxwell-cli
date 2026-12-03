using System.Text.RegularExpressions;

namespace Maxwell.Agents.Workflows;

/// <summary>Where a <c>{{reference}}</c> sits in a bash command, as far as quoting goes.</summary>
internal enum ShellContext
{
    /// <summary>Outside quotes - also inside <c>$(...)</c> and backticks, which start afresh.</summary>
    Unquoted,
    DoubleQuoted,
    SingleQuoted,

    /// <summary><c>$'...'</c>.</summary>
    AnsiCQuoted,

    /// <summary>A heredoc body with an unquoted delimiter: expanded, not split.</summary>
    Heredoc,

    /// <summary>A heredoc body with a quoted delimiter (<c>&lt;&lt;'EOF'</c>): nothing is expanded.</summary>
    QuotedHeredoc,
}

/// <summary>
/// Finds the template references in a bash command and the quoting context of each - a small scanner
/// for what changes how a value must be written: quotes (', ", $'...', with backslash escapes),
/// <c>$(...)</c> and backticks (a fresh context, also inside double quotes), comments (a quote in
/// "# don't" isn't one), and heredoc bodies. It doesn't need to understand the rest of bash.
/// </summary>
internal static class ShellReferences
{
    private enum Frame
    {
        Top,
        Double,
        Single,
        AnsiC,
        CommandSubstitution,
        Backtick,
    }

    private sealed record PendingHeredoc(string Delimiter, bool Quoted, bool StripTabs);

    public static List<(Match Match, ShellContext Context)> Locate(string command, Regex referencePattern)
    {
        var references = referencePattern.Matches(command).ToDictionary(m => m.Index);
        var found = new List<(Match, ShellContext)>();
        var frames = new Stack<(Frame Kind, int Depth)>();
        frames.Push((Frame.Top, 0));
        var heredocs = new Queue<PendingHeredoc>();

        var i = 0;
        while (i < command.Length)
        {
            if (references.TryGetValue(i, out var reference))
            {
                found.Add((reference, ContextOf(frames.Peek().Kind)));
                i += reference.Length;
                continue;
            }

            var c = command[i];
            var next = i + 1 < command.Length ? command[i + 1] : '\0';
            var (kind, depth) = frames.Peek();

            switch (kind)
            {
                case Frame.Single:
                    if (c == '\'')
                    {
                        frames.Pop();
                    }

                    i++;
                    continue;

                case Frame.AnsiC:
                    if (c == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (c == '\'')
                    {
                        frames.Pop();
                    }

                    i++;
                    continue;

                case Frame.Double:
                    if (c == '\\')
                    {
                        i += 2;
                    }
                    else if (c == '"')
                    {
                        frames.Pop();
                        i++;
                    }
                    else if (c == '$' && next == '(')
                    {
                        frames.Push((Frame.CommandSubstitution, 0));
                        i += 2;
                    }
                    else if (c == '`')
                    {
                        frames.Push((Frame.Backtick, 0));
                        i++;
                    }
                    else
                    {
                        i++;
                    }

                    continue;
            }

            // Top, $(...) and backticks: unquoted territory.
            if (c == '\\')
            {
                i += 2;
            }
            else if (c == '\'')
            {
                frames.Push((Frame.Single, 0));
                i++;
            }
            else if (c == '$' && next == '\'')
            {
                frames.Push((Frame.AnsiC, 0));
                i += 2;
            }
            else if (c == '"')
            {
                frames.Push((Frame.Double, 0));
                i++;
            }
            else if (c == '$' && next == '(')
            {
                frames.Push((Frame.CommandSubstitution, 0));
                i += 2;
            }
            else if (c == '`')
            {
                if (kind == Frame.Backtick)
                {
                    frames.Pop();
                }
                else
                {
                    frames.Push((Frame.Backtick, 0));
                }

                i++;
            }
            else if (c == '(' && kind == Frame.CommandSubstitution)
            {
                frames.Pop();
                frames.Push((kind, depth + 1));
                i++;
            }
            else if (c == ')' && kind == Frame.CommandSubstitution)
            {
                frames.Pop();
                if (depth > 0)
                {
                    frames.Push((kind, depth - 1));
                }

                i++;
            }
            else if (c == '#' && StartsWord(command, i))
            {
                // A comment: up to the end of the line (references there don't matter; quotes there aren't quotes).
                while (i < command.Length && command[i] != '\n')
                {
                    if (references.TryGetValue(i, out var inComment))
                    {
                        found.Add((inComment, ShellContext.Unquoted));
                        i += inComment.Length;
                        continue;
                    }

                    i++;
                }
            }
            else if (c == '<' && next == '<')
            {
                i = ReadHeredocOperator(command, i, heredocs);
            }
            else if (c == '\n' && heredocs.Count > 0)
            {
                i = ReadHeredocBodies(command, i + 1, heredocs, references, found);
            }
            else
            {
                i++;
            }
        }

        return found;
    }

    private static ShellContext ContextOf(Frame frame) => frame switch
    {
        Frame.Double => ShellContext.DoubleQuoted,
        Frame.Single => ShellContext.SingleQuoted,
        Frame.AnsiC => ShellContext.AnsiCQuoted,
        _ => ShellContext.Unquoted,
    };

    private static bool StartsWord(string command, int index) =>
        index == 0 || char.IsWhiteSpace(command[index - 1]) || command[index - 1] is ';' or '&' or '|' or '(';

    /// <summary>At "&lt;&lt;": reads the operator and its delimiter word (its body starts after the line ends).</summary>
    private static int ReadHeredocOperator(string command, int i, Queue<PendingHeredoc> heredocs)
    {
        var j = i + 2;
        if (j < command.Length && command[j] == '<')
        {
            return j + 1; // <<< here-string: an ordinary word follows
        }

        var stripTabs = j < command.Length && command[j] == '-';
        if (stripTabs)
        {
            j++;
        }

        while (j < command.Length && command[j] is ' ' or '\t')
        {
            j++;
        }

        var start = j;
        while (j < command.Length && !char.IsWhiteSpace(command[j]) && command[j] is not (';' or '|' or '&' or '<' or '>' or '(' or ')'))
        {
            j++;
        }

        var word = command[start..j];
        if (word.Length > 0)
        {
            var quoted = word.IndexOfAny(['\'', '"', '\\']) >= 0;
            heredocs.Enqueue(new PendingHeredoc(word.Replace("'", "").Replace("\"", "").Replace("\\", ""), quoted, stripTabs));
        }

        return j;
    }

    /// <summary>Reads the pending heredocs' bodies, line by line, from <paramref name="i"/> (a line start).</summary>
    private static int ReadHeredocBodies(
        string command, int i, Queue<PendingHeredoc> heredocs, Dictionary<int, Match> references, List<(Match, ShellContext)> found)
    {
        while (heredocs.Count > 0 && i < command.Length)
        {
            var heredoc = heredocs.Peek();
            var end = command.IndexOf('\n', i);
            var lineEnd = end < 0 ? command.Length : end;
            var line = command[i..lineEnd].TrimEnd('\r');

            if ((heredoc.StripTabs ? line.TrimStart('\t') : line) == heredoc.Delimiter)
            {
                heredocs.Dequeue();
            }
            else
            {
                var context = heredoc.Quoted ? ShellContext.QuotedHeredoc : ShellContext.Heredoc;
                foreach (var (index, match) in references.Where(r => r.Key >= i && r.Key < lineEnd).OrderBy(r => r.Key))
                {
                    found.Add((match, context));
                }
            }

            i = lineEnd + 1;
        }

        return i;
    }
}
