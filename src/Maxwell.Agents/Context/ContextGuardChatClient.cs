using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>
/// Keeps one long turn from overflowing the context window. Sits below the function-calling loop,
/// so it sees every model call of a turn: when a call's messages would come close to the window,
/// it trims the bulky output of older tool calls (<see cref="ContextTrimmer"/>) in that request.
/// The stored history isn't changed - compaction between turns takes care of that - and nothing is
/// summarized or dropped mid-turn.
///
/// Its estimates are calibrated with the real prompt token counts the server reports.
/// </summary>
internal sealed class ContextGuardChatClient(IChatClient inner, ContextGuard guard) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (request, estimate) = guard.Prepare(messages, options);
        var response = await base.GetResponseAsync(request, options, cancellationToken);
        guard.Calibrate(estimate, response.Usage?.InputTokenCount);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (request, estimate) = guard.Prepare(messages, options);
        await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken))
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent usage)
                {
                    guard.Calibrate(estimate, usage.Details.InputTokenCount);
                }
            }

            yield return update;
        }
    }
}

/// <summary>A session's in-turn context protection: the budget, the calibration, and what it did.</summary>
public sealed class ContextGuard
{
    /// <summary>Trim when a request is estimated above this fraction of the window.</summary>
    public const double TrimFraction = 0.85;

    private double _tokensPerEstimate = 1.0;

    /// <param name="contextWindow">The model's context size; null disables the guard.</param>
    public ContextGuard(int? contextWindow)
    {
        ContextWindow = contextWindow;
    }

    public int? ContextWindow { get; }

    /// <summary>Called (from the model call's thread) when a request was trimmed: ≈ tokens before, after.</summary>
    public Action<long, long>? Trimmed { get; set; }

    /// <summary>True once a request has been trimmed since the history was last compacted.</summary>
    public bool TrimmedSinceCompaction { get; set; }

    internal (IEnumerable<ChatMessage> Request, long Estimate) Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var overhead = ContextEstimator.EstimateOverhead(options);
        var estimate = overhead + ContextEstimator.Estimate(list);

        if (ContextWindow is not { } window || Calibrated(estimate) <= window * TrimFraction)
        {
            return (list, estimate);
        }

        var (trimmed, changed) = ContextTrimmer.Trim(list, ProtectFrom(list));
        if (!changed)
        {
            return (list, estimate);
        }

        var trimmedEstimate = overhead + ContextEstimator.Estimate(trimmed);
        TrimmedSinceCompaction = true;
        Trimmed?.Invoke(Calibrated(estimate), Calibrated(trimmedEstimate));
        return (trimmed, trimmedEstimate);
    }

    internal void Calibrate(long estimate, long? actualInputTokens)
    {
        if (actualInputTokens is > 0 && estimate > 0)
        {
            // Clamp: one odd reading shouldn't make the guard trim everything (or nothing).
            _tokensPerEstimate = Math.Clamp((double)actualInputTokens.Value / estimate, 0.5, 2.0);
        }
    }

    internal long Calibrated(long estimate) => (long)(estimate * _tokensPerEstimate);

    /// <summary>
    /// The newest tool exchanges are what the model is working with right now, so the last two
    /// assistant tool-call messages (and everything after them) are never trimmed; neither is the
    /// last user message.
    /// </summary>
    internal static int ProtectFrom(IReadOnlyList<ChatMessage> messages)
    {
        var protectFrom = messages.Count;
        var toolCalls = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (message.Role == ChatRole.User)
            {
                return Math.Min(protectFrom, i);
            }

            if (message.Role == ChatRole.Assistant && message.Contents.Any(c => c is FunctionCallContent))
            {
                protectFrom = i;
                if (++toolCalls == 2)
                {
                    return protectFrom;
                }
            }
        }

        return Math.Min(protectFrom, 0);
    }
}
