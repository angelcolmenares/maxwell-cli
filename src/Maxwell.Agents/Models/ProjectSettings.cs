namespace Maxwell.Agents.Models;

/// <summary>
/// Your settings for one project: {HomeDirectory}/.maxwell/projects/{ProjectId}/settings.json - in your
/// home, not in the project folder, because they name things of yours (your agents.json's agents) that
/// a colleague who clones the repository doesn't have.
/// </summary>
public sealed class ProjectSettings
{
    /// <summary>The agent a new chat (and <c>work</c>, <c>-t</c>) uses here when <c>--agent</c> isn't given.</summary>
    public string? DefaultAgent { get; set; }
}
