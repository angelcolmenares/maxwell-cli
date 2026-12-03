using System.Text.Json;
using System.Text.Json.Nodes;
using Maxwell.Agents.Tools;

namespace Maxwell.Agents.Permissions;

public enum PermissionVerdict
{
    Allow,
    Deny,
    Ask,
}

/// <summary>The policy's answer for one tool call.</summary>
/// <param name="Verdict">Run it, refuse it, or ask the user.</param>
/// <param name="Reason">For Deny: which rule refused it.</param>
/// <param name="Subject">What is being judged: the bash command, or the file path (relative when inside the project).</param>
/// <param name="SuggestedRules">For Ask on bash: the allow rules "[a] always" would add (one per command not yet allowed).</param>
public sealed record PermissionCheck(
    PermissionVerdict Verdict,
    string? Reason,
    string Subject,
    IReadOnlyList<string> SuggestedRules);

/// <summary>
/// Decides whether a call to a tool with side effects - <c>bash</c>, <c>write</c>, <c>edit</c> - may run.
///
/// Order: a matching <b>deny</b> rule always refuses; <see cref="AllowAll"/> (<c>--allow-all</c> /
/// <c>/permissions off</c>) lets the rest through; otherwise a call runs when <b>allow</b> rules
/// (or the built-in read-only commands, for bash) cover it, or - for write/edit inside the
/// project - when edits were accepted for the session. Everything else is "ask".
///
/// Rules come from three files:
/// <list type="bullet">
///   <item><c>~/.maxwell/permissions.json</c> - yours, every project (allow + deny);</item>
///   <item><c>~/.maxwell/projects/{ProjectId}/permissions.json</c> - yours, this project; "[a] always" writes here (allow + deny);</item>
///   <item><c>{WorkingDirectory}/.maxwell/permissions.json</c> - shipped with the project: <b>deny rules only</b>.
///   Its allow rules are ignored, so a cloned repository can restrict what agents do but never grant itself permissions.</item>
/// </list>
/// Each file: <c>{ "allow": ["bash(git status*)", "edit(src/**)"], "deny": ["bash(git push*)"] }</c>.
/// </summary>
public sealed class PermissionPolicy
{
    /// <summary>The tools this policy governs; every other tool runs without asking.</summary>
    public static readonly IReadOnlySet<string> GovernedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "write", "edit", "run_workflow", "resume_workflow",
    };

    /// <summary>
    /// The tool name rules use for launching workflows: <c>workflow(sales-report)</c> covers both
    /// run_workflow and resume_workflow for that workflow; <c>workflow</c> alone, every workflow.
    /// </summary>
    public const string WorkflowRuleTool = "workflow";

    public static bool IsWorkflowTool(string tool) =>
        tool.Equals("run_workflow", StringComparison.OrdinalIgnoreCase) || tool.Equals("resume_workflow", StringComparison.OrdinalIgnoreCase);

    /// <summary>For resume_workflow: the workflow a run id belongs to (null when there's no such run).</summary>
    public Func<string, string?>? WorkflowOfRun { get; set; }

    private readonly object _gate = new();
    private readonly List<PermissionRule> _allow = [];
    private readonly List<PermissionRule> _deny = [];
    private readonly string _workingRoot;
    private readonly string? _userProjectFile;

    public PermissionPolicy(
        string workingRoot,
        IEnumerable<PermissionRule>? allow = null,
        IEnumerable<PermissionRule>? deny = null,
        string? userProjectFile = null)
    {
        _workingRoot = Path.GetFullPath(workingRoot);
        _allow.AddRange(allow ?? []);
        _deny.AddRange(deny ?? []);
        _userProjectFile = userProjectFile;
    }

    /// <summary>Skip asking for the rest of the session (deny rules still apply).</summary>
    public bool AllowAll { get; set; }

    /// <summary>write/edit inside the project run without asking for the rest of the session ("[a]" on an edit).</summary>
    public bool AcceptEdits { get; set; }

    /// <summary>Allow rules found in the project's own permissions.json and ignored (see the class remarks).</summary>
    public IReadOnlyList<string> IgnoredProjectAllowRules { get; private init; } = [];

    /// <summary>Lines in the permission files that weren't valid rules.</summary>
    public IReadOnlyList<string> Problems { get; private init; } = [];

    public IReadOnlyList<PermissionRule> AllowRules { get { lock (_gate) return _allow.ToList(); } }
    public IReadOnlyList<PermissionRule> DenyRules { get { lock (_gate) return _deny.ToList(); } }

    /// <summary>Where "[a] always" rules are saved.</summary>
    public string? UserProjectFile => _userProjectFile;

    public static PermissionPolicy Load(MaxwellPaths paths, string projectId)
    {
        var problems = new List<string>();
        var (homeAllow, homeDeny) = ReadFile(paths.HomePermissionsFile, problems);
        var userProjectFile = Path.Combine(paths.GetProjectDir(projectId), "permissions.json");
        var (projectAllow, projectDeny) = ReadFile(userProjectFile, problems);
        var (shippedAllow, shippedDeny) = ReadFile(paths.WorkingPermissionsFile, problems);

        return new PermissionPolicy(paths.WorkingRoot, [.. homeAllow, .. projectAllow], [.. homeDeny, .. projectDeny, .. shippedDeny], userProjectFile)
        {
            IgnoredProjectAllowRules = shippedAllow.Select(r => r.Text).ToList(),
            Problems = problems,
        };
    }

    public PermissionCheck Evaluate(string tool, IReadOnlyDictionary<string, object?> arguments)
    {
        if (!GovernedTools.Contains(tool))
        {
            return new PermissionCheck(PermissionVerdict.Allow, null, string.Empty, []);
        }

        if (IsWorkflowTool(tool))
        {
            var name = tool.Equals("run_workflow", StringComparison.OrdinalIgnoreCase)
                ? Argument(arguments, "name")
                : WorkflowOfRun?.Invoke(Argument(arguments, "runId"));
            return EvaluateWorkflow(name);
        }

        return tool.Equals("bash", StringComparison.OrdinalIgnoreCase)
            ? EvaluateBash(Argument(arguments, "command"))
            : EvaluateFile(tool, Argument(arguments, "path"));
    }

    private PermissionCheck EvaluateWorkflow(string? name)
    {
        // No such workflow/run: nothing would run, and the tool says so.
        if (string.IsNullOrWhiteSpace(name))
        {
            return new PermissionCheck(PermissionVerdict.Allow, null, string.Empty, []);
        }

        name = Workflows.WorkflowParser.IsWorkflowFile(name) ? Path.GetFileNameWithoutExtension(name) : name.Trim();
        lock (_gate)
        {
            if (_deny.FirstOrDefault(r => r.Matches(WorkflowRuleTool, name)) is { } rule)
            {
                return new PermissionCheck(PermissionVerdict.Deny, $"denied by the rule {rule.Text}", name, []);
            }

            if (AllowAll || _allow.Any(r => r.Matches(WorkflowRuleTool, name)))
            {
                return new PermissionCheck(PermissionVerdict.Allow, null, name, []);
            }
        }

        return new PermissionCheck(PermissionVerdict.Ask, null, name, [$"{WorkflowRuleTool}({name})"]);
    }

    private PermissionCheck EvaluateBash(string command)
    {
        var segments = ShellCommand.Split(command);
        List<PermissionRule> allow, deny;
        lock (_gate)
        {
            allow = _allow.ToList();
            deny = _deny.ToList();
        }

        // Judge the whole line too, so "bash(rm -rf /*)" also catches it inside a longer command.
        foreach (var subject in segments.Select(s => s.Text).Append(command.Trim()))
        {
            if (deny.FirstOrDefault(r => r.Matches("bash", subject)) is { } rule)
            {
                return new PermissionCheck(PermissionVerdict.Deny, $"denied by the rule {rule.Text}", command, []);
            }
        }

        if (AllowAll)
        {
            return new PermissionCheck(PermissionVerdict.Allow, null, command, []);
        }

        var notAllowed = segments
            .Where(s => !ShellCommand.IsReadOnly(s) && !allow.Any(r => r.Matches("bash", s.Text)))
            .ToList();

        if (notAllowed.Count == 0)
        {
            return new PermissionCheck(PermissionVerdict.Allow, null, command, []);
        }

        // "Always" only when every command that asks has a safe rule; otherwise saving rules for some
        // of them would still leave this line asking (and an inline script can't have a rule at all).
        var patterns = notAllowed.Select(ShellCommand.SuggestPattern).ToList();
        var suggested = patterns.Any(p => p is null) ? [] : patterns.Select(p => $"bash({p})").Distinct().ToList();
        return new PermissionCheck(PermissionVerdict.Ask, null, command, suggested);
    }

    private PermissionCheck EvaluateFile(string tool, string path)
    {
        string fullPath;
        try
        {
            fullPath = ToolPaths.Resolve(_workingRoot, path);
        }
        catch (Exception)
        {
            return new PermissionCheck(PermissionVerdict.Ask, null, path, []);
        }

        var inside = IsInside(fullPath);
        var subject = inside
            ? Path.GetRelativePath(_workingRoot, fullPath).Replace('\\', '/')
            : fullPath.Replace('\\', '/');

        lock (_gate)
        {
            if (_deny.FirstOrDefault(r => r.Matches(tool, subject)) is { } rule)
            {
                return new PermissionCheck(PermissionVerdict.Deny, $"denied by the rule {rule.Text}", subject, []);
            }

            if (AllowAll || _allow.Any(r => r.Matches(tool, subject)) || (AcceptEdits && inside))
            {
                return new PermissionCheck(PermissionVerdict.Allow, null, subject, []);
            }
        }

        return new PermissionCheck(PermissionVerdict.Ask, null, subject, []);
    }

    /// <summary>Adds allow rules to this policy only, without saving them (a workflow's own rules during its steps).</summary>
    public void AddTemporaryAllowRules(IEnumerable<string> rules)
    {
        lock (_gate)
        {
            _allow.AddRange(rules.Select(PermissionRule.TryParse).OfType<PermissionRule>().Where(rule => !_allow.Any(existing => existing.Text == rule.Text)));
        }
    }

    /// <summary>Adds allow rules and saves them to this project's user rules file.</summary>
    public void AddAllowRules(IEnumerable<string> rules)
    {
        lock (_gate)
        {
            var added = rules
                .Select(PermissionRule.TryParse)
                .OfType<PermissionRule>()
                .Where(rule => !_allow.Any(existing => existing.Text == rule.Text))
                .ToList();

            if (added.Count == 0)
            {
                return;
            }

            _allow.AddRange(added);
            if (_userProjectFile is null)
            {
                return;
            }

            var root = ReadJson(_userProjectFile) ?? new JsonObject();
            var array = root["allow"] as JsonArray ?? [];
            foreach (var rule in added)
            {
                array.Add(rule.Text);
            }

            root["allow"] = array;
            Directory.CreateDirectory(Path.GetDirectoryName(_userProjectFile)!);
            var temp = _userProjectFile + ".tmp";
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _userProjectFile, overwrite: true);
        }
    }

    private bool IsInside(string fullPath)
    {
        var relative = Path.GetRelativePath(_workingRoot, fullPath);
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static string Argument(IReadOnlyDictionary<string, object?> arguments, string name) =>
        arguments.TryGetValue(name, out var value) ? ToolCallFormatting.ToText(value) : string.Empty;

    private static (List<PermissionRule> Allow, List<PermissionRule> Deny) ReadFile(string path, List<string> problems)
    {
        var allow = new List<PermissionRule>();
        var deny = new List<PermissionRule>();
        if (!File.Exists(path))
        {
            return (allow, deny);
        }

        JsonObject? root;
        try
        {
            root = ReadJson(path);
        }
        catch (Exception ex)
        {
            problems.Add($"{path}: {ex.Message}");
            return (allow, deny);
        }

        foreach (var (key, list) in new[] { ("allow", allow), ("deny", deny) })
        {
            if (root?[key] is not JsonArray array)
            {
                continue;
            }

            foreach (var item in array)
            {
                var isText = item?.GetValueKind() == JsonValueKind.String;
                var text = isText ? item!.GetValue<string>() : item?.ToJsonString();
                if (isText && PermissionRule.TryParse(text!) is { } rule)
                {
                    list.Add(rule);
                }
                else
                {
                    problems.Add($"{path}: '{text}' is not a valid rule (expected tool or tool(pattern))");
                }
            }
        }

        return (allow, deny);
    }

    private static JsonObject? ReadJson(string path) =>
        File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject : null;
}
