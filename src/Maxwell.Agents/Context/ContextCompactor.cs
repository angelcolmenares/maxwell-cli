using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>What a compaction did, in tokens (≈ when no real count was known before).</summary>
/// <param name="Changed">False when there was nothing older than the kept turns to compact.</param>
/// <param name="TokensBefore">Context in use before (the last reply's real count, when known).</param>
/// <param name="TokensAfter">≈ context in use after.</param>
/// <param name="SummarizedTurns">How many user turns were replaced by a summary (0: only trimmed).</param>
/// <param name="KeptTurns">How many recent user turns were kept word for word.</param>
/// <param name="Warning">Set when summarizing failed and only the trimming was applied.</param>
public sealed record CompactionOutcome(
    bool Changed,
    long TokensBefore,
    long TokensAfter,
    int SummarizedTurns,
    int KeptTurns,
    string? Warning = null);

/// <summary>
/// Shrinks a conversation's history between turns, in two steps:
/// <list type="number">
///   <item>trim bulky content (tool results, attachments) in the older turns - see <see cref="ContextTrimmer"/>;</item>
///   <item>if that isn't enough (or the user asked with <c>/compact</c>), replace the older turns with a
///   summary written by the model - see <see cref="ConversationSummarizer"/>.</item>
/// </list>
/// The latest turn is always kept as it is; the conversation in the last <see cref="KeepTurns"/> turns is never
/// summarized (only their old tool output can be trimmed).
/// </summary>
internal sealed class ContextCompactor(IChatClient client)
{
    internal const string SummaryHeader = "[Summary of the earlier part of this conversation, written when Maxwell compacted the context]";
    internal const string SummaryAcknowledgement = "Understood. I'll continue from that summary.";

    /// <summary>Recent user turns kept word for word.</summary>
    public int KeepTurns { get; init; } = 4;

    /// <summary>After compacting automatically, aim to be at or below this fraction of the window.</summary>
    public double TargetFraction { get; init; } = 0.5;

    /// <param name="history">The model's view of the conversation (no system message).</param>
    /// <param name="tokensInUse">The context in use as last reported by the server, if known.</param>
    /// <param name="contextWindow">The model's context size, if known.</param>
    /// <param name="alwaysSummarize">True for <c>/compact</c>: summarize even if trimming was enough.</param>
    public async Task<(List<ChatMessage> History, CompactionOutcome Outcome)> CompactAsync(
        IReadOnlyList<ChatMessage> history,
        long? tokensInUse,
        int? contextWindow,
        bool alwaysSummarize,
        CancellationToken cancellationToken)
    {
        var estimateBefore = ContextEstimator.Estimate(history);

        // The server's count also covers the instructions and tool definitions, which compaction doesn't
        // touch. (It can be *lower* than the history's estimate when the last request was trimmed mid-turn.)
        var overhead = Math.Max(0, (tokensInUse ?? 0) - estimateBefore);
        var before = Math.Max(tokensInUse ?? 0, estimateBefore);

        var userTurns = history.Select((message, index) => (message, index))
            .Where(x => x.message.Role == ChatRole.User)
            .Select(x => x.index)
            .ToList();
        if (userTurns.Count < 2)
        {
            // One turn (or none): nothing is older than the turn in progress.
            return ([.. history], new CompactionOutcome(false, before, before, 0, userTurns.Count));
        }

        long After(IReadOnlyList<ChatMessage> messages) => overhead + ContextEstimator.Estimate(messages);
        bool Enough(long tokens) => contextWindow is { } window && tokens <= window * TargetFraction;

        // The turns kept word for word by step 2: the last KeepTurns, but always at least one older to summarize.
        var kept = Math.Min(KeepTurns, userTurns.Count - 1);
        var protectFrom = userTurns[^kept];

        // Step 1: trim the bulk everywhere but the latest turn. The model already used that output (its
        // answers say what it found), and the latest turn is what the next message most likely builds on...
        var (trimmed, changed) = ContextTrimmer.Trim(history, protectFrom: userTurns[^1]);
        var afterTrim = After(trimmed);

        // ...unless that's not enough: then the latest turn's tool output too (its first lines stay).
        if (!Enough(afterTrim) && contextWindow is not null)
        {
            var (all, changedLatest) = ContextTrimmer.Trim(trimmed, protectFrom: trimmed.Count);
            if (changedLatest)
            {
                (trimmed, changed, afterTrim) = (all, true, After(all));
            }
        }

        if (!alwaysSummarize && (Enough(afterTrim) || contextWindow is null))
        {
            return (trimmed, new CompactionOutcome(changed, before, afterTrim, 0, kept));
        }

        // Step 2: summarize everything before the kept turns.
        var older = trimmed.Take(protectFrom).ToList();
        var olderTurns = userTurns.Count(index => index < protectFrom);
        string summary;
        try
        {
            // The summary request has to fit in the window too; leave room for the prompt and the answer.
            var budget = contextWindow is { } size ? Math.Max(size - 2048, size / 2) : 24_000;
            summary = await ConversationSummarizer.SummarizeAsync(client, older, budget, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var warning = $"summarizing failed ({ex.Message})" + (changed ? "; only trimmed old tool output" : "");
            return (trimmed, new CompactionOutcome(changed, before, afterTrim, 0, kept, warning));
        }

        // A user message followed by an assistant one, so roles still alternate (some chat templates insist).
        List<ChatMessage> compacted =
        [
            new(ChatRole.User, $"{SummaryHeader}\n\n{summary}"),
            new(ChatRole.Assistant, SummaryAcknowledgement),
            .. trimmed.Skip(protectFrom),
        ];

        return (compacted, new CompactionOutcome(true, before, After(compacted), olderTurns, kept));
    }
}
