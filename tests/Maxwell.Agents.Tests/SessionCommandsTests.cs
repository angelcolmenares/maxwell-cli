using System.Text.Json;
using Maxwell.Agents.Context;
using Maxwell.Agents.Models;
using Maxwell.Agents.Storage;
using Maxwell.Cli;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>Moving a conversation between agents and sessions: /agent, /switch, /fork, --session --agent.</summary>
public sealed class SessionTransferTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-sessions-").FullName;
    private readonly MaxwellPaths _paths;
    private readonly MaxwellSessionService _service;

    public SessionTransferTests()
    {
        _paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));
        Directory.CreateDirectory(_paths.WorkingRoot);
        Directory.CreateDirectory(_paths.HomeMaxwellDir);

        // Nothing here calls a model: context windows are set, so no server is asked for them.
        File.WriteAllText(_paths.ConnectionsFile, JsonSerializer.Serialize(new object[]
        {
            new { name = "local", clientType = "OpenAI", options = new { apiKey = "no-key", endpoint = "http://127.0.0.1:9/v1" } },
            new { name = "claude", clientType = "Anthropic", options = new { apiKey = "sk-test" } },
        }));
        File.WriteAllText(_paths.AgentsFile, JsonSerializer.Serialize(new object[]
        {
            new { name = "Maxwell", connection = "local", model = "qwen", contextWindow = 32768, libraries = false },
            new { name = "Writer", connection = "claude", model = "claude-sonnet-5-5", contextWindow = 200000, libraries = false },
            new { name = "Blind", connection = "local", model = "text-only", contextWindow = 8192, supportsImages = false, libraries = false },
        }));

        _service = new MaxwellSessionService(_paths);
    }

    /// <summary>A saved Maxwell conversation: a prompt with an image, a reply with reasoning, a tool call.</summary>
    private async Task<string> SaveConversationAsync()
    {
        var session = await _service.ResolveAsync(new SessionResolutionRequest { AgentName = "Maxwell" });
        session.Session.SetInMemoryChatHistory(
        [
            new ChatMessage(ChatRole.User, [new TextContent("What's in this chart?"), new DataContent(new byte[] { 1, 2, 3 }, "image/png") { Name = "chart.png" }]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("Let me look at the bars."), new FunctionCallContent("c1", "read", new Dictionary<string, object?> { ["path"] = "data.csv" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "region,amount\nnorth,10")]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("North is the only region.")]),
            new ChatMessage(ChatRole.Assistant, "Sales by region; north has 10."),
        ]);
        session.Record.Turns.Add(new ChatTurnRecord { Role = "user", Content = "What's in this chart?" });
        session.Record.Turns.Add(new ChatTurnRecord { Role = "assistant", Content = "Sales by region; north has 10.", Agent = "Maxwell" });
        session.Record.SerializedThread = await session.Agent.SerializeSessionAsync(session.Session);
        new SessionStore(_paths).SaveRecord(session.ProjectId, session.Record);
        return session.Record.SessionId;
    }

    private static List<ChatMessage> History(ActiveSession session) =>
        session.Session.TryGetInMemoryChatHistory(out var messages) && messages is not null ? messages : [];

    [Fact]
    public async Task AnotherAgent_ContinuesTheSameSession_WithItsConversation()
    {
        var id = await SaveConversationAsync();

        // --session <id> --agent Writer, /agent Writer and /switch <id> Writer all resolve like this.
        var moved = await _service.ResolveAsync(new SessionResolutionRequest { SessionId = id, AgentName = "Writer" });

        Assert.Equal(id, moved.Record.SessionId);
        Assert.False(moved.IsNewSession);
        Assert.Equal(("Writer", "claude", "claude-sonnet-5-5"), (moved.Record.Agent, moved.Record.Connection, moved.Record.Model));
        Assert.Equal(new SessionTransfer("Maxwell", Messages: 4, RemovedReasoning: 2, RemovedImages: 0), moved.Transfer);

        var history = History(moved);
        Assert.Equal(6, history.Count); // 4 kept (the reasoning-only reply is gone) + the handoff pair
        Assert.DoesNotContain(history, m => m.Contents.OfType<TextReasoningContent>().Any());
        Assert.Single(history[0].Contents.OfType<DataContent>()); // Writer takes images
        Assert.Equal("read", history[1].Contents.OfType<FunctionCallContent>().Single().Name);
        Assert.Contains("you, Writer, continue this conversation", history[^2].Text);
        Assert.Contains("written by Maxwell", history[^2].Text);
        Assert.Equal(ChatRole.Assistant, history[^1].Role);

        // The transcript marks the handoff, the index has the new agent, and it was saved right away.
        Assert.Equal("Maxwell → Writer", moved.Record.Turns[^1].Content);
        Assert.Equal(ChatTurnRecord.HandoffRole, moved.Record.Turns[^1].Role);
        Assert.Equal("Writer", Assert.Single(_service.ListSessions()).Agent);

        // Opening it again is an ordinary resume with Writer: no second handoff.
        var resumed = await _service.ResolveAsync(new SessionResolutionRequest { SessionId = id });
        Assert.Null(resumed.Transfer);
        Assert.Equal(6, History(resumed).Count);
    }

    [Fact]
    public async Task AnAgentWithoutImages_GetsANoteInstead()
    {
        var id = await SaveConversationAsync();

        var moved = await _service.ResolveAsync(new SessionResolutionRequest { SessionId = id, AgentName = "Blind" });

        Assert.Equal(1, moved.Transfer!.RemovedImages);
        var first = History(moved)[0];
        Assert.DoesNotContain(first.Contents, c => c is DataContent);
        Assert.Contains("[An image (image/png, chart.png) was here; Blind can't see images.]", first.Text);
    }

    [Fact]
    public async Task Fork_CopiesIntoANewSession_AndLeavesTheOriginal()
    {
        var id = await SaveConversationAsync();

        var same = await _service.ResolveAsync(new SessionResolutionRequest { SessionId = id, Fork = true });
        Assert.NotEqual(id, same.Record.SessionId);
        Assert.True(same.IsNewSession);
        Assert.Equal((id, "Maxwell"), (same.ForkedFrom, same.Record.Agent));
        Assert.Null(same.Transfer); // same agent: copied as is, reasoning included
        Assert.Equal(5, History(same).Count);
        Assert.Equal(2, same.Record.Turns.Count);

        var other = await _service.ResolveAsync(new SessionResolutionRequest { SessionId = id, AgentName = "Writer", Fork = true });
        Assert.Equal("Writer", other.Record.Agent);
        Assert.Equal(4, other.Transfer!.Messages);

        var original = new SessionStore(_paths).LoadRecord(same.ProjectId, id)!;
        Assert.Equal("Maxwell", original.Agent);
        Assert.Equal(2, original.Turns.Count);

        var listed = _service.ListSessions();
        Assert.Equal(3, listed.Count);
        Assert.All(listed.Where(s => s.SessionId != id), s => Assert.Equal(id, s.BranchedFromSessionId));
        Assert.All(listed, s => Assert.Equal(1, _service.CountTurns(s)));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ResolveAsync(new SessionResolutionRequest { SessionId = "session-nope", Fork = true }));
    }

    [Fact]
    public void Transfer_DropsOnlyWhatTheNewModelCantUse()
    {
        var (messages, transfer) = HistoryTransfer.Prepare([], "A", "B", supportsImages: true);
        Assert.Empty(messages); // nothing said yet: no handoff note either
        Assert.Equal(0, transfer.Messages);

        (messages, _) = HistoryTransfer.Prepare(
            [new ChatMessage(ChatRole.User, "hi") { AuthorName = "me" }, new ChatMessage(ChatRole.Assistant, "hello")], "A", "B", supportsImages: false);
        Assert.Equal(["hi", "hello"], messages.Take(2).Select(m => m.Text));
        Assert.Equal("me", messages[0].AuthorName);
        Assert.Equal(4, messages.Count);
    }

    [Fact]
    public void OldIndexEntries_AreClassifiedAndCounted()
    {
        Assert.True(new SessionSummary { Title = "You have been assigned a task by workflow x" }.IsTask);
        Assert.False(new SessionSummary { Title = "You have been assigned a task by workflow x", Origin = SessionOrigins.Chat }.IsTask);
        Assert.True(new SessionSummary { Title = "hello", Origin = SessionOrigins.Task }.IsTask);
        Assert.False(new SessionSummary { Title = "hello" }.IsTask);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public sealed class ChatCommandCompleterTests
{
    private static readonly string[] Agents = ["Maxwell", "Writer", "WorkflowSmith"];
    private static readonly string[] Sessions = ["session-20261225-120451-faade0", "session-20261225-120516-3722eb"];

    private static Maxwell.Agents.Attachments.PathCompletion? Complete(string line) =>
        ChatCommandCompleter.Complete(line, line.Length, () => Agents, () => Sessions);

    [Theory]
    [InlineData("/sw", "/switch ")]
    [InlineData("/ag", "/agent ")]
    [InlineData("/agent Wo", "/agent WorkflowSmith ")]
    [InlineData("/agent wr", "/agent Writer ")]
    [InlineData("/new Max", "/new Maxwell ")]
    [InlineData("/switch session-20261225-1205", "/switch session-20261225-120516-3722eb ")]
    [InlineData("/switch 3 Wr", "/switch 3 Writer ")]
    [InlineData("/sessions a", "/sessions all ")]
    [InlineData("/permissions of", "/permissions off ")]
    public void Completes(string line, string expected)
    {
        var completion = Complete(line)!;
        Assert.True(completion.CanExtend);
        Assert.Equal(expected, line[..completion.ReplaceStart] + completion.RenderCommonPrefix());
    }

    [Fact]
    public void SeveralMatches_ExtendToTheirCommonPrefix_AndListThem()
    {
        var completion = Complete("/agent W")!;
        Assert.Equal(["WorkflowSmith", "Writer"], completion.Candidates.Select(c => c.Name));
        Assert.False(completion.CanExtend); // "W" is all they share

        var commands = Complete("/s")!;
        Assert.Equal(["sessions", "switch"], commands.Candidates.Select(c => c.Name));
    }

    [Theory]
    [InlineData("hello /sw")]          // not at the start: a prompt
    [InlineData("/compact x")]         // takes no argument
    [InlineData("/switch 3 Writer x")] // nothing after the agent
    [InlineData("/zzz")]
    public void NoCompletion(string line) => Assert.Null(Complete(line));

    [Fact]
    public void ReplayedAnswers_AreLabelledWithTheAgentThatGaveThem()
    {
        List<Maxwell.Agents.Models.ChatTurnRecord> turns =
        [
            new() { Role = "user", Content = "a" },
            new() { Role = "assistant", Content = "old reply, no agent recorded" },
            new() { Role = Maxwell.Agents.Models.ChatTurnRecord.HandoffRole, Content = "Maxwell → Writer" },
            new() { Role = "user", Content = "b" },
            new() { Role = "assistant", Content = "new", Agent = "Writer" },
            new() { Role = "assistant", Content = "unrecorded, after the last handoff" },
        ];

        Assert.Equal("Maxwell", ChatConsole.AnsweredBy(turns, 1, "Writer"));
        Assert.Equal("Writer", ChatConsole.AnsweredBy(turns, 4, "Writer"));
        Assert.Equal("Writer", ChatConsole.AnsweredBy(turns, 5, "Writer"));
    }

    [Theory]
    [InlineData("/xyz", true)]
    [InlineData("/swich 2", true)]
    [InlineData("/switch 2", false)]
    [InlineData("/home/me/x.txt is broken", false)] // a path: a prompt
    [InlineData("/tmp is full?", true)]             // reads like a command: "/help" will say so
    [InlineData("hello", false)]
    public void UnknownCommands_AreNotSentAsPrompts(string input, bool unknown) =>
        Assert.Equal(unknown, ChatConsole.IsUnknownCommand(input));
}
