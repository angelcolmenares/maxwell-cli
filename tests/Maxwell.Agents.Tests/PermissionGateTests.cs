using Maxwell.Agents.Permissions;
using Maxwell.Agents.Tools;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Tests;

public sealed class PermissionGateTests
{
    private readonly string _root = Path.GetTempPath();

    [Fact]
    public async Task Allowed_calls_run_without_asking()
    {
        var (tool, inner, prompt) = Gate("bash", new PermissionPolicy(_root));
        Assert.Equal("ran", ToolCallFormatting.ToText(await tool.InvokeAsync(Args("command", "git status"))));
        Assert.Equal(1, inner.Calls);
        Assert.Empty(prompt.Requests);
    }

    [Fact]
    public async Task No_blocks_the_call_and_tells_the_model()
    {
        var (tool, inner, prompt) = Gate("bash", new PermissionPolicy(_root), PermissionAnswer.No);

        var result = ToolCallFormatting.ToText(await tool.InvokeAsync(Args("command", "rm -rf build")));

        Assert.StartsWith("Tool call blocked:", result);
        Assert.Contains("the user said no", result);
        Assert.Equal(0, inner.Calls);
        Assert.Equal("rm -rf build", Assert.Single(prompt.Requests).Subject);
    }

    [Fact]
    public async Task Always_on_bash_saves_the_rule_so_it_is_not_asked_again()
    {
        var policy = new PermissionPolicy(_root);
        var (tool, inner, prompt) = Gate("bash", policy, PermissionAnswer.Always);

        await tool.InvokeAsync(Args("command", "dotnet publish -c Release"));
        await tool.InvokeAsync(Args("command", "dotnet publish -c Debug"));

        Assert.Equal(2, inner.Calls);
        Assert.Single(prompt.Requests);
        Assert.Contains(policy.AllowRules, r => r.Text == "bash(dotnet publish*)");
    }

    [Fact]
    public async Task Always_on_an_edit_accepts_edits_inside_the_project_for_the_session()
    {
        var policy = new PermissionPolicy(_root);
        var (tool, inner, prompt) = Gate("edit", policy, PermissionAnswer.Always);

        await tool.InvokeAsync(Args("path", "src/a.cs"));
        await tool.InvokeAsync(Args("path", "src/b.cs"));

        Assert.True(policy.AcceptEdits);
        Assert.Equal(2, inner.Calls);
        Assert.Single(prompt.Requests);
    }

    [Fact]
    public async Task With_no_one_to_ask_the_call_is_refused_with_instructions()
    {
        var policy = new PermissionPolicy(_root);
        var inner = new FakeTool("write");
        var tool = new PermissionedAIFunction(inner, policy, () => null);

        var result = ToolCallFormatting.ToText(await tool.InvokeAsync(Args("path", "notes.md")));

        Assert.Contains("--allow-all", result);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task Deny_rules_refuse_without_asking()
    {
        var policy = new PermissionPolicy(_root, deny: [PermissionRule.TryParse("bash(git push*)")!]);
        var (tool, inner, prompt) = Gate("bash", policy, PermissionAnswer.Yes);

        var result = ToolCallFormatting.ToText(await tool.InvokeAsync(Args("command", "git push --force")));

        Assert.Contains("bash(git push*)", result);
        Assert.Equal(0, inner.Calls);
        Assert.Empty(prompt.Requests);
    }

    private static (PermissionedAIFunction Tool, FakeTool Inner, FakePrompt Prompt) Gate(
        string name, PermissionPolicy policy, PermissionAnswer answer = PermissionAnswer.No)
    {
        var inner = new FakeTool(name);
        var prompt = new FakePrompt(answer);
        return (new PermissionedAIFunction(inner, policy, () => prompt), inner, prompt);
    }

    private static AIFunctionArguments Args(string key, string value) => new() { [key] = value };

    private sealed class FakeTool(string name) : AIFunction
    {
        public int Calls { get; private set; }

        public override string Name => name;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult<object?>("ran");
        }
    }

    private sealed class FakePrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Requests { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer);
        }
    }
}
