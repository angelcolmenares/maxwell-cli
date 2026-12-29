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

    /// <summary>
    /// What <c>maxwell-cli</c> alone opens here: <see cref="StartModes.New"/> (a new session; when unset),
    /// <see cref="StartModes.Last"/> (the latest chat, like <c>-c</c>) or <see cref="StartModes.Ask"/> (the list, like <c>-r</c>).
    /// </summary>
    public string? StartWith { get; set; }
}

/// <summary>The values of <see cref="ProjectSettings.StartWith"/>.</summary>
public static class StartModes
{
    public const string New = "new";
    public const string Last = "last";
    public const string Ask = "ask";

    public static readonly string[] All = [New, Last, Ask];
}
