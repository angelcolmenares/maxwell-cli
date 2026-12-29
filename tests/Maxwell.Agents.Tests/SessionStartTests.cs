using System.Text.Json;
using Maxwell.Agents.Models;
using Maxwell.App;
using Maxwell.App.Commands;

namespace Maxwell.Agents.Tests;

/// <summary>-c, -r, --new and what maxwell-cli alone opens in a folder (/sessions start).</summary>
public sealed class SessionStartTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-start-").FullName;
    private readonly MaxwellPaths _paths;

    public SessionStartTests()
    {
        _paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));
        Directory.CreateDirectory(_paths.WorkingRoot);
        Directory.CreateDirectory(_paths.HomeMaxwellDir);
        File.WriteAllText(_paths.ConnectionsFile, JsonSerializer.Serialize(new[]
        {
            new { name = "local", clientType = "OpenAI", options = new { apiKey = "no-key", endpoint = "http://127.0.0.1:9/v1" } },
        }));
        File.WriteAllText(_paths.AgentsFile, JsonSerializer.Serialize(new[] { new { name = "Maxwell", connection = "local", model = "m", contextWindow = 8192 } }));
    }

    [Fact]
    public void The_folder_opens_a_new_chat_until_told_otherwise()
    {
        var service = new MaxwellSessionService(_paths);
        Assert.Equal(StartModes.New, service.GetProjectStartWith());

        service.SetProjectStartWith("LAST");
        Assert.Equal(StartModes.Last, service.GetProjectStartWith());
        service.SetProjectStartWith("ask");
        Assert.Equal(StartModes.Ask, new MaxwellSessionService(_paths).GetProjectStartWith()); // saved

        Assert.Throws<ArgumentException>(() => service.SetProjectStartWith("sometimes"));
    }

    [Fact]
    public async Task Recent_chats_are_the_folders_chats_latest_first_without_tasks()
    {
        var service = new MaxwellSessionService(_paths);
        var store = new Storage.SessionStore(_paths);
        async Task<string> Save(string? origin, int minutesAgo)
        {
            var session = await service.ResolveAsync(new SessionResolutionRequest());
            session.Record.Origin = origin ?? SessionOrigins.Chat;
            session.Record.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo);
            session.Record.Turns.Add(new ChatTurnRecord { Role = "user", Content = "hi" });
            store.SaveRecord(session.ProjectId, session.Record);
            return session.Record.SessionId;
        }

        var older = await Save(null, 60);
        var newer = await Save(null, 5);
        await Save(SessionOrigins.Task, 1); // work's: never "the latest chat"

        Assert.Equal([newer, older], service.RecentChats().Select(s => s.SessionId));
    }

    [Theory]
    [InlineData(new[] { "-c" }, SessionStart.Last)]
    [InlineData(new[] { "--resume" }, SessionStart.Ask)]
    [InlineData(new[] { "--new" }, SessionStart.New)]
    [InlineData(new string[0], null)]
    public async Task The_flags_choose_the_session(string[] args, SessionStart? start)
    {
        MaxwellOptions? parsed = null;
        var exit = await MaxwellCommandLine.Create("test", (o, _) => { parsed = o; return Task.FromResult(0); }).Parse(args).InvokeAsync();
        Assert.Equal(0, exit);
        Assert.Equal(start, parsed!.Start);
    }

    [Theory]
    [InlineData("-c", "-r")]
    [InlineData("-c", "--session", "abc")]
    [InlineData("--new", "-r")]
    [InlineData("-r", "-t", "-p", "x")] // nobody to choose
    public void Only_one_way_to_pick_a_session(params string[] args) =>
        Assert.NotEmpty(MaxwellCommandLine.Create("test", (_, _) => Task.FromResult(0)).Parse(args).Errors);

    [Fact]
    public void The_list_shows_the_recent_chats_and_Enter_takes_the_latest()
    {
        var now = DateTimeOffset.Now;
        var sessions = new List<SessionSummary>
        {
            new() { SessionId = "s1", Title = "arreglar el buscador", Agent = "Coder", UpdatedAt = now.AddMinutes(-10) },
            new() { SessionId = "s2", Title = "convertir los PDF", Agent = "Maxwell", UpdatedAt = now.AddDays(-1).AddHours(-2) },
        };
        var output = new System.Text.StringBuilder();
        string? Pick(params ConsoleKey[] keys)
        {
            output.Clear();
            var queue = new Queue<ConsoleKeyInfo>(keys.Select(k => new ConsoleKeyInfo(k == ConsoleKey.D2 ? '2' : '\0', k, false, false, false)));
            return SessionPicker.Choose(sessions, s => s.SessionId == "s1" ? 12 : 1, now, queue.Dequeue, text => output.Append(text));
        }

        Assert.Equal("s1", Pick(ConsoleKey.Enter));
        Assert.Contains("1. arreglar el buscador", output.ToString());
        Assert.Contains("12 turns  10 min ago", output.ToString());
        Assert.Contains("1 turn   yesterday", output.ToString());
        Assert.Equal("s2", Pick(ConsoleKey.D2, ConsoleKey.Enter));
        Assert.Null(Pick(ConsoleKey.Escape)); // a new session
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
