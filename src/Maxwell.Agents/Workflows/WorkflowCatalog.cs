namespace Maxwell.Agents.Workflows;

/// <summary>
/// The workflows in <c>~/.maxwell/workflows/</c> and <c>{WorkingDirectory}/.maxwell/workflows/</c>
/// (<c>*.yaml</c> / <c>*.yml</c>, top level). A project workflow replaces a home one with the same name,
/// as with libraries and skills.
/// </summary>
public sealed class WorkflowCatalog(IReadOnlyList<WorkflowDefinition> workflows, IReadOnlyList<WorkflowProblem> problems)
{
    public IReadOnlyList<WorkflowDefinition> Workflows { get; } = workflows;
    public IReadOnlyList<WorkflowProblem> Problems { get; } = problems;

    public static WorkflowCatalog Load(MaxwellPaths paths) => Load(paths.HomeWorkflowsDir, paths.WorkingWorkflowsDir);

    public static WorkflowCatalog Load(string homeDir, string projectDir)
    {
        var byName = new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<WorkflowProblem>();

        foreach (var (dir, scope) in new[] { (homeDir, WorkflowScope.Home), (projectDir, WorkflowScope.Project) })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir).Where(WorkflowParser.IsWorkflowFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var (workflow, problem) = WorkflowParser.Parse(file, File.ReadAllText(file), scope);
                    if (workflow is not null)
                    {
                        byName[workflow.Name] = workflow;
                    }
                    else
                    {
                        problems.Add(new WorkflowProblem(file, problem!));
                    }
                }
                catch (IOException ex)
                {
                    problems.Add(new WorkflowProblem(file, $"can't read it: {ex.Message}"));
                }
            }
        }

        return new WorkflowCatalog(byName.Values.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList(), problems);
    }

    /// <summary>Finds a workflow by name (with or without .yaml); otherwise says why not.</summary>
    public WorkflowDefinition? Find(string name, out string? problem)
    {
        var bare = WorkflowParser.IsWorkflowFile(name) ? Path.GetFileNameWithoutExtension(name) : name;
        var workflow = Workflows.FirstOrDefault(w => string.Equals(w.Name, bare, StringComparison.OrdinalIgnoreCase));
        if (workflow is not null)
        {
            problem = null;
            return workflow;
        }

        var broken = Problems.FirstOrDefault(p => string.Equals(Path.GetFileNameWithoutExtension(p.FullPath), bare, StringComparison.OrdinalIgnoreCase));
        problem = broken is not null
            ? $"Workflow '{bare}' can't be loaded: {broken.Reason} ({broken.FullPath})"
            : Workflows.Count == 0
                ? $"No workflow named '{bare}'. Workflows are .yaml files in ~/.maxwell/workflows/ or ./.maxwell/workflows/."
                : $"No workflow named '{bare}'. Known: {string.Join(", ", Workflows.Select(w => w.Name))}.";
        return null;
    }
}
