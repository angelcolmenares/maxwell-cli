using System.Runtime.CompilerServices;
using System.Text.Json;
using Maxwell.Agents.Context;
using Maxwell.Agents.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace Maxwell.Agents.Tests;

public sealed class ContextWindowProbeTests
{
    [Theory]
    [InlineData("http://localhost:8080/v1", "http://localhost:8080/props")]
    [InlineData("http://localhost:8080/v1/", "http://localhost:8080/props")]
    [InlineData("http://192.168.40.20:8080", "http://192.168.40.20:8080/props")]
    [InlineData("https://example.com/llama/v1", "https://example.com/llama/props")]
    public void PropsUri_IsNextToTheV1Endpoint(string endpoint, string expected) =>
        Assert.Equal(expected, ContextWindowProbe.PropsUri(endpoint)!.ToString());

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://host/v1")]
    public void PropsUri_IsNullForNonHttpEndpoints(string endpoint) =>
        Assert.Null(ContextWindowProbe.PropsUri(endpoint));

    [Theory]
    [InlineData("""{"default_generation_settings":{"n_ctx":32768},"total_slots":1}""", 32768)]
    [InlineData("""{"n_ctx":8192}""", 8192)]
    [InlineData("""{"default_generation_settings":{"params":{}},"n_ctx":4096}""", 4096)]
    public void ParseContextSize_ReadsNCtx(string json, int expected) =>
        Assert.Equal(expected, ContextWindowProbe.ParseContextSize(json));

    [Theory]
    [InlineData("""{"default_generation_settings":{"n_ctx":0}}""")]
    [InlineData("""{"model":"x"}""")]
    [InlineData("[]")]
    [InlineData("<html>")]
    public void ParseContextSize_IsNullWhenAbsentOrInvalid(string json) =>
        Assert.Null(ContextWindowProbe.ParseContextSize(json));
}

public sealed class ContextTrimmerTests
{
    private static readonly string Long = new('x', ContextTrimmer.MaxChars + 500);

