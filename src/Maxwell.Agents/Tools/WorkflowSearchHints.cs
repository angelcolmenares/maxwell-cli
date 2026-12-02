using Maxwell.Agents.Tools.Search;

namespace Maxwell.Agents.Tools;

/// <summary>
/// Search hints for list_workflows / run_workflow / resume_workflow (see <see cref="TaskBoardSearchHints"/>
/// for the rules of thumb). Users say "pipeline", "process", "job" for what Maxwell calls a workflow.
/// </summary>
public static class WorkflowSearchHints
{
    public static IReadOnlyDictionary<string, ToolSearchHints> All { get; } =
        new Dictionary<string, ToolSearchHints>(StringComparer.OrdinalIgnoreCase)
        {
            ["list_workflows"] = new()
            {
                Keywords = ["workflows", "pipelines", "available", "which", "defined"],
                Phrases = ["list workflows", "what workflows", "which workflows", "available workflows", "show workflows"],
            },
            ["run_workflow"] = new()
            {
                Keywords = ["workflow", "pipeline", "launch", "execute", "start", "trigger", "process"],
                Phrases = ["run a workflow", "run the workflow", "start a workflow", "execute a workflow", "run the pipeline"],
            },
            ["resume_workflow"] = new()
            {
                Keywords = ["resume", "continue", "rerun", "retry", "restart", "failed run"],
                Phrases = ["resume a workflow", "resume the workflow", "continue the workflow", "rerun the failed step"],
            },
        };
}
