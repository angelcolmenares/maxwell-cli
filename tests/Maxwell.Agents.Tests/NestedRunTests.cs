using System.Text.Json;
using Maxwell.Agents.Models;
using Maxwell.App;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>Maxwell started by one of its own agents: marked, filed as a task session, one level only.</summary>
public sealed class NestedRunTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-nested-").FullName;

    private static NestedRun From(string? depth, string? parent = null) =>
        NestedRun.FromEnvironment(name => name == NestedRun.DepthVariable ? depth : name == NestedRun.ParentSessionVariable ? parent : null);

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("abc", 0)]
    [InlineData("-3", 0)]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    public void TheDepth_ComesFromTheEnvironment(string? value, int depth) => Assert.Equal(depth, From(value).Depth);

    [Fact]
    public void OneLevel_IsAllowed_TwoAreNot()
    {
        Assert.Same(NestedRun.TopLevel, From(null, "session-ignored"));
        Assert.Null(From(null).Refusal());

        var child = From("1", "session-parent");
        Assert.Equal((true, "session-parent"), (child.IsNested, child.ParentSessionId));
        Assert.Null(child.Refusal());

        Assert.Contains("only 1 level deep", From("2").Refusal());
    }

    [Theory]
    [InlineData(MaxwellCommand.Chat, WorkflowAction.List, true)]
    [InlineData(MaxwellCommand.Work, WorkflowAction.List, true)]
    [InlineData(MaxwellCommand.Workflow, WorkflowAction.Run, true)]
    [InlineData(MaxwellCommand.Workflow, WorkflowAction.Resume, true)]
    [InlineData(MaxwellCommand.Workflow, WorkflowAction.Show, false)]
    [InlineData(MaxwellCommand.Tasks, WorkflowAction.List, false)]
    [InlineData(MaxwellCommand.Libraries, WorkflowAction.List, false)]
    public void TheLimit_AppliesToWhatRunsAgents(MaxwellCommand command, WorkflowAction action, bool runsAgents) =>
        Assert.Equal(runsAgents, MaxwellHost.RunsAgents(new MaxwellOptions { Command = command, WorkflowAction = action }));

    [Fact]
    public async Task ANestedMaxwell_FilesItsSessionsAsTasks_LinkedToTheParent()
    {
        var paths = new MaxwellPaths(homeRoot: Path.Combine(_root, "home"), workingRoot: Path.Combine(_root, "work"));
        Directory.CreateDirectory(paths.WorkingRoot);
        Directory.CreateDirectory(paths.HomeMaxwellDir);
        File.WriteAllText(paths.ConnectionsFile, JsonSerializer.Serialize(new[]
        {
            new { name = "local", clientType = "OpenAI", options = new { apiKey = "no-key", endpoint = "http://127.0.0.1:9/v1" } },
        }));
        File.WriteAllText(paths.AgentsFile, JsonSerializer.Serialize(new[] { new { name = "Maxwell", connection = "local", model = "m", contextWindow = 8192 } }));

        var top = await new MaxwellSessionService(paths).ResolveAsync(new SessionResolutionRequest());
        Assert.Equal((SessionOrigins.Chat, null), (top.Record.Origin, top.Record.ParentSessionId));

        var nested = new MaxwellSessionService(paths) { Nesting = new NestedRun(1, "session-parent") };
        var child = await nested.ResolveAsync(new SessionResolutionRequest());
        Assert.Equal((SessionOrigins.Task, "session-parent"), (child.Record.Origin, child.Record.ParentSessionId));

        new Storage.SessionStore(paths).SaveRecord(child.ProjectId, child.Record);
        var listed = Assert.Single(nested.ListSessions());
        Assert.True(listed.IsTask); // out of /sessions, like work's
        Assert.Equal("session-parent", listed.ParentSessionId);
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