    [Fact]
    public void Trim_ShortensLongToolResultsBeforeTheProtectedPart()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "read it"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read", new Dictionary<string, object?> { ["path"] = "a.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", Long)]),
            new(ChatRole.Assistant, "done"),
            new(ChatRole.User, "again"),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read", new Dictionary<string, object?> { ["path"] = "a.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", Long)]),
        ];

        var (trimmed, changed) = ContextTrimmer.Trim(history, protectFrom: 4);

        Assert.True(changed);
        var oldResult = Assert.IsType<FunctionResultContent>(trimmed[2].Contents[0]);
        Assert.Equal("c1", oldResult.CallId);
        var text = Assert.IsType<string>(oldResult.Result);
        Assert.StartsWith(new string('x', ContextTrimmer.KeepChars), text);
        Assert.Contains($"[{Long.Length - ContextTrimmer.KeepChars} more characters trimmed by Maxwell to save context]", text, StringComparison.Ordinal);
        Assert.True(text.Length < ContextTrimmer.MaxChars);

        // The protected part and the untouched messages are the same instances; the input isn't modified.
        Assert.Same(history[6], trimmed[6]);
        Assert.Same(history[0], trimmed[0]);
        Assert.Same(Long, ((FunctionResultContent)history[2].Contents[0]).Result);
    }

    [Fact]
    public void Trim_LeavesShortContentAlone()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "hi"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "bash", new Dictionary<string, object?> { ["command"] = "ls" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "a.txt\nb.txt")]),
        ];

        var (trimmed, changed) = ContextTrimmer.Trim(history, protectFrom: history.Count);

        Assert.False(changed);
        Assert.Equal(history, trimmed);
    }

    [Fact]
    public void Trim_ShortensLongToolArguments()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "write", new Dictionary<string, object?> { ["path"] = "big.cs", ["content"] = Long })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "ok")]),
        ];

        var (trimmed, _) = ContextTrimmer.Trim(history, protectFrom: history.Count);

        var call = Assert.IsType<FunctionCallContent>(trimmed[0].Contents[0]);
        Assert.Equal("big.cs", call.Arguments!["path"]);
        Assert.Contains("trimmed by Maxwell", (string)call.Arguments["content"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void Trim_ShortensAttachmentsButNotWhatTheUserTyped()
    {
        var typed = "please look at this: " + Long;
        List<ChatMessage> history =
        [
            new(ChatRole.User, [new TextContent(typed), new TextContent(Long), new DataContent(new byte[] { 1, 2, 3 }, "image/png") { Name = "shot.png" }]),
            new(ChatRole.Assistant, "seen"),
        ];

        var (trimmed, _) = ContextTrimmer.Trim(history, protectFrom: history.Count);

        var parts = trimmed[0].Contents;
        Assert.Equal(typed, Assert.IsType<TextContent>(parts[0]).Text);
        Assert.Contains("trimmed by Maxwell", Assert.IsType<TextContent>(parts[1]).Text, StringComparison.Ordinal);
        Assert.Equal("[image shot.png removed by Maxwell to save context]", Assert.IsType<TextContent>(parts[2]).Text);
    }
}

public sealed class ContextGuardTests
{
    private static ChatMessage Call(string id) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, "read", new Dictionary<string, object?> { ["path"] = id })]);

    private static ChatMessage Result(string id, string text) => new(ChatRole.Tool, [new FunctionResultContent(id, text)]);

    [Fact]
    public void ProtectFrom_KeepsTheLastTwoToolExchangesOfALongTurn()
    {
        List<ChatMessage> turn = [new(ChatRole.User, "go"), Call("a"), Result("a", "1"), Call("b"), Result("b", "2"), Call("c"), Result("c", "3")];
        Assert.Equal(3, ContextGuard.ProtectFrom(turn));
    }

    [Fact]
    public void ProtectFrom_KeepsTheWholeTurnWhenItHasFewToolCalls()
    {
        List<ChatMessage> history = [new(ChatRole.User, "old"), Call("a"), Result("a", "1"), new(ChatRole.Assistant, "ok"), new(ChatRole.User, "go"), Call("b"), Result("b", "2")];
        Assert.Equal(4, ContextGuard.ProtectFrom(history));
    }

    [Fact]
    public void Prepare_TrimsOlderToolOutputWhenTheRequestWouldNearlyFillTheWindow()
    {
        var big = new string('y', 8000); // ≈2000 tokens each
        List<ChatMessage> turn = [new(ChatRole.User, "go"), Call("a"), Result("a", big), Call("b"), Result("b", big), Call("c"), Result("c", big)];
        var guard = new ContextGuard(contextWindow: 6000);
        (long Before, long After)? reported = null;
        guard.Trimmed = (before, after) => reported = (before, after);

        var (request, _) = guard.Prepare(turn, options: null);

        var messages = request.ToList();
        Assert.Contains("trimmed by Maxwell", (string)((FunctionResultContent)messages[2].Contents[0]).Result!, StringComparison.Ordinal);
        Assert.Equal(big, ((FunctionResultContent)messages[4].Contents[0]).Result);
        Assert.Equal(big, ((FunctionResultContent)messages[6].Contents[0]).Result);
        Assert.True(guard.TrimmedSinceCompaction);
        Assert.NotNull(reported);
        Assert.True(reported.Value.After < reported.Value.Before);
    }

    [Fact]
    public void Prepare_LeavesRequestsAloneBelowTheBudgetOrWithoutAWindow()
    {
        var big = new string('y', 8000);
        List<ChatMessage> turn = [new(ChatRole.User, "go"), Call("a"), Result("a", big), Call("b"), Result("b", big), Call("c"), Result("c", big)];

        Assert.Same(turn, new ContextGuard(contextWindow: null).Prepare(turn, null).Request);
        Assert.Same(turn, new ContextGuard(contextWindow: 100_000).Prepare(turn, null).Request);
    }

    [Fact]
    public void Calibrate_ScalesEstimatesByWhatTheServerCounted()
    {
        var guard = new ContextGuard(contextWindow: 1000);
        guard.Calibrate(estimate: 1000, actualInputTokens: 1500);
        Assert.Equal(1500, guard.Calibrated(1000));

        guard.Calibrate(estimate: 1000, actualInputTokens: 100_000); // clamped
        Assert.Equal(2000, guard.Calibrated(1000));
    }
}

public sealed class ContextCompactorTests
{
    private static readonly string Long = new('z', 6000);

