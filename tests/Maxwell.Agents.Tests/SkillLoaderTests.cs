using AgentSkillsDotNet;
using Maxwell.Agents.Providers;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Tests;

/// <summary>
/// What SkillLoader gives an agent, using real SKILL.md files and the real AgentSkillsDotNet
/// package: which tools exist, what the instructions say, and how several skill folders combine.
/// </summary>
public sealed class SkillLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-skills-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>Creates {root}/{folder}/{name}/SKILL.md and returns {root}/{folder}, the folder that holds skills.</summary>
    private string SkillsFolder(string folder, params string[] skillNames)
    {
        var skillsRoot = Path.Combine(_root, folder);
        Directory.CreateDirectory(skillsRoot);

        foreach (var name in skillNames)
        {
            var directory = Path.Combine(skillsRoot, name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                Path.Combine(directory, "SKILL.md"),
                $"---\nname: {name}\ndescription: Does {name} things. Use when {name} is needed.\n---\n# {name}\n\nInstructions for {name}.\n");
        }

        return skillsRoot;
    }

    private static List<string> Names(IEnumerable<AITool> tools) => tools.Select(t => t.Name).Order().ToList();

    private static async Task<string> Call(IEnumerable<AITool> tools, string toolName, string skillName)
    {
        var tool = tools.OfType<AIFunction>().Single(t => t.Name == toolName);
        var result = await tool.InvokeAsync(new AIFunctionArguments { ["skillName"] = skillName });
        return result?.ToString() ?? string.Empty;
    }

    [Fact]
    public void No_folders_means_no_tools_and_no_instructions()
    {
        var (tools, instructions) = new SkillLoader().Load([]);

        Assert.Empty(tools);
        Assert.True(instructions is null, "there is nothing to say about skills when there are none");
    }

    [Fact]
    public void A_folder_without_skills_adds_nothing()
    {
        var empty = SkillsFolder("empty");

        var (tools, instructions) = new SkillLoader().Load([empty]);

        Assert.Empty(tools);
        Assert.True(instructions is null);
    }

    [Fact]
    public void The_agent_gets_the_two_loading_tools_but_not_the_redundant_listing_tool()
    {
        var (tools, _) = new SkillLoader().Load([SkillsFolder("home", "alpha")]);

        Assert.Equal(new[] { "get-skill-by-name", "read-skill-file-content" }, Names(tools));
        Assert.True(!Names(tools).Contains(AgentSkillsAsToolsOptions.DefaultGetAvailableSkillToolName));
    }

    [Fact]
    public void The_catalog_with_descriptions_stays_in_the_instructions()
    {
        var (_, instructions) = new SkillLoader().Load([SkillsFolder("home", "alpha", "beta")]);

        Assert.Contains("<available_skills>", instructions!);
        Assert.Contains("<name>alpha</name>", instructions);
        Assert.Contains("<name>beta</name>", instructions);
        Assert.Contains("Does alpha things. Use when alpha is needed.", instructions); // the description is the trigger
    }

    [Fact]
    public void The_instructions_say_how_to_load_a_skill_with_the_tools_that_exist()
    {
        var (tools, instructions) = new SkillLoader().Load([SkillsFolder("home", "alpha")]);

        foreach (var toolName in Names(tools))
        {
            Assert.Contains(toolName, instructions!); // never point the agent at a tool it doesn't have
        }

        Assert.True(!instructions!.Contains(AgentSkillsAsToolsOptions.DefaultGetAvailableSkillToolName));
    }

    [Fact]
    public async Task get_skill_by_name_loads_the_full_skill()
    {
        var (tools, _) = new SkillLoader().Load([SkillsFolder("home", "alpha")]);

        var definition = await Call(tools, "get-skill-by-name", "alpha");

        Assert.Contains("Instructions for alpha.", definition); // the body, which is not in the catalog
    }

    [Fact]
    public async Task Home_and_project_skills_share_one_set_of_tools()
    {
        var home = SkillsFolder("home", "alpha");
        var project = SkillsFolder("project", "beta");

        var (tools, instructions) = new SkillLoader().Load([home, project]);

        // Before: one set of lookup tools per folder, so duplicate names, each seeing only its own folder.
        Assert.Equal(new[] { "get-skill-by-name", "read-skill-file-content" }, Names(tools));
        Assert.Contains("<name>alpha</name>", instructions!);
        Assert.Contains("<name>beta</name>", instructions);

        // The single lookup tool can load a skill from either folder.
        Assert.Contains("Instructions for alpha.", await Call(tools, "get-skill-by-name", "alpha"));
        Assert.Contains("Instructions for beta.", await Call(tools, "get-skill-by-name", "beta"));
    }

    [Fact]
    public void An_unreadable_folder_does_not_cost_the_agent_the_other_folders_skills()
    {
        var good = SkillsFolder("home", "alpha");
        var missing = Path.Combine(_root, "does-not-exist");

        var (tools, instructions) = new SkillLoader().Load([missing, good]);

        Assert.Equal(new[] { "get-skill-by-name", "read-skill-file-content" }, Names(tools));
        Assert.Contains("<name>alpha</name>", instructions!);
    }
}
