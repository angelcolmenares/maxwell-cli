using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Maxwell.Agents.Permissions;
using Maxwell.Agents.Tools;

namespace Maxwell.Agents.Workflows;

/// <summary>
/// WorkflowSmith's tools: read, write, edit, validate and preview workflow files in the project's
/// <c>.maxwell/workflows/</c> (the default - workflows usually name the project's files) or the
/// user's <c>~/.maxwell/workflows/</c>; plus the agents and workflows there are, to build on.
///
/// A workflow runs commands and agents unattended, so every write and edit is shown to the user and
/// needs a "yes" (no "always"). A project workflow the user approved on write is trusted for its runs
/// - the user saw exactly that file - until it changes. Nothing here runs a workflow: preview_workflow
/// shows what each step would get, and the user (or an agent with run_workflow) runs it.
/// With nobody to ask (<c>maxwell-cli work</c>), writes refuse unless the session has --allow-all.
/// </summary>
public sealed partial class WorkflowAuthoringTools(
    MaxwellSessionService service,
    Func<IPermissionPrompt?> prompt,
    Func<bool> allowAll)
{
    private const string ScopeDescription =
        "\"project\" (this project's .maxwell/workflows - the default) or \"home\" (the user's own, ~/.maxwell/workflows, every project).";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")]
    private static partial Regex NamePattern();

    private MaxwellPaths Paths => service.Paths;

    [Description("List the workflows there are (both folders), with their steps, inputs, and whether each can run.")]
    public string ListWorkflows() => new WorkflowAgentTools(service, new ToolActivityRelay()).ListWorkflows();

    [Description(
        "List the agents a workflow step can use (agents.json): name, tool profile, and the first line of " +
        "their instructions - what they're for.")]
    public string ListAgents()
    {
        var agents = service.LoadAgents();
        if (agents.Count == 0)
        {
            return "No agents are defined.";
        }

        var config = new Storage.MaxwellConfigRepository(Paths);
        var builder = new StringBuilder();
        foreach (var agent in agents)
        {
            // The first plain line says what the agent is for; a "# Writer" heading usually just repeats its name.
            var lines = config.LoadInstructions(agent.Name).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var purpose = lines.FirstOrDefault(l => !l.StartsWith('#'))
                          ?? lines.Select(l => l.TrimStart('#').Trim()).FirstOrDefault(l => l.Length > 0);
            builder.AppendLine($"- {agent.Name} (tools: {agent.ToolProfile ?? "Filesystem"})" +
                               (purpose is null ? string.Empty : $" - {Shorten(purpose, 160)}"));
        }

        return builder.ToString().TrimEnd();
    }

    [Description("Read a workflow file's full text, to review or edit it.")]
    public string ReadWorkflow(
        [Description("The workflow's name (its file name without .yaml), e.g. \"sales-report\".")] string name,
        [Description(ScopeDescription)] string scope = "project")
    {
        if (Resolve(name, scope, out var path) is { } error)
        {
            return error;
        }

        return File.Exists(path)
            ? $"{Display(path)}:\n{File.ReadAllText(path)}"
            : $"Error: {Display(path)} doesn't exist. list_workflows shows the workflows there are.";
    }

    [Description(
        "Create or overwrite a workflow file (YAML). The user sees the whole file and must approve it. It's " +
        "checked first: a file that doesn't parse isn't written - fix what it reports and try again. After " +
        "writing, anything that would still stop it from running (a missing agent or library, a bad reference) " +
        "is reported.")]
    public async Task<string> WriteWorkflow(
        [Description("The workflow's name: lowercase words with hyphens, e.g. \"sales-report\". It becomes <name>.yaml.")]
        string name,
        [Description("The complete YAML file.")] string content,
        [Description(ScopeDescription)] string scope = "project",
        CancellationToken cancellationToken = default)
    {
        if (Resolve(name, scope, out var path) is { } error)
        {
            return error;
        }

        var (workflow, problem) = WorkflowParser.Parse(path, content, ScopeOf(scope));
        if (workflow is null)
        {
            return $"Not written - the file doesn't load: {problem}";
        }

        var approval = await ApproveAsync(
            new PermissionRequest("write", path, new Dictionary<string, object?> { ["content"] = content }, [], OutsideProject: false, OfferAlways: false),
            "write", cancellationToken);
        if (approval is not null)
        {
            return approval;
        }

        Save(path, content, workflow);
        return $"Wrote {Display(path)}.\n{Report(workflow)}";
    }

    [Description(
        "Change part of a workflow file: replaces oldText (which must appear exactly once) with newText. The " +
        "user sees the change and must approve it. The result must still load.")]
    public async Task<string> EditWorkflow(
        [Description("The workflow's name.")] string name,
        [Description("The exact text to replace; it must appear exactly once in the file.")] string oldText,
        [Description("The new text.")] string newText,
        [Description(ScopeDescription)] string scope = "project",
        CancellationToken cancellationToken = default)
    {
        if (Resolve(name, scope, out var path) is { } error)
        {
            return error;
        }

        if (!File.Exists(path))
        {
            return $"Error: {Display(path)} doesn't exist; use write_workflow to create it.";
        }

        var original = File.ReadAllText(path);
        var at = oldText.Length == 0 ? -1 : original.IndexOf(oldText, StringComparison.Ordinal);
        if (at < 0)
        {
            return "Error: oldText wasn't found in the file. read_workflow shows its current text; copy the part to change exactly.";
        }

        if (original.IndexOf(oldText, at + 1, StringComparison.Ordinal) >= 0)
        {
            return "Error: oldText appears more than once; include more of the surrounding text so it's unique.";
        }

        var content = original[..at] + newText + original[(at + oldText.Length)..];
        var (workflow, problem) = WorkflowParser.Parse(path, content, ScopeOf(scope));
        if (workflow is null)
        {
            return $"Not changed - the result wouldn't load: {problem}";
        }

        var approval = await ApproveAsync(
            new PermissionRequest("edit", path, new Dictionary<string, object?> { ["oldText"] = oldText, ["newText"] = newText }, [], OutsideProject: false, OfferAlways: false),
            "change", cancellationToken);
        if (approval is not null)
        {
            return approval;
        }

        Save(path, content, workflow);
        return $"Changed {Display(path)}.\n{Report(workflow)}";
    }

    [Description(
        "Check a workflow the way Maxwell does before step 1: the file loads, its agents and libraries exist " +
        "(project libraries approved), every {{...}} refers to something available at that point, permission " +
        "rules parse. Don't call a workflow ready until this says so.")]
    public string ValidateWorkflow(
        [Description("The workflow's name.")] string name,
        [Description(ScopeDescription)] string scope = "project")
    {
        if (Load(name, scope, out var workflow) is { } error)
        {
            return error;
        }

        return Report(workflow!);
    }

    [Description(
        "Show what each step of a workflow would get with these inputs - the agent's task text, the library's " +
        "arguments, the command - without running anything. Earlier steps' results show as <result of id>. " +
        "Use it to check the templates read right.")]
    public string PreviewWorkflow(
        [Description("The workflow's name.")] string name,
        [Description("Example inputs as name → value; required inputs left out show as <name>.")]
        Dictionary<string, string>? inputs = null,
        [Description(ScopeDescription)] string scope = "project")
    {
        if (Load(name, scope, out var workflow) is { } error)
        {
            return error;
        }

        var given = inputs ?? [];
        string? Resolve(string reference) => reference.Split('.') switch
        {
            ["inputs", var input] => given.FirstOrDefault(g => string.Equals(g.Key, input, StringComparison.OrdinalIgnoreCase)).Value
                                     ?? workflow!.Inputs.FirstOrDefault(i => string.Equals(i.Name, input, StringComparison.OrdinalIgnoreCase))?.Default
                                     ?? $"<{input}>",
            ["steps", var id, "result"] => $"<result of {id}>",
            ["steps", var id, "outcome"] => $"<outcome of {id}>",
            ["run", "id"] => "<run id>",
            ["workflow", "name"] => workflow!.Name,
            ["failure", var key] => $"<failure {key}>",
            _ => $"<unknown {reference}>",
        };

        var builder = new StringBuilder();
        var position = 0;
        foreach (var step in workflow!.Steps)
        {
            builder.AppendLine($"{++position}. {step.Id} - {step.Kind.ToString().ToLowerInvariant()}" +
                               (step.Retries > 0 ? $", retries {step.Retries}" : string.Empty) +
                               (step.When is { } when ? $" - only when {when}" : string.Empty));
            if (step.Skill is { } skill)
            {
                builder.AppendLine($"   with the skill {skill}" +
                                   (service.FindAgentSkill(step.Agent!, skill) is null ? $" (NOT FOUND for {step.Agent})" : " (its SKILL.md is added to the task)"));
            }

            if (step.Outcomes.Count > 0)
            {
                builder.AppendLine($"   decides: {string.Join("; ", step.Outcomes.Select(o => o.Criterion is null ? o.Name : $"{o.Name} = {o.Criterion}"))}" +
                                   (step.Kind == WorkflowStepKind.Agent ? " (given with complete_task)" : " (the last line of its output)"));
            }

            switch (step.Kind)
            {
                case WorkflowStepKind.Agent:
                    builder.AppendLine($"   {step.Agent} gets the task:");
                    builder.AppendLine(Indent(WorkflowTemplate.Render(step.Task!, Resolve), "     "));
                    break;
                case WorkflowStepKind.Library:
                    builder.AppendLine($"   runs {step.Library} with arguments: " +
                                       (step.Args.Count == 0 ? "(none)" : string.Join(" ", step.Args.Select(a => $"[{WorkflowTemplate.Render(a, Resolve)}]"))));
                    break;
                default:
                    builder.AppendLine("   runs (bash; each value arrives as one word):");
                    builder.AppendLine(Indent(WorkflowTemplate.Render(step.Run!, Resolve), "     "));
                    break;
            }
        }

        if (workflow.OnFailure is { } failure)
        {
            builder.AppendLine("On failure:" +
                               (failure.Diagnose is not null ? $" {failure.Diagnose} diagnoses;" : string.Empty) +
                               (failure.Notify is { } notify
                                   ? notify.Library is not null
                                       ? $" alert: {notify.Library} {string.Join(" ", notify.Args.Select(a => $"[{WorkflowTemplate.Render(a, Resolve)}]"))}"
                                       : $" alert: {WorkflowTemplate.Render(notify.Run!, Resolve).ReplaceLineEndings(" ")}"
                                   : string.Empty));
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>Whether it can run (agents, libraries, references, approval), and how to run it.</summary>
    private string Report(WorkflowDefinition workflow)
    {
        var runner = new WorkflowRunner(service);
        var placeholders = workflow.Inputs.Where(i => i.Required).ToDictionary(i => i.Name, _ => "x");
        var problems = runner.Check(workflow, placeholders).Problems.ToList();
        if (runner.TrustStatus(workflow) != Libraries.LibraryTrustStore.Status.Trusted)
        {
            problems.Add($"the user must approve this version before it runs (`maxwell-cli workflow trust {workflow.Name}`, or the prompt at `workflow run`)");
        }

        var notes = WorkflowValidator.Notes(workflow);
        var noteText = notes.Count == 0 ? string.Empty : $"\nNote: {string.Join("; ", notes)}";
        if (problems.Count > 0)
        {
            return $"It can't run yet:\n- {string.Join("\n- ", problems)}{noteText}";
        }

        var inputs = string.Concat(workflow.Inputs.Where(i => i.Required).Select(i => $" -i {i.Name}=..."));
        return $"OK: {workflow.Steps.Count} step{(workflow.Steps.Count == 1 ? "" : "s")} ({string.Join(" → ", workflow.Steps.Select(s => s.Id))}), ready to run: " +
               $"`maxwell-cli workflow run {workflow.Name}{inputs}` (or ask an agent to run it).{noteText}";
    }

    private string? Load(string name, string scope, out WorkflowDefinition? workflow)
    {
        workflow = null;
        if (Resolve(name, scope, out var path) is { } error)
        {
            return error;
        }

        if (!File.Exists(path))
        {
            return $"Error: {Display(path)} doesn't exist.";
        }

        (workflow, var problem) = WorkflowParser.Parse(path, File.ReadAllText(path), ScopeOf(scope));
        return workflow is null ? $"It doesn't load: {problem}" : null;
    }

    /// <summary>Null when the user approved (or --allow-all); otherwise the message for the model.</summary>
    private async Task<string?> ApproveAsync(PermissionRequest request, string verb, CancellationToken cancellationToken)
    {
        if (allowAll())
        {
            return null;
        }

        if (prompt() is not { } ask)
        {
            return $"Not done: there's no user here to approve it (each workflow {verb} needs their OK). " +
                   "Tell them; they can do this from the chat with WorkflowSmith.";
        }

        var answer = await ask.AskAsync(request, cancellationToken);
        return answer == PermissionAnswer.No
            ? $"Not done: the user said no to this {verb}. Ask them what to change rather than retrying the same thing."
            : null;
    }

    private void Save(string path, string content, WorkflowDefinition workflow)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);

        // The user has just seen and approved this exact file: it's approved to run, until it changes.
        if (workflow.Scope == WorkflowScope.Project)
        {
            new WorkflowRunner(service).Approve(workflow);
        }
    }

    /// <summary>The workflow file's path in the scope's folder (an existing .yml is kept); an error for bad names or scopes.</summary>
    private string? Resolve(string name, string scope, out string path)
    {
        path = string.Empty;
        if (scope is not ("home" or "project"))
        {
            return $"Error: scope must be \"project\" or \"home\", not \"{scope}\".";
        }

        name = name.Trim();
        if (WorkflowParser.IsWorkflowFile(name))
        {
            name = Path.GetFileNameWithoutExtension(name);
        }

        if (!NamePattern().IsMatch(name))
        {
            return $"Error: '{name}' isn't a workflow name: use lowercase letters, digits and hyphens, e.g. \"sales-report\" (no folders, no extension needed).";
        }

        var directory = ScopeOf(scope) == WorkflowScope.Home ? Paths.HomeWorkflowsDir : Paths.WorkingWorkflowsDir;
        var yml = Path.Combine(directory, name + ".yml");
        path = File.Exists(yml) ? yml : Path.Combine(directory, name + ".yaml");
        return null;
    }

    private static WorkflowScope ScopeOf(string scope) => scope == "home" ? WorkflowScope.Home : WorkflowScope.Project;

    private string Display(string path) =>
        path.StartsWith(Paths.WorkingRoot, StringComparison.Ordinal) ? Path.GetRelativePath(Paths.WorkingRoot, path) : path;

    private static string Indent(string text, string prefix) =>
        string.Join('\n', text.TrimEnd().Split('\n').Select(l => prefix + l.TrimEnd('\r')));

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