    /// <summary>A model that answers every request with a fixed summary, recording what it was asked.</summary>
    private sealed class SummaryClient(string summary = "- the user wants X\n- Y is done") : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];
        public Exception? Fail { get; init; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("the summarizer streams");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            await Task.Yield();
            if (Fail is not null)
            {
                throw Fail;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, summary);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary><paramref name="turns"/> user/assistant turns; the ones listed in <paramref name="withToolOutput"/> read a long file.</summary>
    private static List<ChatMessage> Conversation(int turns, params int[] withToolOutput)
    {
        List<ChatMessage> history = [];
        for (var t = 1; t <= turns; t++)
        {
            history.Add(new ChatMessage(ChatRole.User, $"question {t}"));
            if (withToolOutput.Contains(t))
            {
                history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{t}", "read", new Dictionary<string, object?> { ["path"] = $"f{t}.txt" })]));
                history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{t}", Long)]));
            }

            history.Add(new ChatMessage(ChatRole.Assistant, $"answer {t}"));
        }

        return history;
    }

    [Fact]
    public async Task Compact_NothingToDoWithASingleTurn()
    {
        var client = new SummaryClient();
        var (history, outcome) = await new ContextCompactor(client).CompactAsync(Conversation(1, 1), 3000, 4000, alwaysSummarize: true, default);

        Assert.False(outcome.Changed);
        Assert.Equal(4, history.Count);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task Compact_TrimsOldToolOutputFirst_AndStopsThereWhenThatIsEnough()
    {
        var client = new SummaryClient();
        var conversation = Conversation(3, 1);
        var estimate = ContextEstimator.Estimate(conversation);

        var (history, outcome) = await new ContextCompactor(client).CompactAsync(conversation, estimate + 500, 4000, alwaysSummarize: false, default);

        Assert.True(outcome.Changed);
        Assert.Equal(0, outcome.SummarizedTurns);
        Assert.Empty(client.Requests);
        Assert.Equal(conversation.Count, history.Count);
        Assert.Contains("trimmed by Maxwell", (string)((FunctionResultContent)history[2].Contents[0]).Result!, StringComparison.Ordinal);
        Assert.True(outcome.TokensAfter < outcome.TokensBefore);
        Assert.True(outcome.TokensAfter >= 500); // the instructions/tools overhead stays
    }

    [Fact]
    public async Task Compact_TrimsTheLatestTurnOnlyWhenOlderTurnsAreNotEnough()
    {
        var conversation = Conversation(2, 2); // the big output is in the latest turn
        var (history, outcome) = await new ContextCompactor(new SummaryClient()).CompactAsync(
            conversation, ContextEstimator.Estimate(conversation), 2000, alwaysSummarize: false, default);

        Assert.True(outcome.Changed);
        Assert.Contains("trimmed by Maxwell", (string)((FunctionResultContent)history[4].Contents[0]).Result!, StringComparison.Ordinal);

        // With room to spare, the latest turn stays as it was.
        var (roomy, _) = await new ContextCompactor(new SummaryClient()).CompactAsync(
            conversation, ContextEstimator.Estimate(conversation), 100_000, alwaysSummarize: false, default);
        Assert.Same(conversation[4], roomy[4]);
    }

    [Fact]
    public async Task Compact_SummarizesOlderTurnsAndKeepsTheLastOnesWordForWord()
    {
        var client = new SummaryClient();
        var conversation = Conversation(7, 2);

        var (history, outcome) = await new ContextCompactor(client) { KeepTurns = 4 }
            .CompactAsync(conversation, null, 8000, alwaysSummarize: true, default);

        Assert.True(outcome.Changed);
        Assert.Equal(3, outcome.SummarizedTurns);
        Assert.Equal(4, outcome.KeptTurns);

        Assert.Equal(ChatRole.User, history[0].Role);
        Assert.StartsWith(ContextCompactor.SummaryHeader, history[0].Text, StringComparison.Ordinal);
        Assert.Contains("the user wants X", history[0].Text, StringComparison.Ordinal);
        Assert.Equal(ChatRole.Assistant, history[1].Role);
        Assert.Equal(["question 4", "answer 4", "question 5", "answer 5", "question 6", "answer 6", "question 7", "answer 7"], history.Skip(2).Select(m => m.Text));

        // The model was asked about turns 1-3 only, with the tool output clipped.
        var request = Assert.Single(client.Requests);
        Assert.Equal(ChatRole.System, request[0].Role);
        var transcript = request[1].Text;
        Assert.Contains("User: question 1", transcript, StringComparison.Ordinal);
        Assert.Contains("Assistant ran tool read(path=f2.txt)", transcript, StringComparison.Ordinal);
        Assert.Contains("Assistant: answer 3", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("question 4", transcript, StringComparison.Ordinal);
        Assert.True(transcript.Length < 2000);
    }

    [Fact]
    public async Task Compact_KeepsAtLeastOneOlderTurnToSummarize()
    {
        var (history, outcome) = await new ContextCompactor(new SummaryClient()) { KeepTurns = 4 }
            .CompactAsync(Conversation(3), null, 8000, alwaysSummarize: true, default);

        Assert.Equal(1, outcome.SummarizedTurns);
        Assert.Equal(2, outcome.KeptTurns);
        Assert.Equal(6, history.Count);
    }

    [Fact]
    public async Task Compact_FallsBackToTrimmingWhenSummarizingFails()
    {
        var client = new SummaryClient { Fail = new HttpRequestException("connection refused") };
        var conversation = Conversation(6, 1);

        var (history, outcome) = await new ContextCompactor(client).CompactAsync(conversation, null, 8000, alwaysSummarize: true, default);

        Assert.True(outcome.Changed);
        Assert.Equal(0, outcome.SummarizedTurns);
        Assert.Contains("connection refused", outcome.Warning, StringComparison.Ordinal);
        Assert.Equal(conversation.Count, history.Count);
    }

    [Fact]
    public async Task Compact_StopsWhenCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var client = new SummaryClient { Fail = new OperationCanceledException(cancelled.Token) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ContextCompactor(client).CompactAsync(Conversation(6), null, 8000, alwaysSummarize: true, cancelled.Token));
    }
}

/// <summary>Compactions that are worth it: the thinking goes, fewer turns kept to reach the target, skipped when they'd save too little.</summary>
public sealed class CompactionTargetTests
{
    private static readonly string Answer = new('a', 3000); // ≈750 tokens of conversation - not trimmable

    private sealed class SummaryClient : IChatClient
    {
        public int Requests { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests++;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "- what happened so far");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static List<ChatMessage> LongAnswers(int turns)
    {
        List<ChatMessage> history = [];
        for (var t = 1; t <= turns; t++)
        {
            history.Add(new ChatMessage(ChatRole.User, $"question {t}"));
            history.Add(new ChatMessage(ChatRole.Assistant, $"answer {t}: {Answer}"));
        }

        return history;
    }

    [Fact]
    public void Old_thinking_goes_the_latest_turns_stays()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "q1"),
            new(ChatRole.Assistant, [new TextReasoningContent("let me think about q1 at length"), new TextContent("a1")]),
            new(ChatRole.Assistant, [new TextReasoningContent("only thinking")]),
            new(ChatRole.User, "q2"),
            new(ChatRole.Assistant, [new TextReasoningContent("thinking about q2"), new TextContent("a2")]),
        ];

        var (trimmed, changed) = ContextTrimmer.Trim(history, protectFrom: 3);

        Assert.True(changed);
        Assert.Equal(4, trimmed.Count); // the message that was only thinking is gone
        Assert.Equal(["a1"], trimmed[1].Contents.Select(c => ((TextContent)c).Text));
        Assert.Same(history[4], trimmed[3]); // the latest turn keeps its thinking
    }

    [Fact]
    public async Task Fewer_turns_are_kept_when_that_is_what_reaching_the_target_takes()
    {
        var client = new SummaryClient();
        var conversation = LongAnswers(8);
        var before = ContextEstimator.Estimate(conversation); // ≈ 75% of 8,000

        var (history, outcome) = await new ContextCompactor(client) { KeepTurns = 4 }
            .CompactAsync(conversation, before, 8000, alwaysSummarize: false, default);

        Assert.True(outcome.Changed);
        Assert.Equal((6, 2), (outcome.SummarizedTurns, outcome.KeptTurns)); // 4 or 3 kept would stay over 40%
        Assert.True(outcome.TokensAfter <= 8000 * 0.4, $"{outcome.TokensAfter}");
        Assert.Equal(1, client.Requests); // summarized once
        Assert.Equal("question 7", history[2].Text);
    }

    [Fact]
    public async Task A_compaction_that_would_save_little_is_skipped_unless_the_window_is_nearly_out()
    {
        // The instructions and tool definitions (3,000) put the target out of reach, and the last 4 turns are all
        // conversation: summarizing turn 1 would save next to nothing - and cost the server's prompt cache.
        var conversation = LongAnswers(5);
        var inUse = ContextEstimator.Estimate(conversation) + 3000;

        var client = new SummaryClient();
        var (history, outcome) = await new ContextCompactor(client).CompactAsync(conversation, inUse, 10_000, alwaysSummarize: false, default);
        Assert.False(outcome.Changed);
        Assert.StartsWith("compacting would save only", outcome.Skipped);
        Assert.Equal(conversation, history);
        Assert.Equal(0, client.Requests);

        // Past 90% of the window: compacted anyway.
        var (_, forced) = await new ContextCompactor(client).CompactAsync(conversation, inUse, (int)(inUse / 0.92), alwaysSummarize: false, default);
        Assert.True(forced.Changed);
        Assert.Equal(4, forced.KeptTurns); // the target is out of reach: keeping fewer would lose conversation for nothing

        // /compact: always.
        var (_, asked) = await new ContextCompactor(client).CompactAsync(conversation, inUse, 10_000, alwaysSummarize: true, default);
        Assert.True(asked.Changed);
    }

    [Fact]
    public void The_chat_says_why_it_left_the_context_as_it_is()
    {
        var (line, color) = Maxwell.App.Rendering.StreamRenderer.FormatCompaction(
            new CompactionOutcome(false, 85_500, 85_500, 0, 0, Skipped: "compacting would save only ≈9.4k (11%) - not worth it"));
        Assert.Equal("  · context left as it is: compacting would save only ≈9.4k (11%) - not worth it", line);
        Assert.Equal(ConsoleColor.DarkGray, color);
    }

    [Theory]
    [InlineData(null, null, 0.8, 0.4)]
    [InlineData(0.65, null, 0.65, 0.4)]
    [InlineData(0.4, null, 0.4, 0.3)] // always below compactAt
    [InlineData(null, 0.25, 0.8, 0.25)]
    public void The_target_comes_from_agents_json(double? compactAt, double? compactTarget, double expectedAt, double expectedTarget)
    {
        var settings = ContextSettings.From(new Models.AgentConfig { Name = "a", CompactAt = compactAt, CompactTarget = compactTarget }, 100_000);
        Assert.Equal(expectedAt, settings.CompactAt, 3);
        Assert.Equal(expectedTarget, settings.CompactTarget, 3);
    }
}

