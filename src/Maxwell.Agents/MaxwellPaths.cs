using System.Text;

namespace Maxwell.Agents;

/// <summary>
/// Resolves every path used by Maxwell, per the layout:
///
/// {HomeDirectory}/.maxwell/
///     connections.json
///     agents.json
///     skills/{AgentName}/
///     instructions/{AgentName}.md
///     scripts/                     (libraries: runnable scripts with frontmatter)
///     trusted-libraries.json       (project libraries the user approved)
///     permissions.json             (allow/deny rules for bash, write, edit - every project)
///     projects/{ProjectId}/
///         sessions.json
///         tasks.json
///         {sessionId}.json
///
/// {WorkingDirectory}/.maxwell/
///     project.json
///     skills/{AgentName}/          (optional overrides, merged on top of Home)
///     instructions/{AgentName}.md  (optional overrides, replace the Home version)
///     scripts/                     (project libraries; override Home ones with the same name)
///     permissions.json             (deny rules only - a project can't grant itself permissions)
/// </summary>
public sealed class MaxwellPaths
{
    public string HomeRoot { get; }
    public string WorkingRoot { get; }

    public MaxwellPaths(string? homeRoot = null, string? workingRoot = null)
    {
        HomeRoot = homeRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        WorkingRoot = Path.GetFullPath(workingRoot ?? Directory.GetCurrentDirectory());
    }

    public string HomeMaxwellDir => Path.Combine(HomeRoot, ".maxwell");
    public string WorkingMaxwellDir => Path.Combine(WorkingRoot, ".maxwell");

    public string ConnectionsFile => Path.Combine(HomeMaxwellDir, "connections.json");
    public string AgentsFile => Path.Combine(HomeMaxwellDir, "agents.json");

    public string HomeSkillsDir => Path.Combine(HomeMaxwellDir, "skills");
    public string HomeInstructionsDir => Path.Combine(HomeMaxwellDir, "instructions");
    public string ProjectsDir => Path.Combine(HomeMaxwellDir, "projects");

    /// <summary>
    /// {HomeDirectory}/.maxwell/plugins/{pluginFolder}/plugin.json + entry assembly.
    /// Scanned by <see cref="Plugins.PluginLoader"/>; there is no working-directory
    /// equivalent (unlike skills/instructions) - plugins are host-wide, not per-project.
    /// </summary>
    public string PluginsDir => Path.Combine(HomeMaxwellDir, "plugins");

    /// <summary>Converted documents (@file attachments, read on a .pdf/.docx/...), reused while the file is unchanged.</summary>
    public string ConversionCacheDir => Path.Combine(HomeMaxwellDir, "cache", "conversions");

    /// <summary>Libraries - see <see cref="Libraries.LibraryCatalog"/>.</summary>
    public string HomeScriptsDir => Path.Combine(HomeMaxwellDir, "scripts");
    public string WorkingScriptsDir => Path.Combine(WorkingMaxwellDir, "scripts");

    /// <summary>Your permission rules for every project - see <see cref="Permissions.PermissionPolicy"/>.</summary>
    public string HomePermissionsFile => Path.Combine(HomeMaxwellDir, "permissions.json");

    /// <summary>Permission rules shipped with the project: only its deny rules are used.</summary>
    public string WorkingPermissionsFile => Path.Combine(WorkingMaxwellDir, "permissions.json");

    /// <summary>Which project libraries the user approved - see <see cref="Libraries.LibraryTrustStore"/>.</summary>
    public string TrustedLibrariesFile => Path.Combine(HomeMaxwellDir, "trusted-libraries.json");

    /// <summary>Workflows: <c>{name}.yaml</c> files. Project ones need approval, kept in <see cref="TrustedWorkflowsFile"/>.</summary>
    public string HomeWorkflowsDir => Path.Combine(HomeMaxwellDir, "workflows");
    public string WorkingWorkflowsDir => Path.Combine(WorkingMaxwellDir, "workflows");
    public string TrustedWorkflowsFile => Path.Combine(HomeMaxwellDir, "trusted-workflows.json");

    /// <summary>One JSON file per workflow run (plus a failure report when one failed).</summary>
    public string GetWorkflowRunsDir(string projectId) => Path.Combine(GetProjectDir(projectId), "workflow-runs");

    public string WorkingProjectFile => Path.Combine(WorkingMaxwellDir, "project.json");
    public string WorkingSkillsDir => Path.Combine(WorkingMaxwellDir, "skills");
    public string WorkingInstructionsDir => Path.Combine(WorkingMaxwellDir, "instructions");

    public string GetHomeAgentSkillsDir(string agentName) => Path.Combine(HomeSkillsDir, agentName);
    public string GetWorkingAgentSkillsDir(string agentName) => Path.Combine(WorkingSkillsDir, agentName);

    public string GetHomeAgentInstructionsFile(string agentName) => Path.Combine(HomeInstructionsDir, $"{agentName}.md");
    public string GetWorkingAgentInstructionsFile(string agentName) => Path.Combine(WorkingInstructionsDir, $"{agentName}.md");

    public string GetProjectDir(string projectId) => Path.Combine(ProjectsDir, projectId);
    public string GetSessionsIndexFile(string projectId) => Path.Combine(GetProjectDir(projectId), "sessions.json");
    public string GetSessionFile(string projectId, string sessionId) => Path.Combine(GetProjectDir(projectId), $"{sessionId}.json");

    /// <summary>The project's shared task board - see <see cref="Models.WorkItem"/>.</summary>
    public string GetTasksFile(string projectId) => Path.Combine(GetProjectDir(projectId), "tasks.json");

    /// <summary>Your settings for this project (its default agent): in your home, never in the project folder.</summary>
    public string GetProjectSettingsFile(string projectId) => Path.Combine(GetProjectDir(projectId), "settings.json");

    /// <summary>
    /// Derives a stable, filesystem-safe project id from the working directory's
    /// full path (the spec calls this "TheFullNameOfTheFolder"). Using the full
    /// path - not just the leaf folder name - avoids collisions between
    /// same-named folders that live in different locations.
    /// </summary>
    public string ComputeProjectId()
    {
        var full = WorkingRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var builder = new StringBuilder(full.Length);
        foreach (var c in full)
        {
            builder.Append(Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' or ':' ? '_' : c);
        }

        return builder.ToString().Trim('_');
    }
}
