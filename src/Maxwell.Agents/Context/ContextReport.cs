using System.Globalization;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>How a session's context is configured.</summary>
/// <param name="ContextWindow">The model's window in tokens, if known.</param>
/// <param name="AutoCompact">Compact by itself when <paramref name="CompactAt"/> is reached.</param>
/// <param name="CompactAt">Fraction of the window that triggers compaction (or the warning).</param>
/// <param name="KeepTurns">Recent user turns kept word for word, at most.</param>
/// <param name="CompactTarget">Fraction of the window a compaction aims to leave in use (below <paramref name="CompactAt"/>).</param>
public sealed record ContextSettings(int? ContextWindow, bool AutoCompact = true, double CompactAt = 0.8, int KeepTurns = 4, double CompactTarget = 0.4)
{
    public static ContextSettings From(Models.AgentConfig config, int? contextWindow)
    {
        var compactAt = Math.Clamp(config.CompactAt ?? 0.8, 0.1, 0.95);
        return new(
            contextWindow,
            config.AutoCompact ?? true,
            compactAt,
            Math.Clamp(config.CompactKeepTurns ?? 4, 1, 20),
            Math.Clamp(Math.Min(config.CompactTarget ?? 0.4, compactAt - 0.1), 0.05, 0.85));
    }

    /// <summary>True when <paramref name="tokens"/> is at or past the compaction threshold.</summary>
    public bool IsNearlyFull(long? tokens) =>
        ContextWindow is { } window && tokens is { } used && used >= window * CompactAt;
}

/// <summary>What <c>/context</c> shows: the window, how full it is, and what's taking the space (≈).</summary>
public sealed record ContextReport(
    ContextSettings Settings,
    long? TokensInUse,
    int Messages,
    int UserTurns,
    long ConversationTokens,
    long ToolTokens,
    long AttachmentTokens,
    bool HasSummary)
{
    internal static ContextReport Build(ContextSettings settings, long? tokensInUse, IReadOnlyList<ChatMessage> history)
    {
        long conversation = 0, tools = 0, attachments = 0;
        foreach (var message in history)
        {
            for (var i = 0; i < message.Contents.Count; i++)
            {
                var content = message.Contents[i];
                var tokens = ContextEstimator.Estimate(content);
                if (content is FunctionCallContent or FunctionResultContent)
                {
                    tools += tokens;
                }
                else if (message.Role == ChatRole.User && i > 0)
                {
                    attachments += tokens;
                }
                else
                {
                    conversation += tokens;
                }
            }
        }

        var hasSummary = history.Count > 0 && history[0].Text.StartsWith(ContextCompactor.SummaryHeader, StringComparison.Ordinal);
        return new ContextReport(
            settings,
            tokensInUse,
            history.Count,
            history.Count(m => m.Role == ChatRole.User) - (hasSummary ? 1 : 0),
            conversation,
            tools,
            attachments,
            hasSummary);
    }
}

/// <summary>Short token figures for display: 850, 23.4k, 128k.</summary>
public static class ContextFormat
{
    public static string Tokens(long tokens) => tokens switch
    {
        < 1000 => tokens.ToString(CultureInfo.InvariantCulture),
        < 100_000 => (tokens / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => (tokens / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k",
    };

    /// <summary>"23.4k / 32k (73%)", or "23.4k" when the window isn't known.</summary>
    public static string Usage(long tokens, int? window) =>
        window is > 0 ? $"{Tokens(tokens)} / {Tokens(window.Value)} ({Percent(tokens, window.Value)}%)" : Tokens(tokens);

    public static int Percent(long tokens, int window) => (int)Math.Round(100.0 * tokens / window);

    /// <summary>One line describing a compaction, e.g. "28.1k → 6.3k tokens (6 older turns summarized, last 4 kept)".</summary>
    public static string Describe(CompactionOutcome outcome)
    {
        var detail = outcome.SummarizedTurns > 0
            ? $"{outcome.SummarizedTurns} older turn{(outcome.SummarizedTurns == 1 ? "" : "s")} summarized, last {outcome.KeptTurns} kept"
            : "old tool output trimmed";
        return $"{Tokens(outcome.TokensBefore)} → ≈{Tokens(outcome.TokensAfter)} tokens ({detail})";
    }
}
