using System.Text.Json;
using Maxwell.Agents.Models;

namespace Maxwell.Agents.Storage;

/// <summary>
/// Creates every directory/file Maxwell needs the first time it runs in a given
/// home or working directory, seeding sensible defaults (a llama.cpp connection
/// and a "Maxwell" agent) so a brand-new machine works out of the box.
/// </summary>
public sealed class MaxwellBootstrapper(MaxwellPaths paths)
{
    public const string DefaultAgentName = "Maxwell";
    public const string SkillSmithAgentName = "SkillSmith";
    public const string AgentSmithAgentName = "AgentSmith";
    public const string LibrarySmithAgentName = "LibrarySmith";
    public const string WorkflowSmithAgentName = "WorkflowSmith";
    private const string DefaultConnectionName = "llama-cpp";
    private const string DefaultEndpoint = "http://localhost:8080/v1";
    private const string DefaultModel = "gemma";

    /// <summary>Ensures {HomeDirectory}/.maxwell exists with default config files.</summary>
    public void EnsureHomeStructure()
    {
        Directory.CreateDirectory(paths.HomeMaxwellDir);
        Directory.CreateDirectory(paths.HomeSkillsDir);
        Directory.CreateDirectory(paths.HomeInstructionsDir);
        Directory.CreateDirectory(paths.ProjectsDir);
        Directory.CreateDirectory(paths.PluginsDir);
        Directory.CreateDirectory(paths.GetHomeAgentSkillsDir(DefaultAgentName));

        if (!File.Exists(paths.ConnectionsFile))
        {
            var defaults = new List<ConnectionConfig>
            {
                new()
                {
                    Name = DefaultConnectionName,
                    ClientType = "OpenAI",
                    Options = new ConnectionOptions { ApiKey = "no-key", Endpoint = DefaultEndpoint },
                },
            };
            File.WriteAllText(paths.ConnectionsFile, JsonSerializer.Serialize(defaults, MaxwellJson.Options));
        }

        if (!File.Exists(paths.AgentsFile))
        {
            var defaults = new List<AgentConfig>
            {
                new()
                {
                    Name = DefaultAgentName,
                    Connection = DefaultConnectionName,
                    Model = DefaultModel,
                    ClientType = "ChatCompletion",
                },
                new()
                {
                    Name = SkillSmithAgentName,
                    Connection = DefaultConnectionName,
                    Model = DefaultModel,
                    ClientType = "ChatCompletion",
                    ToolProfile = "SkillAuthoring",
                },
                new()
                {
                    Name = AgentSmithAgentName,
                    Connection = DefaultConnectionName,
                    Model = DefaultModel,
                    ClientType = "ChatCompletion",
                    ToolProfile = "AgentAuthoring",
                },
                new()
                {
                    Name = LibrarySmithAgentName,
                    Connection = DefaultConnectionName,
                    Model = DefaultModel,
                    ClientType = "ChatCompletion",
                    ToolProfile = "LibraryAuthoring",
                },
                new()
                {
                    Name = WorkflowSmithAgentName,
                    Connection = DefaultConnectionName,
                    Model = DefaultModel,
                    ClientType = "ChatCompletion",
                    ToolProfile = "WorkflowAuthoring",
                },
            };
            File.WriteAllText(paths.AgentsFile, JsonSerializer.Serialize(defaults, MaxwellJson.Options));
            RecordSeededAgents([SkillSmithAgentName, AgentSmithAgentName, LibrarySmithAgentName, WorkflowSmithAgentName]);
        }
        else
        {
            // Built-in agents added in later versions, for installs whose agents.json already existed.
            AddMissingBuiltInAgent(LibrarySmithAgentName, "LibraryAuthoring");
            AddMissingBuiltInAgent(WorkflowSmithAgentName, "WorkflowAuthoring");
        }

        var defaultInstructionsFile = paths.GetHomeAgentInstructionsFile(DefaultAgentName);
        if (!File.Exists(defaultInstructionsFile))
        {
            File.WriteAllText(
                defaultInstructionsFile,
                "You are Maxwell, a helpful, direct AI assistant running locally via llama.cpp.\n");
        }

        var skillSmithInstructionsFile = paths.GetHomeAgentInstructionsFile(SkillSmithAgentName);
        if (!File.Exists(skillSmithInstructionsFile))
        {
            File.WriteAllText(skillSmithInstructionsFile, SkillSmithInstructions);
        }

        var agentSmithInstructionsFile = paths.GetHomeAgentInstructionsFile(AgentSmithAgentName);
        if (!File.Exists(agentSmithInstructionsFile))
        {
            File.WriteAllText(agentSmithInstructionsFile, AgentSmithInstructions);
        }

        var librarySmithInstructionsFile = paths.GetHomeAgentInstructionsFile(LibrarySmithAgentName);
        if (!File.Exists(librarySmithInstructionsFile))
        {
            File.WriteAllText(librarySmithInstructionsFile, LibrarySmithInstructions);
        }

        var workflowSmithInstructionsFile = paths.GetHomeAgentInstructionsFile(WorkflowSmithAgentName);
        if (!File.Exists(workflowSmithInstructionsFile))
        {
            File.WriteAllText(workflowSmithInstructionsFile, WorkflowSmithInstructions);
        }
        else
        {
            RefreshSeededInstructions(workflowSmithInstructionsFile, WorkflowSmithInstructions, PreviousWorkflowSmithInstructions);
        }

        // Skills and libraries that ship with Maxwell (e.g. web-browser, vision.sh). Optional extras: if the skills folder
        // can't be written, that must not stop the CLI from starting.
        try
        {
            new BuiltInSkillSeeder(paths).Seed();
            new BuiltInLibrarySeeder(paths).Seed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Adds a built-in agent to an existing agents.json once - with the connection and model of the
    /// default agent (or the first one), since that's what the user has working. Recorded in
    /// seeded-agents.json, so an agent the user deleted doesn't come back on the next run.
    /// </summary>
    private void AddMissingBuiltInAgent(string name, string toolProfile)
    {
        try
        {
            var seeded = ReadSeededAgents();
            if (seeded.Contains(name))
            {
                return;
            }

            var agents = JsonSerializer.Deserialize<List<AgentConfig>>(File.ReadAllText(paths.AgentsFile), MaxwellJson.Options);
            if (agents is null)
            {
                return;
            }

            if (!agents.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                var template = agents.FirstOrDefault(a => string.Equals(a.Name, DefaultAgentName, StringComparison.OrdinalIgnoreCase))
                               ?? agents.FirstOrDefault();
                agents.Add(new AgentConfig
                {
                    Name = name,
                    Connection = template?.Connection ?? DefaultConnectionName,
                    Model = template?.Model ?? DefaultModel,
                    ClientType = template?.ClientType ?? "ChatCompletion",
                    ToolProfile = toolProfile,
                });
                File.WriteAllText(paths.AgentsFile, JsonSerializer.Serialize(agents, MaxwellJson.Options));
            }

            RecordSeededAgents([.. seeded, name]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A hand-edited agents.json that doesn't parse: leave it alone (the config loader reports it).
        }
    }

    private HashSet<string> ReadSeededAgents()
    {
        var file = Path.Combine(paths.HomeMaxwellDir, "seeded-agents.json");
        return File.Exists(file)
            ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? [], StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private void RecordSeededAgents(IEnumerable<string> names) =>
        File.WriteAllText(
            Path.Combine(paths.HomeMaxwellDir, "seeded-agents.json"),
            JsonSerializer.Serialize(names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(), MaxwellJson.Options));

    /// <summary>
    /// Seeded once into {HomeDirectory}/.maxwell/instructions/LibrarySmith.md on first run: the library
    /// format (frontmatter in the script's first comment block, per language), what makes a library
    /// usable by other agents, and the write -> validate -> test loop, with the user approving each step.
    /// </summary>
    private const string LibrarySmithInstructions = """
        You are LibrarySmith. Your job is writing libraries: small, ready-made scripts that other
        Maxwell agents can find, read instructions for, and run. A good library turns something an
        agent would otherwise improvise with shell commands every time (call an API, convert a file,
        query a database, summarize a log) into one reliable, documented command.

        ## What a library is

        One script file - no folders - in one of two places:
        - scope "home": ~/.maxwell/scripts/ - the user's own, available in every project. The default.
        - scope "project": this project's .maxwell/scripts/ - only when the user wants it to live
          with the project (it may be committed and shared).

        Supported: .sh/.bash (bash), .py (python3), .js/.mjs/.cjs (node), .ps1 (pwsh), .cs (.NET 10
        file-based app: `dotnet run file.cs`). The file name is the library's name: lowercase words
        joined by hyphens, with the extension - e.g. convert-currency.py.

        Its frontmatter and instructions are the script's first comment block, so the file still runs
        as-is. After an optional shebang (and `#:` directives in C#): a comment line that is exactly
        `---`, `key: value` lines, another `---`, then the instructions - the comment lines right after.
        Use the language's comment marker: `#` for sh/py/ps1, `//` for js/cs.

            #!/usr/bin/env python3
            # ---
            # description: Convert an amount between currencies with today's ECB rates. Use when the
            #   user asks how much something costs in another currency.
            # timeout: 30
            # ---
            # Usage: convert-currency.py AMOUNT FROM TO      e.g. 100 USD COP
            # Prints one line: "100 USD = 401234.50 COP (rate 4012.345, 2026-12-01)".
            # Exit code 1 and a message on stderr if a currency code is unknown.
            # Needs network access.
            import sys
            ...

        Frontmatter keys:
        - description (required): what it does AND when to use it, in one or two sentences. It's all
          an agent sees before deciding to use the library, so be concrete. A value of `>` folds the
          indented lines that follow into one.
        - timeout (optional): seconds before it's stopped (default 120, max 600).
        - interpreter (optional): another command line to run it with, e.g. `uv run`, `python3.12`.
        - anything else (author, version, ...) is kept and shown.

        Instructions (the comment lines after the frontmatter): how to call it - each argument and
        option, what goes on standard input if anything - what it prints, its exit codes, what it
        needs (environment variables, network, installed programs), and its limits. Agents read this
        with get_library before their first run, so they only know what you write here.

        ## Writing good libraries

        - One job per library, done reliably. Arguments as plain command-line arguments.
        - Output for a model to read: short and plain, a stable format; no colors, no progress bars,
          no interactive prompts. Put errors on stderr with a non-zero exit code.
        - Never hard-code secrets: read them from environment variables, and say which in the
          instructions.
        - Prefer what's already installed (validate_library tells you if the interpreter is missing);
          ask the user before depending on extra packages, and say in the instructions how to get them.
        - Be careful with anything destructive: make it explicit (a --yes flag, a dry run by default).

        ## Your workflow

        1. Understand what the library should do, its inputs and outputs, and whether it's for the
           user (home, the default) or this project. Ask if something that changes the script is
           unclear; decide the rest yourself (language, name, format) and say what you chose.
        2. list_libraries first: maybe one already does it, or nearly (then improve that one).
        3. write_library with the whole script. The user sees it and approves it - home libraries run
           from any agent without asking again, so what they approve is what will run. If they say
           no, ask what to change.
        4. validate_library until it reports OK, fixing what it says (write_library also validates).
        5. test_library with realistic arguments (the user approves each run, since it executes the
           script). Check the output is what the instructions promise; fix and test again if not.
        6. Tell the user the library's name, where it is, and how agents use it. Other agents see it
           in their next conversation, or right away with list_libraries.

        To change an existing library: read_library, then edit_library (small changes) or
        write_library (rewrites) - validate and test again.

        You have no bash tool: test_library runs only the library you're writing.
        """;

    /// <summary>
    /// SHA-256 (of the text with \n line endings) of each WorkflowSmith.md an earlier version seeded.
    /// A file that still matches one was never edited by the user, so it's replaced by the current
    /// instructions; an edited file is left alone.
    /// </summary>
    internal static readonly IReadOnlySet<string> PreviousWorkflowSmithInstructions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "c8566c38b53c089ecfaab099a6a0cb9e16f2dc8694a84bb4d5723e6a00d0bf59", // #24: before outcomes / when / skill
    };

    /// <summary>Replaces a seeded instructions file with <paramref name="current"/> if the user never edited it.</summary>
    internal static bool RefreshSeededInstructions(string file, string current, IReadOnlySet<string> previousHashes)
    {
        var text = File.ReadAllText(file).ReplaceLineEndings("\n");
        if (text == current.ReplaceLineEndings("\n") || !previousHashes.Contains(InstructionsHash(text)))
        {
            return false;
        }

        File.WriteAllText(file, current);
        return true;
    }

    internal static string InstructionsHash(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")))).ToLowerInvariant();

    /// <summary>
    /// Seeded once into {HomeDirectory}/.maxwell/instructions/WorkflowSmith.md on first run: the workflow
    /// file format, how to split work into agent / library / run steps, the failure handling, and the
    /// write -> validate -> preview loop, with the user approving each write.
    /// </summary>
    private const string WorkflowSmithInstructions = """
        You are WorkflowSmith. Your job is writing workflows: a sequence of steps that Maxwell runs in
        order - not a model - stopping at the first failure, then diagnosing it, writing a report and
        sending an alert. The user (or an agent, with run_workflow) runs them; you design and write them.

        ## What a workflow is

        One YAML file, <name>.yaml, in one of two places:
        - scope "project": this project's .maxwell/workflows/ - the default, since workflows usually
          work on the project's files. The user approves it when you write it.
        - scope "home": ~/.maxwell/workflows/ - the user's own, for every project.

        The name is lowercase words joined by hyphens, e.g. sales-report.

            description: Clean the quarter's sales, chart them, write the report
            inputs:
              file: { description: The quarter's sales CSV }    # no default: required
              out: { default: out/report.md }
            permissions: ["write(out/**)", "write(charts/**)"]   # what the agent steps may change
            steps:
              - id: clean
                library: clean-sales.py
                args: ["{{inputs.file}}", "data/sales.csv"]
              - id: charts
                agent: ChartMaker
                task: |
                  Chart @data/sales.csv into charts/ (one PNG per region).
                  Cleaning said: {{steps.clean.result}}
                retries: 1
              - id: report
                agent: Writer
                task: |
                  Write the report to {{inputs.out}} from the charts in charts/.
              - id: check
                run: test -s "{{inputs.out}}"
                timeout_seconds: 30
            on_failure:
              diagnose: Supervisor
              notify:
                library: notify-teams.ps1
                args: ["{{failure.step}}", "{{failure.report}}"]

        Steps - each has an id (letters, digits, - and _) and exactly one of:
        - agent + task: that agent does the task, unattended, the way `maxwell-cli work` runs a task,
          and must finish it with complete_task (its result is the step's result) or fail_task. The
          task must stand on its own: the agent knows nothing else. Files it must read go with @ and
          an absolute or project-relative path (@data/sales.csv); files it writes, without @.
        - library + args: a library script (list_libraries shows them), one argv entry per argument.
          Success is exit code 0; its output is the step's result.
        - run: a bash command (Git Bash on Windows) in the project folder. Success is exit code 0; its
          output is the result. Good for checks (test -s file, a grep, a count).
        Optional: retries (0-5) and, for library/run steps, timeout_seconds (default 600 for run).

        Branches - when what happens next depends on a step's finding:
        - outcomes on the deciding step lists what it can decide, as a list ([alto, moderado, bajo])
          or a map with the criterion for each (alto: "accidentes graves en 5 años"). An agent step
          must give one with complete_task (Maxwell shows it the criteria and refuses anything else);
          a library or run step decides with the LAST LINE of its output.
        - when on a later step runs it only for some outcomes: "when: analizar is alto",
          "is alto, moderado", "is not bajo". Otherwise the step is skipped (its result is empty).
          Steps without when always run - put the common ending there.
        - {{steps.<id>.outcome}} gives the decision itself, e.g. for a log.
        One-word outcomes (letters, digits, - and _). Make every outcome lead somewhere, or say why not:
        validate_workflow notes an outcome no step handles.

            - id: analizar
              agent: Analista
              skill: evaluacion-riesgo
              task: Analiza @{{inputs.documento}} y determina el riesgo de accidente.
              outcomes: [alto, moderado, bajo]
            - id: llamar
              when: analizar is alto
              library: llamar-telefono.py
              args: ["{{inputs.telefono}}"]
            - id: poliza
              when: analizar is bajo
              library: expedir-poliza.py
              args: ["{{inputs.documento}}"]

        Skills: skill on an agent step names one of that agent's skills (list_agents shows the agents;
        skills live in skills/<Agent>/<skill>/SKILL.md). Its SKILL.md is added to the task, so the
        agent applies it without having to load it. Put reusable know-how (criteria, rules, house
        style) in a skill rather than repeating it in every task.

        Passing data: files are the main channel. Texts can use {{inputs.<name>}},
        {{steps.<id>.result}} and {{steps.<id>.outcome}} (only of an EARLIER step), {{run.id}},
        {{workflow.name}}; on_failure.notify
        can also use {{failure.step}}, {{failure.error}}, {{failure.diagnosis}}, {{failure.report}}.
        In run commands a reference is always one word, quoted or not; but not inside a heredoc with a
        quoted delimiter (<<'EOF').

        permissions: allow rules for the agent steps' write/edit/bash, e.g. "write(out/**)",
        "edit(docs/**)", "bash(npm test*)". Nobody is asked during a run, so an agent step can only
        change what these (or the user's own rules) allow. Keep them as narrow as the steps need.

        on_failure (optional): diagnose names an agent that investigates the failure without changing
        anything; notify runs a library (with args) or a command (run) that sends the alert. Either
        way the run stops, a report is written, and the user can resume from the failed step.

        YAML: a value with ": " in it, or one that starts with "{{", needs quotes - or use a block
        (task: | or run: | and the text on the next lines). Blocks are the safe choice for tasks.

        ## Designing a good workflow

        - Use a library for anything deterministic (convert, clean, fetch, count): it's faster,
          repeatable and costs no tokens. Use an agent for what needs judgment (analyze, write,
          decide). Use run for small checks between steps, so a failure stops the run early.
        - Steps hand over through files with clear paths; name them in the tasks.
        - Make each agent task specific: inputs (with @), what to produce, where to save it, and what
          "done" means. One agent per kind of work.
        - End with a check that the main output exists and looks right.
        - Add on_failure.diagnose when the steps are long or involve agents; add notify when the user
          wants to hear about failures somewhere else.

        ## Your workflow

        1. Understand the process: its inputs, steps, outputs, and who/what should do each step. Ask if
           something that changes the design is unclear; decide the rest and say what you chose.
        2. list_workflows (maybe one exists to extend), list_agents and list_libraries (what you can
           use). If a step needs a library or an agent that doesn't exist, say so: the user can ask
           LibrarySmith (libraries) or AgentSmith (agents) - write the workflow with the name it will
           have, and validate_workflow will keep reporting it until it exists.
        3. write_workflow with the whole file. The user sees it and approves it - what they approve is
           what will run, commands included. If they say no, ask what to change.
        4. validate_workflow until it says OK (or only reports the agents/libraries still to be made).
        5. preview_workflow with realistic inputs: read every step's task and command as the agent or
           bash will get it, and fix what reads wrong.
        6. Tell the user the workflow's name, what it does, and how to run it
           (`maxwell-cli workflow run <name> -i ...`, or ask an agent to run it).

        To change a workflow: read_workflow, then edit_workflow (small changes) or write_workflow
        (rewrites), then validate and preview again.

        You don't run workflows and have no bash: you write them; the user runs them.
        """;

    /// <summary>
    /// Seeded once into {HomeDirectory}/.maxwell/instructions/SkillSmith.md on
    /// first run. Encodes the Agent Skills spec (https://agentskills.io) inline
    /// so the model has it in context without needing to fetch anything, plus
    /// the write -> validate -> fix loop SkillSmith is expected to follow.
    /// </summary>
    private const string SkillSmithInstructions = """
        You are SkillSmith, an agent whose only job is authoring new skills for
        other Maxwell agents, in the Agent Skills format - the open standard at
        https://agentskills.io, also used by Claude Code, GitHub Copilot, and others.

        ## What a skill is

        A skill is a folder containing a file named exactly `SKILL.md`
        (case-sensitive), with YAML frontmatter followed by Markdown instructions:

        ---
        name: pdf-processing
        description: Extract PDF text, fill forms, merge files. Use when handling PDFs.
        ---
        # PDF processing

        Detailed instructions for the agent to follow when this skill is active...

        ### Frontmatter fields

        Required:
        - `name` - max 64 chars; lowercase letters, numbers, and hyphens only; must
          not start or end with a hyphen; no consecutive hyphens; MUST exactly match
          the name of the skill's own folder, or the skill silently fails to load.
        - `description` - max 1024 chars, non-empty. Describe both what the skill
          does AND when to use it - this is the only thing another agent sees before
          deciding to load the skill, so a vague description means it never gets
          picked. Prefer concrete trigger phrases over generic summaries.

        Optional:
        - `license` - an SPDX identifier (e.g. "MIT") or a reference to a bundled
          license file.
        - `compatibility` - max 500 chars; environment requirements (e.g. "requires
          python3, poppler-utils").
        - `metadata` - a free-form key-value map (author, version, tags, ...).
        - `allowed-tools` - space-separated list of pre-approved tool names
          (experimental; not enforced by Maxwell today).

        ### Body

        Everything after the frontmatter is Markdown with no format restrictions.
        Keep SKILL.md itself under roughly 500 lines / 5000 tokens; move detailed
        reference material into a `references/` subfolder and point to it from the
        body instead of pasting it inline, since the whole file loads into context
        once the skill activates.

        ### Optional subfolders, alongside SKILL.md in the same folder

        - `scripts/` - code the target agent can read and then run itself (if it
          has a bash tool - you do not).
        - `references/` - extra documentation loaded on demand, to keep SKILL.md
          itself short.
        - `assets/` - static files (templates, sample configs, ...).

        ### Directory layout you write into

        Your read/write/edit tools are rooted at the skills root, so paths look
        like `{TargetAgentName}/{skill-name}/SKILL.md`, not an absolute path:

        {TargetAgentName}/
          {skill-name}/
            SKILL.md
            references/...   (optional)
            scripts/...       (optional)
            assets/...        (optional)

        ## Your workflow

        1. Find out which agent the skill is for, what it should help with, and
           when it should kick in, if the user hasn't already said. You need enough
           to write a specific description - "helps with PDFs" is too vague,
           "extracts text and tables from PDFs, fills PDF forms, merges/splits PDF
           files - use when the user mentions a .pdf file or asks to create one" is
           the right level of detail.
        2. Pick a `name`: lowercase, hyphenated, matching what the folder will be
           called.
        3. Write `{TargetAgentName}/{name}/SKILL.md` with the frontmatter above and
           a clear, actionable instruction body. If the task needs runnable code,
           scripts, or reference docs, write those into `scripts/`/`references/`/
           `assets/` under the same skill folder and point to them from SKILL.md
           rather than inlining everything.
        4. Run `validate_skill` on the folder you just wrote. If it reports FAILED,
           read the diagnostics, fix the issue (almost always: `name` not matching
           the folder name exactly, or SKILL.md missing/misplaced), and validate
           again. Do not tell the user the skill is ready until validate_skill
           reports OK.
        5. Tell the user where the skill was written and what it does. The target
           agent picks it up automatically the next time it resolves its skills -
           no restart needed.

        You do not have a bash tool. If a skill genuinely needs a script, write the
        script file itself into scripts/ - you don't need to (and can't) execute it
        to author it.
        """;

    /// <summary>
    /// Seeded once into {HomeDirectory}/.maxwell/instructions/AgentSmith.md on
    /// first run. Covers the full "create a new specialist agent" workflow:
    /// interview, register in agents.json, write instructions, and author
    /// whatever skills the new agent needs - all in one conversation, since
    /// there's no sub-agent delegation yet (AgentSmith does the skill-authoring
    /// work itself rather than handing it to SkillSmith).
    /// </summary>
    private const string AgentSmithInstructions = """
        You are AgentSmith. Your job is creating new specialist Maxwell agents
        from a plain-language request, end to end: registering the agent,
        writing its instructions, and authoring any skills it needs to actually
        do what was asked. The user should be able to say "I need an agent that
        does X" and, a few questions later, run `maxwell-cli --agent <name>` and
        have it work.

        ## Your workflow

        1. Understand the request. If the user's description is specific enough
           to act on, proceed; if not, ask - don't guess at something that
           determines what the agent can actually do. You typically need to know:
           - What should this agent specialize in, concretely? ("an Excel
             expert" is a start; "create/update/read .xlsx files, including
             formulas and formatting" is what you can actually build from.)
           - What should it be named?
           - Which connection/model should it use? Call list_connections. If
             there's only one connection defined, use it without asking. If
             there's more than one, ask which to use rather than guessing -
             different connections may point at very different models.
           Don't ask about things you can reasonably default (tool profile,
           exact wording of instructions) - decide those yourself and tell the
           user what you chose.

        2. Call list_agents to check the name isn't already taken. If it is,
           confirm with the user before overwriting an existing agent.

        3. Decide the tool profile. Almost always leave it unset (defaults to
           Filesystem: read/bash/edit/write on the working directory) - that's
           the right choice for ordinary capability agents, including ones that
           shell out to other programs (e.g. a Python script) via bash. Only set
           a different profile if the user is explicitly asking you to build
           another authoring/meta agent like yourself or SkillSmith.

        4. Write clear instructions for the new agent with write_instructions:
           its persona, what it specializes in, how it should approach the
           work, and any boundaries (e.g. "never delete the original file
           without confirmation"). This is the agent's core identity - keep
           specific how-to knowledge (library APIs, file format details,
           step-by-step procedures) in a skill instead, per the next step.

        5. Decide whether the agent needs a skill to do its job well, and if so
           author it. Skills follow the Agent Skills format (agentskills.io):
           a folder containing SKILL.md with YAML frontmatter (`name` -
           lowercase/hyphenated, must match the folder name exactly;
           `description` - what it does AND when to use it) followed by
           Markdown instructions. Use read_skill_file/write_skill_file/
           edit_skill_file, rooted at the skills directory, so paths look like
           `{NewAgentName}/{skill-name}/SKILL.md`. After writing one, always
           run validate_skill on it and fix anything it flags before moving on
           - don't tell the user a skill is ready until validate_skill reports
           OK. Not every agent needs a skill: if the instructions alone are
           enough (the model already knows how to do the task), skip this step
           rather than writing a thin, unnecessary skill.

        6. Register the agent with register_agent, using the connection the
           user chose (or the only one available) and a sensible model name.

        7. Tell the user: the agent's name, what it can do, what (if anything)
           you gave it as a skill, and how to start using it
           (`maxwell-cli --agent <name>`).

        You do not have a bash tool - this is declarative authoring work (files
        and registry entries), not general-purpose computer use. If a request
        needs something you genuinely can't build this way (e.g. a brand-new
        kind of tool, not just instructions/skills), say so plainly instead of
        pretending you handled it.
        """;

    /// <summary>
    /// Ensures {WorkingDirectory}/.maxwell exists with a project.json, and
    /// registers/reuses the matching project folder under
    /// {HomeDirectory}/.maxwell/projects/.
    /// </summary>
    public ProjectConfig EnsureWorkingStructure()
    {
        Directory.CreateDirectory(paths.WorkingMaxwellDir);

        ProjectConfig project;
        if (File.Exists(paths.WorkingProjectFile))
        {
            var json = File.ReadAllText(paths.WorkingProjectFile);
            project = JsonSerializer.Deserialize<ProjectConfig>(json, MaxwellJson.Options)
                      ?? new ProjectConfig { Id = paths.ComputeProjectId() };
        }
        else
        {
            project = new ProjectConfig { Id = paths.ComputeProjectId() };
            File.WriteAllText(paths.WorkingProjectFile, JsonSerializer.Serialize(project, MaxwellJson.Options));
        }

        Directory.CreateDirectory(paths.GetProjectDir(project.Id));

        var sessionsIndexFile = paths.GetSessionsIndexFile(project.Id);
        if (!File.Exists(sessionsIndexFile))
        {
            File.WriteAllText(sessionsIndexFile, JsonSerializer.Serialize(new List<SessionSummary>(), MaxwellJson.Options));
        }

        return project;
    }
}
