using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>What a compaction did, in tokens (≈ when no real count was known before).</summary>
/// <param name="Changed">False when there was nothing older than the kept turns to compact.</param>
/// <param name="TokensBefore">Context in use before (the last reply's real count, when known).</param>
/// <param name="TokensAfter">≈ context in use after.</param>
/// <param name="SummarizedTurns">How many user turns were replaced by a summary (0: only trimmed).</param>
/// <param name="KeptTurns">How many recent user turns were kept word for word.</param>
/// <param name="Warning">Set when summarizing failed and only the trimming was applied.</param>
/// <param name="Skipped">
/// Set when an automatic compaction wasn't worth it and nothing changed: why (it would save too little
/// to give up the server's prompt cache).
/// </param>
public sealed record CompactionOutcome(
    bool Changed,
    long TokensBefore,
    long TokensAfter,
    int SummarizedTurns,
    int KeptTurns,
    string? Warning = null,
    string? Skipped = null);

/// <summary>
/// Shrinks a conversation's history between turns, in two steps:
/// <list type="number">
///   <item>trim bulky content (tool results, attachments) in the older turns - see <see cref="ContextTrimmer"/>;</item>
///   <item>if that isn't enough (or the user asked with <c>/compact</c>), replace the older turns with a
///   summary written by the model - see <see cref="ConversationSummarizer"/>.</item>
/// </list>
/// The latest turn is always kept as it is; the conversation in the last <see cref="KeepTurns"/> turns is
/// summarized only when that's what it takes to reach <see cref="TargetFraction"/> - fewer turns are then kept
/// word for word, decided before the summary is asked for, so the model summarizes once.
///
/// Compacting has a cost besides the summary: the server can no longer reuse its cached prompt, so the
/// next request is read from scratch (a minute for 100k tokens on a local model). An automatic compaction
/// that would save less than <see cref="MinimumGain"/> is skipped - unless the context is past
/// <see cref="MustCompactFraction"/> of the window. <c>/compact</c> always compacts.
/// </summary>
internal sealed class ContextCompactor(IChatClient client)
{
    internal const string SummaryHeader = "[Summary of the earlier part of this conversation, written when Maxwell compacted the context]";
    internal const string SummaryAcknowledgement = "Understood. I'll continue from that summary.";

    /// <summary>Recent user turns kept word for word.</summary>
    public int KeepTurns { get; init; } = 4;

    /// <summary>After compacting, aim to be at or below this fraction of the window (agents.json "compactTarget").</summary>
    public double TargetFraction { get; init; } = 0.4;

    /// <summary>An automatic compaction must save at least this fraction of the context, or it's skipped.</summary>
    public const double MinimumGain = 0.2;

    /// <summary>Past this fraction of the window, compact automatically however little it saves.</summary>
    public const double MustCompactFraction = 0.9;

    /// <summary>≈ tokens of a summary (it's asked for in about 400 words, at most 1,024 tokens) and its header.</summary>
    internal const long SummaryEstimate = 1_100;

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

        // An automatic compaction that saves too little isn't worth losing the server's prompt cache for.
        CompactionOutcome? NotWorthIt(long after)
        {
            if (alwaysSummarize || contextWindow is not { } window || before >= window * MustCompactFraction || before - after >= before * MinimumGain)
            {
                return null;
            }

            var saved = Math.Max(0, before - after);
            return new CompactionOutcome(false, before, before, 0, 0, Skipped:
                $"compacting would save only ≈{ContextFormat.Tokens(saved)} ({100.0 * saved / Math.Max(1, before):0}%) - " +
                "not worth making the server read the whole prompt again; it compacts when that's worth it, or with /compact");
        }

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
            return NotWorthIt(afterTrim) is { } skippedTrim
                ? ([.. history], skippedTrim)
                : (trimmed, new CompactionOutcome(changed, before, afterTrim, 0, kept));
        }

        // Step 2's plan: fewer turns word for word when that's what reaching the target takes. When even one
        // can't (the instructions and tool definitions alone are over it, or the latest turn is huge), keeping
        // fewer would lose conversation for nothing: keep them all.
        long Planned(int keep) => overhead + SummaryEstimate + ContextEstimator.Estimate(trimmed.Skip(userTurns[^keep]));
        if (Enough(Planned(1)))
        {
            while (kept > 1 && !Enough(Planned(kept)))
            {
                kept--;
            }
        }

        protectFrom = userTurns[^kept];
        if (NotWorthIt(Planned(kept)) is { } skipped)
        {
            return ([.. history], skipped);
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
