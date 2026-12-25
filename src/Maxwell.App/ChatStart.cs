namespace Maxwell.App;

/// <summary>
/// How a chat starts: with a first prompt (-p / -f, sent as if typed), and whether it ends after
/// answering it (-t). The front end gets it with the session.
/// </summary>
/// <param name="Prompt">Null: the user types the first prompt.</param>
/// <param name="SingleTurn">Answer <paramref name="Prompt"/> and exit.</param>
public sealed record ChatStart(string? Prompt, bool SingleTurn)
{
    public static readonly ChatStart Interactive = new(null, false);

    /// <summary>
    /// The prompt from the options: --prompt's text, then --file's (or stdin's, for "-f -"), then -
    /// for --single-turn only - whatever is piped in (git diff | maxwell-cli -t -p "review this"),
    /// separated by blank lines. In a chat, stdin is the keyboard, so it isn't read for the prompt.
    /// </summary>
    /// <param name="readStdin">Reads all of stdin; null when stdin is a terminal (nothing piped in).</param>
    /// <returns>The start, or why the options can't make one (the caller exits with 2).</returns>
    public static (ChatStart? Start, string? Error) Compose(MaxwellOptions options, Func<string>? readStdin)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.Prompt))
        {
            parts.Add(options.Prompt.Trim());
        }

        var stdinRead = false;
        if (options.PromptFile is { } file)
        {
            if (file == "-")
            {
                if (readStdin is null)
                {
                    return (null, "--file - reads the prompt from stdin, but nothing is piped in");
                }

                parts.Add(readStdin().Trim());
                stdinRead = true;
            }
            else
            {
                try
                {
                    parts.Add(File.ReadAllText(file).Trim());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return (null, $"can't read --file {file}: {ex.Message}");
                }
            }
        }

        if (options.SingleTurn && !stdinRead && readStdin is not null)
        {
            parts.Add(readStdin().Trim());
        }

        var prompt = string.Join("\n\n", parts.Where(p => p.Length > 0));
        if (prompt.Length > 0)
        {
            return (new ChatStart(prompt, options.SingleTurn), null);
        }

        if (options.SingleTurn)
        {
            return (null, "--single-turn needs a prompt: give --prompt, --file, or pipe it in");
        }

        return options.Prompt is not null || options.PromptFile is not null
            ? (null, "the prompt is empty")
            : (Interactive, null);
    }
}