public sealed class ContextFormatTests
{
    [Theory]
    [InlineData(850, "850")]
    [InlineData(23_400, "23.4k")]
    [InlineData(4_096, "4.1k")]
    [InlineData(32_000, "32k")]
    [InlineData(131_072, "131k")]
    public void Tokens_IsShort(long tokens, string expected) => Assert.Equal(expected, ContextFormat.Tokens(tokens));

    [Fact]
    public void Usage_ShowsThePercentageWhenTheWindowIsKnown()
    {
        Assert.Equal("23.4k / 32.8k (71%)", ContextFormat.Usage(23_400, 32_768));
        Assert.Equal("23.4k", ContextFormat.Usage(23_400, null));
    }

    [Fact]
    public void Describe_SaysWhatCompactionDid()
    {
        Assert.Equal("28.1k → ≈6.3k tokens (6 older turns summarized, last 4 kept)",
            ContextFormat.Describe(new CompactionOutcome(true, 28_100, 6_300, 6, 4)));
        Assert.Equal("3.6k → ≈1.1k tokens (old tool output trimmed)",
            ContextFormat.Describe(new CompactionOutcome(true, 3_600, 1_100, 0, 2)));
    }

    [Fact]
    public void Settings_DefaultAndClamp()
    {
        var defaults = ContextSettings.From(new AgentConfig(), 32_768);
        Assert.Equal((true, 0.8, 4), (defaults.AutoCompact, defaults.CompactAt, defaults.KeepTurns));
        Assert.True(defaults.IsNearlyFull(26_215));
        Assert.False(defaults.IsNearlyFull(26_000));
        Assert.False(defaults.IsNearlyFull(null));
        Assert.False(ContextSettings.From(new AgentConfig(), null).IsNearlyFull(1_000_000));

        var clamped = ContextSettings.From(new AgentConfig { AutoCompact = false, CompactAt = 5, CompactKeepTurns = 0 }, 1000);
        Assert.Equal((false, 0.95, 1), (clamped.AutoCompact, clamped.CompactAt, clamped.KeepTurns));
    }

    [Fact]
    public void Report_SplitsTheHistoryByKind()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, $"{ContextCompactor.SummaryHeader}\n\nsummary"),
            new(ChatRole.Assistant, ContextCompactor.SummaryAcknowledgement),
            new(ChatRole.User, [new TextContent("look"), new TextContent(new string('d', 4000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c", "read", new Dictionary<string, object?> { ["path"] = "x" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c", new string('r', 8000))]),
            new(ChatRole.Assistant, "done"),
        ];

        var report = ContextReport.Build(new ContextSettings(10_000), 5_000, history);

        Assert.True(report.HasSummary);
        Assert.Equal(1, report.UserTurns);
        Assert.Equal(6, report.Messages);
        Assert.Equal(1000, report.AttachmentTokens);
        Assert.InRange(report.ToolTokens, 2000, 2010);
        Assert.InRange(report.ConversationTokens, 1, 100);
    }
}
