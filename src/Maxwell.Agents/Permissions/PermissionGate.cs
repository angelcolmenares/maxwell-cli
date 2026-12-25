using System.Text.Json;
using Maxwell.Agents.Tools;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Permissions;

/// <summary>What the user is asked about a tool call the rules don't settle.</summary>
/// <param name="Tool">bash, write, edit, run_workflow or resume_workflow.</param>
/// <param name="Subject">The command, the file path (relative when inside the project), or the workflow's name.</param>
/// <param name="Arguments">The call's arguments (for previews: the content to write, the text an edit replaces).</param>
/// <param name="SuggestedRules">For bash and workflows: the allow rules "[a] always" would save.</param>
/// <param name="OutsideProject">For write/edit: the file is outside the working directory ("[a]" doesn't apply then).</param>
/// <param name="OfferAlways">False when only yes/no makes sense - e.g. LibrarySmith writing a script other agents will run.</param>
public sealed record PermissionRequest(
    string Tool,
    string Subject,
    IReadOnlyDictionary<string, object?> Arguments,
    IReadOnlyList<string> SuggestedRules,
    bool OutsideProject,
    bool OfferAlways = true)
{
    /// <summary>For bash: the folder the command runs in, when that's outside the project and its extra folders.</summary>
    public string? Directory { get; init; }
}

public enum PermissionAnswer
{
    No,
    Yes,

    /// <summary>bash: save <see cref="PermissionRequest.SuggestedRules"/>; write/edit: accept edits for the session.</summary>
    Always,
}

/// <summary>Asks the user about a tool call (the chat prompts on the console).</summary>
public interface IPermissionPrompt
{
    Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Puts <see cref="PermissionPolicy"/> in front of a tool: allowed calls run, denied ones return a
/// "Tool call blocked: ..." message to the model (shown as ✗ in the CLI), and the rest are put to
/// the user through <see cref="IPermissionPrompt"/>. With no one to ask (<c>maxwell-cli work</c>),
/// those are refused too, with instructions for the user.
///
/// Wraps the tool inside the hook wrapper, so it judges the arguments after hooks rewrote them:
/// <c>ObservedAIFunction(HookedAIFunction(PermissionedAIFunction(tool)))</c>.
/// </summary>
internal sealed class PermissionedAIFunction(AIFunction inner, PermissionPolicy policy, Func<IPermissionPrompt?> prompt) : AIFunction
{
    public override string Name => inner.Name;

    public override string Description => inner.Description;

    public override JsonElement JsonSchema => inner.JsonSchema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, object?>(arguments, StringComparer.Ordinal);
        var check = policy.Evaluate(inner.Name, args);

        switch (check.Verdict)
        {
            case PermissionVerdict.Deny:
                return $"{ToolCallFormatting.BlockedPrefix} {check.Reason}. Don't retry it; do the task another way or tell the user.";

            case PermissionVerdict.Ask:
                var ask = prompt();
                if (ask is null)
                {
                    return $"{ToolCallFormatting.BlockedPrefix} not allowed by the user's permission rules, and there's no one " +
                           "here to ask. The user can allow it with a rule in ~/.maxwell/permissions.json or run with --allow-all. " +
                           "Do the task another way if you can, otherwise report what you needed.";
                }

                var request = new PermissionRequest(
                    inner.Name,
                    check.Subject,
                    args,
                    check.SuggestedRules,
                    OutsideProject: !inner.Name.Equals("bash", StringComparison.OrdinalIgnoreCase) &&
                                    !PermissionPolicy.IsWorkflowTool(inner.Name) &&
                                    !policy.IsInWorkArea(check.Subject))
                {
                    Directory = check.Directory,
                };

                var answer = await ask.AskAsync(request, cancellationToken);
                switch (answer)
                {
                    case PermissionAnswer.No:
                        return $"{ToolCallFormatting.BlockedPrefix} the user said no. Don't retry it; ask them, or do the task another way.";

                    case PermissionAnswer.Always when inner.Name.Equals("bash", StringComparison.OrdinalIgnoreCase) ||
                                                      PermissionPolicy.IsWorkflowTool(inner.Name):
                        policy.AddAllowRules(check.SuggestedRules);
                        break;

                    case PermissionAnswer.Always when !request.OutsideProject:
                        policy.AcceptEdits = true;
                        break;
                }

                break;
        }

        return await inner.InvokeAsync(arguments, cancellationToken);
    }
}
