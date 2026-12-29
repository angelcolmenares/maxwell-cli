using System.Text.Json;
using Maxwell.App.Commands;

namespace Maxwell.Agents.Tests;

/// <summary>Each folder's default agent: chosen once, kept in your home, used when --agent isn't given.</summary>
public sealed class ProjectDefaultAgentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-default-agent-").FullName;
    private readonly MaxwellPaths _paths;

    public ProjectDefaultAgentTests()
    {
        _paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));
        Directory.CreateDirectory(_paths.WorkingRoot);
        Directory.CreateDirectory(_paths.HomeMaxwellDir);
        File.WriteAllText(_paths.ConnectionsFile, JsonSerializer.Serialize(new[]
        {
            new { name = "local", clientType = "OpenAI", options = new { apiKey = "no-key", endpoint = "http://127.0.0.1:9/v1" } },
        }));
        File.WriteAllText(_paths.AgentsFile, JsonSerializer.Serialize(new[]
        {
            new { name = "Coder", connection = "local", model = "coder", contextWindow = 8192 },
            new { name = "Maxwell", connection = "local", model = "m", contextWindow = 8192 },
            new { name = "AgentSmith", connection = "local", model = "m", contextWindow = 8192 },
        }));
    }

    [Fact]
    public void The_choices_put_Maxwell_first_and_leave_out_the_specialized_agents()
    {
        var names = new MaxwellSessionService(_paths).DefaultAgentChoices().Select(a => a.Name).ToList();
        Assert.Equal("Maxwell", names[0]);
        Assert.Contains("Coder", names);
        Assert.DoesNotContain("AgentSmith", names);
        Assert.DoesNotContain("LibrarySmith", names); // seeded by Maxwell, also specialized
    }

    [Fact]
    public async Task A_new_chat_uses_the_default_then_Maxwell_and_agent_or_a_resumed_session_win()
    {
        var service = new MaxwellSessionService(_paths);
        Assert.Null(service.GetProjectDefaultAgent());
        Assert.Equal("Maxwell", (await service.ResolveAsync(new SessionResolutionRequest())).Record.Agent);

        Assert.Equal("Coder", service.SetProjectDefaultAgent("coder")); // the name as in agents.json
        var withDefault = await service.ResolveAsync(new SessionResolutionRequest());
        Assert.Equal("Coder", withDefault.Record.Agent);
        Assert.Equal("Maxwell", (await service.ResolveAsync(new SessionResolutionRequest { AgentName = "Maxwell" })).Record.Agent);

        // Kept in your home, not in the project folder (which may be in git).
        var settings = Path.Combine(_paths.GetProjectDir(service.GetProjectId()), "settings.json");
        Assert.Contains("\"defaultAgent\": \"Coder\"", File.ReadAllText(settings));
        Assert.DoesNotContain("Coder", File.ReadAllText(_paths.WorkingProjectFile));

        Assert.Throws<InvalidOperationException>(() => service.SetProjectDefaultAgent("Nobody"));
    }

    [Fact]
    public async Task A_default_no_longer_in_agents_json_falls_back_to_Maxwell_and_says_so()
    {
        var service = new MaxwellSessionService(_paths);
        var settings = _paths.GetProjectSettingsFile(service.GetProjectId());
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "{ \"defaultAgent\": \"Ghost\" }");

        Assert.Equal("Maxwell", (await service.ResolveAsync(new SessionResolutionRequest())).Record.Agent);
        Assert.Equal("Ghost", service.MissingDefaultAgent);

        File.WriteAllText(settings, "not json");
        Assert.Null(service.GetProjectDefaultAgent()); // a broken file: as if nothing was chosen
    }

    private static string? Pick(params ConsoleKeyInfo[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys);
        var agents = new[] { new Models.AgentConfig { Name = "Maxwell", Model = "m" }, new Models.AgentConfig { Name = "Coder", Model = "c" } };
        return AgentPicker.Choose(agents, "Which?", null, queue.Dequeue, _ => { });
    }

    private static ConsoleKeyInfo Key(char c) => new(c, c == '\r' ? ConsoleKey.Enter : ConsoleKey.D0, false, false, false);
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Esc = new('\x1b', ConsoleKey.Escape, false, false, false);
    private static readonly ConsoleKeyInfo Back = new('\b', ConsoleKey.Backspace, false, false, false);

    [Fact]
    public void The_picker_takes_a_number_Enter_for_the_first_Esc_for_not_now()
    {
        Assert.Equal("Coder", Pick(Key('2'), Enter));
        Assert.Equal("Maxwell", Pick(Enter));
        Assert.Null(Pick(Esc));
        Assert.Equal("Coder", Pick(Key('9'), Enter, Key('2'), Enter)); // out of range: asked again
        Assert.Equal("Maxwell", Pick(Key('2'), Back, Key('1'), Enter));
        Assert.Equal("Coder", Pick(Key('x'), Key('2'), Enter)); // not a digit: ignored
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
