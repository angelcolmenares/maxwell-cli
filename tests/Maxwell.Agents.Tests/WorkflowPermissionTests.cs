using Maxwell.Agents.Permissions;
using Microsoft.Extensions.AI;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>workflow(name) rules: launching a workflow is governed like bash.</summary>
public sealed class WorkflowPermissionTests
{
    private static PermissionPolicy Policy(string[]? allow = null, string[]? deny = null) => new(
        Path.GetTempPath(),
        (allow ?? []).Select(r => PermissionRule.TryParse(r)!),
        (deny ?? []).Select(r => PermissionRule.TryParse(r)!))
    {
        WorkflowOfRun = runId => runId == "wf-1" ? "sales-report" : null,
    };

    private static Dictionary<string, object?> Run(string name) => new() { ["name"] = name };
    private static Dictionary<string, object?> Resume(string runId) => new() { ["runId"] = runId };

    [Fact]
    public void WithoutARule_ItAsks_AndOffersTheRule()
    {
        var check = Policy().Evaluate("run_workflow", Run("sales-report"));

        Assert.Equal(PermissionVerdict.Ask, check.Verdict);
        Assert.Equal("sales-report", check.Subject);
        Assert.Equal(["workflow(sales-report)"], check.SuggestedRules);
    }

    [Theory]
    [InlineData("workflow(sales-report)", "sales-report", PermissionVerdict.Allow)]
    [InlineData("workflow(sales-report)", "sales-report.yaml", PermissionVerdict.Allow)]
    [InlineData("workflow(sales-*)", "sales-weekly", PermissionVerdict.Allow)]
    [InlineData("workflow", "anything", PermissionVerdict.Allow)]
    [InlineData("workflow(sales-report)", "deploy", PermissionVerdict.Ask)]
    [InlineData("bash", "sales-report", PermissionVerdict.Ask)]
    public void AllowRules_CoverRun(string rule, string name, PermissionVerdict expected)
    {
        Assert.Equal(expected, Policy(allow: [rule]).Evaluate("run_workflow", Run(name)).Verdict);
    }

    [Fact]
    public void Resume_IsJudgedByTheRunsWorkflow()
    {
        var policy = Policy(allow: ["workflow(sales-report)"]);

        Assert.Equal(PermissionVerdict.Allow, policy.Evaluate("resume_workflow", Resume("wf-1")).Verdict);
        Assert.Equal("sales-report", policy.Evaluate("resume_workflow", Resume("wf-1")).Subject);
        Assert.Equal(PermissionVerdict.Allow, Policy().Evaluate("resume_workflow", Resume("wf-nope")).Verdict); // nothing would run
    }

    [Fact]
    public void Deny_Wins_EvenWithAllowAll()
    {
        var policy = Policy(allow: ["workflow"], deny: ["workflow(deploy*)"]);
        policy.AllowAll = true;

        var check = policy.Evaluate("run_workflow", Run("deploy-prod"));
        Assert.Equal(PermissionVerdict.Deny, check.Verdict);
        Assert.Contains("workflow(deploy*)", check.Reason);
        Assert.Equal(PermissionVerdict.Allow, policy.Evaluate("run_workflow", Run("report")).Verdict);
    }

    [Fact]
    public async Task WithNoOneToAsk_TheCallIsRefused()
    {
        var ran = false;
        var tool = AIFunctionFactory.Create((string name) => { ran = true; return "ran"; }, name: "run_workflow");
        var gated = new PermissionedAIFunction(tool, Policy(), () => null);

        var result = await gated.InvokeAsync(new AIFunctionArguments { ["name"] = "sales-report" });

        Assert.False(ran);
        Assert.StartsWith("Tool call blocked:", result?.ToString());
    }

    [Fact]
    public async Task Always_SavesTheWorkflowRule()
    {
        var file = Path.Combine(Path.GetTempPath(), $"maxwell-perm-{Guid.NewGuid():N}.json");
        try
        {
            var policy = new PermissionPolicy(Path.GetTempPath(), userProjectFile: file);
            var tool = AIFunctionFactory.Create((string name) => "ran", name: "run_workflow");
            var gated = new PermissionedAIFunction(tool, policy, () => new AlwaysPrompt());

            Assert.Equal("ran", (await gated.InvokeAsync(new AIFunctionArguments { ["name"] = "sales-report" }))?.ToString());
            Assert.Contains("workflow(sales-report)", File.ReadAllText(file));
            Assert.Equal(PermissionVerdict.Allow, policy.Evaluate("run_workflow", Run("sales-report")).Verdict);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private sealed class AlwaysPrompt : IPermissionPrompt
    {
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(PermissionAnswer.Always);
    }
}
