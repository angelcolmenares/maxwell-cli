using AgentSkillsDotNet;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Providers;

/// <summary>
/// Wraps AgentSkillsFactory to expose an agent's skills/{AgentName}/ folder(s) as
/// extra AITools plus extra instruction text, per the AgentFrameworkToolkit
/// "AgentSkills" pattern. This is best-effort: if a skills folder is empty,
/// missing, or unreadable, callers should treat that as "no skills available"
/// rather than a fatal error.
///
/// What the agent gets:
///  - In its instructions, a catalog of every skill (name, description, folder), plus a sentence
///    on how to load one. The description is how a model notices that a skill applies, so it
///    stays in the prompt rather than behind a tool call it would have to think to make.
///  - Two tools: get-skill-by-name (loads a skill's full SKILL.md) and read-skill-file-content
///    (reads files a skill refers to).
///
/// The package's third tool, get-available-skills, is deliberately NOT given to the agent: it
/// returns exactly the catalog that is already in the instructions, so it only costs a tool
/// definition and invites a redundant call.
/// </summary>
public sealed class SkillLoader
{
    public (IList<AITool> Tools, string? ExtraInstructions) Load(IReadOnlyList<string> skillDirectories)
    {
        var factory = new AgentSkillsFactory();
        var skills = new List<AgentSkill>();

        // Folder by folder, so one unreadable folder doesn't cost the agent the skills in the others.
        foreach (var dir in skillDirectories)
        {
            try
            {
                skills.AddRange(factory.GetAgentSkills(dir).Skills);
            }
            catch (Exception)
            {
                // Best-effort: a malformed or unsupported skills folder should not
                // prevent the agent from starting without its skills.
            }
        }

        if (skills.Count == 0)
        {
            return ([], null);
        }

        // One AgentSkills for all folders (home and project), hence one set of lookup tools. Building
        // one per folder gave the agent duplicate tool names, each able to see only its own folder.
        var combined = new AgentSkills { Skills = skills };

        // Strategy and options spelled out rather than defaulted, so updating the package (the
        // project references it with a floating version) can't silently change what the agent gets.
        var options = new AgentSkillsAsToolsOptions();
        var tools = combined
            .GetAsTools(AgentSkillsAsToolsStrategy.AvailableSkillsAndLookupTools, options)
            .Where(tool => tool.Name != options.GetAvailableSkillToolName)
            .ToList();

        return (tools, $"{combined.GetInstructions().TrimEnd()}\n\n{HowToUseSkills(options)}");
    }

    // GetInstructions() is only the XML catalog; nothing in it says what to do with it.
    private static string HowToUseSkills(AgentSkillsAsToolsOptions options) =>
        $"When a task matches one of the skills above, call {options.GetSpecificSkillToolName} with the skill's name " +
        $"to load its full instructions before you start, and follow them. Use {options.ReadSkillFileContentToolName} " +
        "to read a file that a skill refers to.";
}
