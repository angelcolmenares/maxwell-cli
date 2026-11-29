using System.Text.Json;
using System.Threading.Channels;
using Maxwell.Agents.Tools;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Tests;

public sealed class ToolActivityTests
{
    [Fact]
    public void Summarize_prefers_the_primary_argument()
    {
        Assert.Equal("git status", ToolCallFormatting.Summarize(Args(("command", "git status"), ("timeout", 30))));
        Assert.Equal("src/a.cs", ToolCallFormatting.Summarize(Args(("path", "src/a.cs"), ("offset", 10))));
    }

    [Fact]
    public void Summarize_falls_back_to_the_only_argument_or_key_value_pairs()
    {
        Assert.Equal("hello", ToolCallFormatting.Summarize(Args(("text", "hello"))));
        Assert.Equal("a=1, b=x", ToolCallFormatting.Summarize(Args(("a", 1), ("b", "x"))));
        Assert.Equal(string.Empty, ToolCallFormatting.Summarize(Args()));
    }

    [Fact]
    public void Summarize_is_one_short_line()
    {
        var summary = ToolCallFormatting.Summarize(Args(("command", "echo one\n  echo two\r\n" + new string('x', 300))), maxLength: 40);
        Assert.DoesNotContain('\n', summary);
        Assert.StartsWith("echo one echo two", summary);
        Assert.Equal(40, summary.Length);
        Assert.EndsWith("…", summary);
    }

    [Fact]
    public void ToText_unwraps_json_strings()
    {
        Assert.Equal("a\nb", ToolCallFormatting.ToText(JsonSerializer.SerializeToElement("a\nb")));
        Assert.Equal("42", ToolCallFormatting.ToText(JsonSerializer.SerializeToElement(42)));
        Assert.Equal(string.Empty, ToolCallFormatting.ToText(null));
    }

    [Fact]
    public async Task Observed_function_reports_start_and_end_while_passing_the_result_through()
    {
        var (relay, channel) = Relay();
        var tool = new ObservedAIFunction(AIFunctionFactory.Create((string command) => $"ran {command}", "bash"), relay);

        var result = await tool.InvokeAsync(new AIFunctionArguments { ["command"] = "ls -la" });

        Assert.Equal("ran ls -la", ToolCallFormatting.ToText(result));
        var events = Drain(channel);
        var started = Assert.IsType<ToolCallStarted>(events[0]);
        var completed = Assert.IsType<ToolCallCompleted>(events[1]);
        Assert.Equal(("bash", "ls -la"), (started.ToolName, started.Summary));
        Assert.Equal(started.CallId, completed.CallId);
        Assert.True(completed.Succeeded);
        Assert.Equal("ran ls -la", completed.ResultPreview);
    }

    [Fact]
    public async Task Observed_function_reports_failures_and_rethrows()
    {
        var (relay, channel) = Relay();
        var tool = new ObservedAIFunction(
            AIFunctionFactory.Create(string (string path) => throw new FileNotFoundException($"missing {path}"), "read_file"),
            relay);

        await Assert.ThrowsAsync<FileNotFoundException>(async () => await tool.InvokeAsync(new AIFunctionArguments { ["path"] = "x.cs" }));

        var completed = Assert.IsType<ToolCallCompleted>(Drain(channel)[1]);
        Assert.False(completed.Succeeded);
        Assert.Equal("missing x.cs", completed.Error);
    }

    [Fact]
    public async Task Observed_function_treats_a_hook_block_as_a_failure()
    {
        var (relay, channel) = Relay();
        var tool = new ObservedAIFunction(
            AIFunctionFactory.Create(() => "Tool call blocked: no rm -rf please", "bash"),
            relay);

        await tool.InvokeAsync(new AIFunctionArguments());

        var completed = Assert.IsType<ToolCallCompleted>(Drain(channel)[1]);
        Assert.False(completed.Succeeded);
        Assert.Equal("no rm -rf please", completed.Error);
    }

    [Fact]
    public async Task Nothing_is_published_when_no_turn_is_listening()
    {
        var relay = new ToolActivityRelay();
        var tool = new ObservedAIFunction(AIFunctionFactory.Create(() => "ok", "noop"), relay);
        Assert.Equal("ok", ToolCallFormatting.ToText(await tool.InvokeAsync(new AIFunctionArguments())));
    }

    private static (ToolActivityRelay Relay, Channel<StreamEvent> Channel) Relay()
    {
        var channel = Channel.CreateUnbounded<StreamEvent>();
        var relay = new ToolActivityRelay();
        relay.Attach(channel.Writer);
        return (relay, channel);
    }

    private static List<StreamEvent> Drain(Channel<StreamEvent> channel)
    {
        List<StreamEvent> events = [];
        while (channel.Reader.TryRead(out var streamEvent))
        {
            events.Add(streamEvent);
        }

        return events;
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);
}
