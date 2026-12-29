using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Context;
using Maxwell.Agents.Hooks;
using Maxwell.Agents.Libraries;
using Maxwell.Agents.Models;
using Maxwell.Agents.Permissions;
using Maxwell.Agents.Plugins;
using Maxwell.Agents.Providers;
using Maxwell.Agents.Storage;
using Maxwell.Agents.Tools;
using Maxwell.Agents.Tools.Search;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents;

public sealed class SessionResolutionRequest
{
    public string? SessionId { get; init; }
    public string? AgentName { get; init; }

    /// <summary>
    /// When true (default), the agent's open tasks are appended to its
    /// instructions so it knows about its queue from the first turn. `work`
    /// turns this off: it runs one specific task per fresh session, and showing
    /// the whole queue would invite the agent to start on the others.
    /// </summary>
    public bool IncludeTaskQueue { get; init; } = true;

    /// <summary>
    /// Names of discoverable tools to load directly for this session instead of leaving them
    /// behind search_tools/call_tool. For tools the session's prompt tells the agent to use
    /// (e.g. `work` pins complete_task/fail_task), so it doesn't have to search before it can
    /// finish its job.
    /// </summary>
    public IReadOnlyList<string>? PinnedTools { get; init; }

    /// <summary>
    /// <c>/fork</c>: copy <see cref="SessionId"/>'s conversation into a new session (with
    /// <see cref="AgentName"/>, or the same agent) instead of opening it. The original isn't touched.
    /// </summary>
    public bool Fork { get; init; }

    /// <summary>Who starts a new session: <see cref="SessionOrigins.Chat"/>, or <see cref="SessionOrigins.Task"/> for `work` and workflow steps.</summary>
    public string Origin { get; init; } = SessionOrigins.Chat;
}

public sealed class ActiveSession
{
    public required AIAgent Agent { get; init; }

    /// <summary>
    /// AgentSession is the current base abstraction for a conversation's state
    /// (it replaced the older AgentThread type). Created via
    /// AIAgent.CreateSessionAsync() for a new conversation, or restored via
    /// AIAgent.DeserializeSessionAsync(...) to resume one.
    /// </summary>
    public required AgentSession Session { get; init; }

    public required SessionRecord Record { get; init; }
    public required string ProjectId { get; init; }

    /// <summary>True when this call created a brand-new session id.</summary>
    public required bool IsNewSession { get; init; }

    /// <summary>Set when this call moved the conversation to another agent (a transfer, or a fork to another agent).</summary>
    public SessionTransfer? Transfer { get; init; }

    /// <summary>For a fork: the session it was copied from.</summary>
    public string? ForkedFrom { get; init; }

    /// <summary>How @file references in prompts are loaded for this session's agent (e.g. whether images are allowed).</summary>
    public AttachmentOptions AttachmentOptions { get; init; } = new();

    /// <summary>
    /// What bash/write/edit may do without asking in this session: the rules, plus session switches
    /// (<see cref="PermissionPolicy.AllowAll"/>, <see cref="PermissionPolicy.AcceptEdits"/>).
    /// </summary>
    public PermissionPolicy Permissions { get; init; } = new(Environment.CurrentDirectory);

    /// <summary>Carries this session's tool start/end events into the running turn's stream.</summary>
    internal ToolActivityRelay ToolActivity { get; init; } = new();

    /// <summary>The context window and how compaction behaves for this session.</summary>
    public ContextSettings Context { get; init; } = new(ContextWindow: null);

    /// <summary>Trims old tool output mid-turn when a request would overflow the window.</summary>
    internal ContextGuard ContextGuard { get; init; } = new(contextWindow: null);

    /// <summary>
    /// Set when automatic compaction found nothing to compact: don't try again (and show "compacting…"
    /// on every message) until the context has grown past this.
    /// </summary>
    internal long? AutoCompactRetryAbove { get; set; }
}

/// <summary>
/// Ties together config loading, agent construction and session persistence so
/// the CLI only has to deal with "resolve a session, then stream messages".
/// </summary>
public sealed class MaxwellSessionService
{
    private readonly MaxwellPaths _paths;
    private readonly MaxwellBootstrapper _bootstrapper;
    private readonly MaxwellConfigRepository _config;
    private readonly SessionStore _sessions;
    private readonly TaskStore _tasks;
    private readonly SkillLoader _skillLoader = new();

    // Document converters with an on-disk cache: shared by @file attachments and the read tool.
    private readonly Maxwell.Conversion.DocumentConverters _converters;

    private readonly AgentProviderRegistry _providers = new();

    /// <summary>
    /// Asks the user before a project library runs for the first time. The chat sets one; when it's
    /// null (e.g. unattended <c>maxwell-cli work</c>), unapproved project libraries are refused.
    /// </summary>
    public ILibraryApprover? LibraryApprover { get; set; }

    /// <summary>
    /// Asks the user about bash/write/edit calls the permission rules don't settle. The chat sets
    /// one; when it's null (unattended <c>maxwell-cli work</c>) those calls are refused.
    /// </summary>
    public IPermissionPrompt? PermissionPrompt { get; set; }

    /// <summary>Asks for the password of a protected PDF attached with @ (the interactive chat); null: nothing asks.</summary>
    public IPasswordPrompt? PasswordPrompt { get; set; }

    /// <summary>
    /// <c>--allow-all</c>: new sessions start with <see cref="PermissionPolicy.AllowAll"/> on - nothing is
    /// asked; deny rules still apply.
    /// </summary>
    public bool AllowAllTools { get; set; }

    /// <summary>
    /// Allow rules added (not saved) to the permissions of sessions resolved from now on - a workflow
    /// sets its <c>permissions:</c> here for its agent steps and clears them afterwards.
    /// </summary>
    public IReadOnlyList<string>? ExtraAllowRules { get; set; }

    /// <summary>Approved project libraries ({Home}/.maxwell/trusted-libraries.json).</summary>
    public LibraryTrustStore LibraryTrust => new(_paths.TrustedLibrariesFile);

    /// <summary>The libraries in {Home,Working}/.maxwell/scripts/, read from disk now.</summary>
    public LibraryCatalog LoadLibraries() => LibraryCatalog.Load(_paths);

    /// <summary>The one hook pipeline for the process; populated by plugins' <see cref="IMaxwellPlugin.ConfigureHooks"/>.</summary>
    private readonly HookPipeline _hooks = new();

    /// <summary>Tools contributed by plugins' <see cref="IMaxwellPlugin.ConfigureTools"/>, loaded once at startup.</summary>
    private readonly IReadOnlyList<AITool> _pluginTools;

    /// <summary>Search hints per discoverable tool name: the task board's built-ins plus whatever plugins declared.</summary>
    private readonly Dictionary<string, ToolSearchHints> _toolHints = new(StringComparer.OrdinalIgnoreCase);

    private readonly IToolSearchStrategy _toolSearch;

    /// <summary>Load results for every plugin folder found, for diagnostics (e.g. a future `plugins list` command).</summary>
    public IReadOnlyList<LoadedPlugin> LoadedPlugins { get; }

    /// <summary>The task board store - used by <see cref="Work.WorkRunner"/> and the CLI's `tasks`/`work` commands.</summary>
    public TaskStore Tasks => _tasks;

    /// <summary>Where everything lives (home and working folders).</summary>
    public MaxwellPaths Paths => _paths;

    /// <summary>Whether this Maxwell was started by one of its agents (from the environment; tests set it).</summary>
    public NestedRun Nesting { get; set; } = NestedRun.Current;

    /// <summary>The agents in agents.json.</summary>
    public IReadOnlyList<AgentConfig> LoadAgents() => _config.LoadAgents();

    // ---- The project's default agent ----

    /// <summary>The built-in agents for making things (agents, skills, libraries, workflows), not for working in a project.</summary>
    public static bool IsSpecialized(string agentName) =>
        new[]
        {
            MaxwellBootstrapper.SkillSmithAgentName, MaxwellBootstrapper.AgentSmithAgentName,
            MaxwellBootstrapper.LibrarySmithAgentName, MaxwellBootstrapper.WorkflowSmithAgentName,
        }.Contains(agentName, StringComparer.OrdinalIgnoreCase);

    /// <summary>The agents to offer as this project's default: Maxwell first, then yours in agents.json's order, without the specialized ones.</summary>
    public IReadOnlyList<AgentConfig> DefaultAgentChoices() =>
        LoadAgents()
            .Where(a => !IsSpecialized(a.Name))
            .OrderBy(a => string.Equals(a.Name, MaxwellBootstrapper.DefaultAgentName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

    /// <summary>This project's default agent, as saved (it may no longer be in agents.json); null when none was chosen.</summary>
    public string? GetProjectDefaultAgent() => LoadProjectSettings(GetProjectId()).DefaultAgent;

    /// <summary>Makes <paramref name="agentName"/> (an agent in agents.json) this project's default.</summary>
    public string SetProjectDefaultAgent(string agentName)
    {
        var agent = _config.GetAgentOrThrow(agentName);
        var projectId = GetProjectId();
        var settings = LoadProjectSettings(projectId);
        settings.DefaultAgent = agent.Name;
        SaveProjectSettings(projectId, settings);
        return agent.Name;
    }

    private void SaveProjectSettings(string projectId, ProjectSettings settings)
    {
        var file = _paths.GetProjectSettingsFile(projectId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(settings, SettingsJson));
    }

    /// <summary>What <c>maxwell-cli</c> alone opens in this folder: new (also when unset or unknown), last or ask.</summary>
    public string GetProjectStartWith() =>
        LoadProjectSettings(GetProjectId()).StartWith?.ToLowerInvariant() is { } mode && StartModes.All.Contains(mode) ? mode : StartModes.New;

    public void SetProjectStartWith(string mode)
    {
        mode = mode.ToLowerInvariant();
        if (!StartModes.All.Contains(mode))
        {
            throw new ArgumentException($"'{mode}' isn't new, last or ask", nameof(mode));
        }

        var projectId = GetProjectId();
        var settings = LoadProjectSettings(projectId);
        settings.StartWith = mode;
        SaveProjectSettings(projectId, settings);
    }

    /// <summary>This folder's chats, latest first - not the sessions of work, workflows or agents (like /sessions).</summary>
    public IReadOnlyList<SessionSummary> RecentChats() =>
        ListSessions().Where(s => !s.IsTask).OrderByDescending(s => s.UpdatedAt).ToList();

    /// <summary>Set by <see cref="ResolveAsync"/> when the project's default agent is no longer in agents.json (Maxwell was used).</summary>
    public string? MissingDefaultAgent { get; private set; }

    private static readonly System.Text.Json.JsonSerializerOptions SettingsJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private ProjectSettings LoadProjectSettings(string projectId)
    {
        var file = _paths.GetProjectSettingsFile(projectId);
        try
        {
            return File.Exists(file)
                ? System.Text.Json.JsonSerializer.Deserialize<ProjectSettings>(File.ReadAllText(file), SettingsJson) ?? new()
                : new();
        }
        catch (System.Text.Json.JsonException)
        {
            return new(); // a broken file: as if nothing was chosen
        }
    }

    /// <summary>The project's default agent when it still exists; notes it in <see cref="MissingDefaultAgent"/> otherwise.</summary>
    private string? UsableProjectDefault(string projectId)
    {
        MissingDefaultAgent = null;
        if (LoadProjectSettings(projectId).DefaultAgent is not { } name)
        {
            return null;
        }

        if (LoadAgents().Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return name;
        }

        MissingDefaultAgent = name;
        return null;
    }

    /// <summary>
    /// The SKILL.md of one of an agent's skills (skills/{agent}/{skill}/ in the project, then in
    /// ~/.maxwell), or null when the agent has no such skill.
    /// </summary>
    public string? FindAgentSkill(string agentName, string skillName)
    {
        if (skillName.IndexOfAny(['/', '\\']) >= 0 || skillName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var dir in new[] { _paths.GetWorkingAgentSkillsDir(agentName), _paths.GetHomeAgentSkillsDir(agentName) })
        {
            var file = Path.Combine(dir, skillName, "SKILL.md");
            if (File.Exists(file))
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>The id of the project (working directory) this process is running in, creating its .maxwell folders if needed.</summary>
    public string GetProjectId() => _bootstrapper.EnsureWorkingStructure().Id;

    /// <param name="toolSearchStrategy">How search_tools matches queries to catalog tools. Defaults to <see cref="LexicalToolSearchStrategy"/>.</param>
    public MaxwellSessionService(MaxwellPaths paths, IToolSearchStrategy? toolSearchStrategy = null)
    {
        _paths = paths;
        _bootstrapper = new MaxwellBootstrapper(paths);
        _config = new MaxwellConfigRepository(paths);
        _sessions = new SessionStore(paths);
        _tasks = new TaskStore(paths);
        _toolSearch = toolSearchStrategy ?? new LexicalToolSearchStrategy();
        _converters = Maxwell.Conversion.DocumentConverters.Default.WithCache(new Maxwell.Conversion.ConversionCache(paths.ConversionCacheDir));

        // Built-in providers register first, so a plugin can deliberately
        // override "OpenAI" (or add "Anthropic", "AzureOpenAI", ...) via
        // last-registration-wins in AgentProviderRegistry.
        _providers.Register("OpenAI", new OpenAIAgentProvider());
        _providers.Register("Anthropic", new AnthropicAgentProvider());

        _bootstrapper.EnsureHomeStructure(); // plugins live under the Home dir; make sure it exists before scanning it
        foreach (var (toolName, hints) in TaskBoardSearchHints.All.Concat(WorkflowSearchHints.All))
        {
            _toolHints[toolName] = hints;
        }

        var pluginTools = new List<AITool>();
        LoadedPlugins = new PluginLoader(_paths).LoadAll(_providers, pluginTools, _toolHints, _hooks);
        _pluginTools = pluginTools;
    }

    public async Task<ActiveSession> ResolveAsync(SessionResolutionRequest request)
    {
        _bootstrapper.EnsureHomeStructure();
        var project = _bootstrapper.EnsureWorkingStructure();

        var existingSummary = request.SessionId is not null
            ? _sessions.FindSummary(project.Id, request.SessionId)
            : null;

        var existingRecord = existingSummary is not null
            ? _sessions.LoadRecord(project.Id, existingSummary.SessionId)
            : null;

        if (request.Fork && existingRecord is null)
        {
            throw new InvalidOperationException($"There's no session '{request.SessionId}' in this project to fork.");
        }

        // Another agent on an existing session (--session X --agent Y, /switch X Y, /agent Y) is a
        // transfer: the same session continues with that agent. Its AgentSession is new - one agent's
        // session object isn't reused by another - and gets the conversation's messages, prepared by
        // HistoryTransfer. A fork does the same into a new session id.
        var isTransfer = existingRecord is not null && !request.Fork
            && request.AgentName is not null
            && !string.Equals(request.AgentName, existingRecord.Agent, StringComparison.OrdinalIgnoreCase);

        // --agent, then the resumed session's agent, then this project's default, then Maxwell.
        var agentName = request.AgentName
                         ?? existingRecord?.Agent
                         ?? UsableProjectDefault(project.Id)
                         ?? MaxwellBootstrapper.DefaultAgentName;

        var agentConfig = _config.GetAgentOrThrow(agentName);
        var connectionConfig = _config.GetConnectionOrThrow(agentConfig.Connection);

        var instructions = _config.LoadInstructions(agentName);
        var skillDirs = _config.GetSkillDirectories(agentName);
        var (skillTools, extraInstructions) = _skillLoader.Load(skillDirs);
        if (!string.IsNullOrWhiteSpace(extraInstructions))
        {
            instructions = $"{instructions}\n\n{extraInstructions}";
        }

        // Every agent gets a tool profile for free (Filesystem by default; see
        // AgentConfig.ToolProfile), rooted appropriately for that profile. These,
        // plus the skill mechanism's own tools, are the agent's "core" tools:
        // always loaded.
        var profile = Enum.TryParse<AgentToolProfile>(agentConfig.ToolProfile, ignoreCase: true, out var parsedProfile)
            ? parsedProfile
            : AgentToolProfile.Filesystem;

        // OS, shell, working directory and date. Only the Filesystem profile has a bash tool.
        // Loaded here (not just for the tools below): the environment names the extra folders to work in.
        var permissions = PermissionPolicy.Load(_paths, project.Id);
        permissions.WorkflowOfRun = runId => new Workflows.WorkflowRunStore(_paths.GetWorkflowRunsDir(project.Id)).Load(runId)?.Workflow;
        instructions = $"{instructions}\n\n{EnvironmentSection.Build(_paths.WorkingRoot, includeShell: profile == AgentToolProfile.Filesystem, permissions.Directories)}";

        var queueSection = request.IncludeTaskQueue ? BuildTaskQueueSection(project.Id, agentConfig.Name) : null;
        if (queueSection is not null)
        {
            instructions = $"{instructions}\n\n{queueSection}";
        }

        IReadOnlyList<AITool> builtInTools = profile switch
        {
            AgentToolProfile.SkillAuthoring => AgentToolset.CreateSkillAuthoringTools(_paths.HomeSkillsDir),
            AgentToolProfile.AgentAuthoring => AgentToolset.CreateAgentAuthoringTools(_paths, _config),
            AgentToolProfile.LibraryAuthoring => AgentToolset.CreateLibraryAuthoringTools(
                new LibraryTools(LoadLibraries(), _paths.WorkingRoot, LibraryTrust, () => null, LoadLibraries),
                new LibraryAuthoringTools(_paths, LibraryTrust, () => PermissionPrompt, () => AllowAllTools)),
            AgentToolProfile.WorkflowAuthoring => AgentToolset.CreateWorkflowAuthoringTools(
                new LibraryTools(LoadLibraries(), _paths.WorkingRoot, LibraryTrust, () => null, LoadLibraries),
                new Workflows.WorkflowAuthoringTools(this, () => PermissionPrompt, () => AllowAllTools)),
            _ => AgentToolset.CreateBuiltInTools(_paths.WorkingRoot, _converters),
        };

        // Everything else (the task board, plugin-contributed tools) is "discoverable":
        // not loaded up front, but reachable through search_tools/call_tool, so the
        // model's context only carries the tools it actually needs.
        var taskBoardTools = AgentToolset.CreateTaskBoardTools(_tasks, _config, project.Id, agentConfig.Name);
        var toolActivity = new ToolActivityRelay();

        // Workflows: agents that work on the project can list, launch and resume the user's workflows.
        IReadOnlyList<AITool> workflowTools = profile == AgentToolProfile.Filesystem
            ? AgentToolset.CreateWorkflowTools(new Workflows.WorkflowAgentTools(this, toolActivity))
            : [];
        IReadOnlyList<AITool> discoverableTools = [.. taskBoardTools, .. workflowTools, .. _pluginTools];

        List<AITool> coreTools = [.. builtInTools, .. skillTools];

        // Libraries: scripts in {Home,Working}/.maxwell/scripts/, for agents that work on the project.
        if (profile == AgentToolProfile.Filesystem && (agentConfig.Libraries ?? true))
        {
            var libraries = LoadLibraries();
            if (libraries.BuildInstructionsSection() is { } librarySection)
            {
                instructions = $"{instructions}\n\n{librarySection}";
                var libraryTools = new LibraryTools(libraries, _paths.WorkingRoot, LibraryTrust, () => LibraryApprover, LoadLibraries, toolActivity.Publish);
                coreTools.AddRange(AgentToolset.CreateLibraryTools(libraryTools));
            }
        }
        List<AIFunction> catalogTools = [];

        if (agentConfig.ToolDiscovery ?? true)
        {
            var pinned = new HashSet<string>(request.PinnedTools ?? [], StringComparer.OrdinalIgnoreCase);
            if (queueSection is not null)
            {
                // The queue section above tells the agent to use these, so don't make it search first.
                pinned.UnionWith(["claim_task", "complete_task", "fail_task"]);
            }

            foreach (var tool in discoverableTools)
            {
                // Only AIFunctions can be run through call_tool; any other kind of tool stays directly loaded.
                if (tool is AIFunction function && !pinned.Contains(function.Name))
                {
                    catalogTools.Add(function);
                }
                else
                {
                    coreTools.Add(tool);
                }
            }
        }
        else
        {
            coreTools.AddRange(discoverableTools);
        }

        // SessionId isn't known yet (it's only assigned below once we know
        // whether this is a new session or a resumed one), so HookSessionInfo is
        // built now with a placeholder and patched in place afterwards - the
        // wrapped tools close over this same instance, so by the time any tool
        // actually runs (during StreamAsync, always after this method returns)
        // it already has the real SessionId.
        var hookSession = new HookSessionInfo { AgentName = agentName, ProjectId = project.Id, SessionId = string.Empty };

        permissions.AllowAll = AllowAllTools;
        if (ExtraAllowRules is { Count: > 0 } extraRules)
        {
            permissions.AddTemporaryAllowRules(extraRules);
        }
        List<AITool> tools = WrapTools(coreTools, hookSession, toolActivity, permissions);

        if (catalogTools.Count > 0)
        {
            // Catalog tools are wrapped individually, so hooks and the activity display see
            // "create_task"/... by their real names. The meta-tools get no hooks: wrapping call_tool
            // would fire every hook twice for one call. search_tools is still reported as activity
            // (it's informative); call_tool isn't, since the tool it runs reports itself.
            var wrappedCatalog = WrapTools(catalogTools, hookSession, toolActivity, permissions).Cast<AIFunction>().ToList();
            tools.AddRange(AgentToolset.CreateToolDiscoveryTools(wrappedCatalog, _toolSearch, _toolHints)
                .Select(tool => tool is AIFunction { Name: "search_tools" } search ? new ObservedAIFunction(search, toolActivity) : tool));
            instructions = $"{instructions}\n\n{BuildToolDiscoverySection(wrappedCatalog)}";
        }

        // The window: agents.json's contextWindow, else what the server says (llama.cpp's /props,
        // Anthropic's models API; unknown for other servers).
        var provider = _providers.Resolve(connectionConfig.ClientType);
        var contextWindow = agentConfig.ContextWindow is > 0
            ? agentConfig.ContextWindow
            : (await provider.GetModelLimitsAsync(connectionConfig, agentConfig))?.ContextWindow;
        var contextGuard = new ContextGuard(contextWindow);

        var agent = provider.CreateAgent(
            connectionConfig, agentConfig, instructions, tools,
            decorateChatClient: inner => new ContextGuardChatClient(inner, contextGuard));

        AgentSession agentSession;
        SessionRecord record;
        bool isNewSession;
        SessionTransfer? transfer = null;

        if (existingRecord is not null && (isTransfer || request.Fork))
        {
            // A transfer updates existingRecord in place, so keep who had it before.
            var fromAgent = existingRecord.Agent;
            var history = await ReadHistoryAsync(agent, existingRecord);
            var crossAgent = !string.Equals(fromAgent, agentName, StringComparison.OrdinalIgnoreCase);
            if (crossAgent)
            {
                (history, transfer) = HistoryTransfer.Prepare(history, fromAgent, agentName, agentConfig.SupportsImages ?? true);
            }

            agentSession = await agent.CreateSessionAsync();
            if (history.Count > 0)
            {
                agentSession.SetInMemoryChatHistory(history);
            }

            record = request.Fork
                ? new SessionRecord
                {
                    SessionId = SessionStore.NewSessionId(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    BranchedFromSessionId = existingRecord.SessionId,
                    Turns = [.. existingRecord.Turns],
                    ContextTokens = existingRecord.ContextTokens,
                    Origin = SessionOrigins.Chat,
                }
                : existingRecord;
            record.Agent = agentName;
            record.Connection = connectionConfig.Name;
            record.Model = agentConfig.Model;
            if (crossAgent)
            {
                record.Turns.Add(new ChatTurnRecord
                {
                    Role = ChatTurnRecord.HandoffRole,
                    Content = $"{fromAgent} → {agentName}",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            // Saved now, so the transfer or the fork holds even if no prompt follows.
            record.SerializedThread = await agent.SerializeSessionAsync(agentSession);
            _sessions.SaveRecord(project.Id, record);
            isNewSession = request.Fork;
        }
        else if (existingRecord is not null)
        {
            agentSession = existingRecord.SerializedThread is { } serialized
                ? await agent.DeserializeSessionAsync(serialized)
                : await agent.CreateSessionAsync();
            record = existingRecord;
            isNewSession = false;
        }
        else
        {
            agentSession = await agent.CreateSessionAsync();
            record = new SessionRecord
            {
                SessionId = request.SessionId ?? SessionStore.NewSessionId(),
                Agent = agentName,
                Connection = connectionConfig.Name,
                Model = agentConfig.Model,
                CreatedAt = DateTimeOffset.UtcNow,

                // Started by an agent (maxwell-cli -t from a library, say): a task session, linked to its parent.
                Origin = Nesting.IsNested ? SessionOrigins.Task : request.Origin,
                ParentSessionId = Nesting.ParentSessionId,
            };
            isNewSession = true;
        }

        hookSession.SessionId = record.SessionId;

        // What a Maxwell started by this session's tools reports as its parent.
        NestedRun.SetActiveSession(record.SessionId);

        return new ActiveSession
        {
            Agent = agent,
            Session = agentSession,
            Record = record,
            ProjectId = project.Id,
            IsNewSession = isNewSession,
            Transfer = transfer,
            ForkedFrom = request.Fork ? existingRecord!.SessionId : null,
            AttachmentOptions = new AttachmentOptions
            {
                SupportsImages = agentConfig.SupportsImages ?? true,
                MaxImagePixels = agentConfig.MaxImagePixels is > 0 ? agentConfig.MaxImagePixels : null,
                Converters = _converters,
            },
            ToolActivity = toolActivity,
            Permissions = permissions,
            Context = ContextSettings.From(agentConfig, contextWindow),
            ContextGuard = contextGuard,
        };
    }

    /// <summary>This project's sessions, most recently used first.</summary>
    public IReadOnlyList<SessionSummary> ListSessions() =>
        _sessions.LoadIndex(GetProjectId()).OrderByDescending(s => s.UpdatedAt).ToList();

    /// <summary>
    /// How many prompts a session has: from the index, or - for sessions saved before the index counted
    /// them - from its file.
    /// </summary>
    public int CountTurns(SessionSummary summary) =>
        summary.Turns > 0 || summary.Title == "New session"
            ? summary.Turns
            : _sessions.LoadRecord(GetProjectId(), summary.SessionId)?.Turns.Count(t => t.Role == "user") ?? 0;

    /// <summary>
    /// The messages of a saved conversation, read through <paramref name="agent"/>: an AgentSession's
    /// state is the chat history the framework keeps (not provider-specific), so any agent can read it.
    /// </summary>
    private static async Task<List<ChatMessage>> ReadHistoryAsync(AIAgent agent, SessionRecord record)
    {
        if (record.SerializedThread is not { } serialized)
        {
            return [];
        }

        var saved = await agent.DeserializeSessionAsync(serialized);
        return saved.TryGetInMemoryChatHistory(out var messages) && messages is not null ? messages : [];
    }

    /// <summary>
    /// <c>/compact</c>: summarizes the conversation's older turns (keeping the last few word for word) and
    /// trims old tool output, then saves the session. Reports <see cref="ContextCompacting"/> then
    /// <see cref="ContextCompacted"/>.
    /// </summary>
    public async IAsyncEnumerable<StreamEvent> CompactAsync(
        ActiveSession session,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ContextCompacting(Automatic: false);
        var outcome = await CompactCoreAsync(session, alwaysSummarize: true, cancellationToken);
        yield return new ContextCompacted(outcome, Automatic: false);
    }

    /// <summary>What <c>/context</c> shows: the window, how full it is and what's in it.</summary>
    public ContextReport GetContextReport(ActiveSession session) =>
        ContextReport.Build(session.Context, session.Record.ContextTokens, ModelHistory(session));

    private static List<ChatMessage> ModelHistory(ActiveSession session) =>
        session.Session.TryGetInMemoryChatHistory(out var history) && history is not null ? history : [];

    private static bool ShouldAutoCompact(ActiveSession session) =>
        session.Context.AutoCompact
        && session.Context.ContextWindow is not null
        && (session.Context.IsNearlyFull(session.Record.ContextTokens) || session.ContextGuard.TrimmedSinceCompaction)
        && !(session.AutoCompactRetryAbove is { } retryAbove && (session.Record.ContextTokens ?? 0) <= retryAbove);

    private async Task<CompactionOutcome> CompactCoreAsync(ActiveSession session, bool alwaysSummarize, CancellationToken cancellationToken)
    {
        var history = ModelHistory(session);
        var compactor = new ContextCompactor(session.Agent.GetService<IChatClient>()
                                             ?? throw new InvalidOperationException("this agent has no chat client to summarize with"))
        {
            KeepTurns = session.Context.KeepTurns,
            TargetFraction = session.Context.CompactTarget,
        };

        var (compacted, outcome) = await compactor.CompactAsync(
            history, session.Record.ContextTokens, session.Context.ContextWindow, alwaysSummarize, cancellationToken);

        if (!outcome.Changed)
        {
            session.AutoCompactRetryAbove = (session.Record.ContextTokens ?? 0) + (session.Context.ContextWindow ?? 0) / 20;
            return outcome;
        }

        session.Session.SetInMemoryChatHistory(compacted);
        session.Record.ContextTokens = outcome.TokensAfter;
        session.ContextGuard.TrimmedSinceCompaction = false;
        session.AutoCompactRetryAbove = null;

        // The transcript keeps every turn; this marker shows where the model's view was compacted.
        session.Record.Turns.Add(new ChatTurnRecord
        {
            Role = ChatTurnRecord.CompactionRole,
            Content = $"context compacted: {ContextFormat.Describe(outcome)}",
            Timestamp = DateTimeOffset.UtcNow,
        });
        session.Record.SerializedThread = await session.Agent.SerializeSessionAsync(session.Session, cancellationToken: cancellationToken);
        _sessions.SaveRecord(session.ProjectId, session.Record);
        return outcome;
    }

    /// <summary>
    /// Sends one user turn and streams the assistant's reply chunk by chunk (via
    /// AIAgent.RunStreamingAsync), split into reasoning/"thinking" chunks and
    /// final-answer chunks (see <see cref="StreamChunk"/>). Persists the full
    /// turn (answer text + reasoning text + token usage + generation speed) and
    /// the updated session state once the stream completes.
    ///
    /// The assistant's <see cref="ChatTurnRecord"/> is appended to
    /// session.Record.Turns *before* this method returns, so callers can read
    /// session.Record.Turns[^1] right after draining the stream (see ChatConsole).
    /// </summary>
    /// <summary>
    /// Wraps each tool for live activity reporting (always), the hook pipeline (when a plugin
    /// registered hooks) and, for bash/write/edit, the permission policy:
    /// <c>ObservedAIFunction(HookedAIFunction(PermissionedAIFunction(tool)))</c> - so hooks can rewrite
    /// or block first, and permissions judge what would actually run.
    /// </summary>
    private List<AITool> WrapTools(IEnumerable<AITool> tools, HookSessionInfo hookSession, ToolActivityRelay activity, PermissionPolicy permissions) =>
        tools
            .Select(tool =>
            {
                if (tool is not AIFunction function)
                {
                    return tool;
                }

                var guarded = PermissionPolicy.GovernedTools.Contains(function.Name)
                    ? new PermissionedAIFunction(function, permissions, () => PermissionPrompt)
                    : function;
                var hooked = _hooks.HasHooks ? new HookedAIFunction(guarded, _hooks, hookSession) : guarded;
                return (AITool)new ObservedAIFunction(hooked, activity);
            })
            .ToList();

    /// <summary>
    /// Appended to an agent's instructions when some of its tools are behind search_tools. Lists
    /// the tool *names* only (cheap), as a nudge: a small model won't search for a capability
    /// it has no idea exists.
    /// </summary>
    private static string BuildToolDiscoverySection(IReadOnlyList<AIFunction> catalog) =>
        $"""
        ## Additional tools (on demand)

        Besides your core tools, more tools are available on demand so they don't crowd your context:
        {ToolCatalogTool.NameHint(catalog)}

        When a task needs something your core tools can't do, call search_tools with a short description
        of what you need (e.g. "assign work to another agent"). It returns each matching tool's
        description and parameters. Then run the tool with call_tool(name, arguments). Don't guess a
        tool's name or parameters - search first, then call.

        Tool names and descriptions are in English, so always write the search query in English, even
        when the user is writing in another language. If the results list several tools, read their
        descriptions and pick the one that fits what you actually need.
        """;

    /// <summary>
    /// The "you have mail" part of agent coordination: if tasks are waiting for
    /// this agent, say so in its instructions so it walks into its first turn
    /// already knowing. (Nothing pushes to a running agent - Maxwell is one process
    /// per invocation - so "checked at session start" is the signal.)
    /// </summary>
    private string? BuildTaskQueueSection(string projectId, string agentName)
    {
        var open = _tasks.Load(projectId)
            .Where(t => (t.Status is WorkItemStatus.Pending or WorkItemStatus.InProgress)
                        && string.Equals(t.AssignedAgent, agentName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.CreatedAt)
            .ToList();

        if (open.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.AppendLine("## Your task queue");
        builder.AppendLine();
        builder.AppendLine($"{open.Count} open task(s) are assigned to you on this project's task board:");
        foreach (var task in open)
        {
            builder.AppendLine($"- {task.Id} [{task.Status}] from {task.CreatedBy}: {task.Description}");
        }

        builder.AppendLine();
        builder.AppendLine(
            "Let the user know about them if it's relevant. To work on one: claim_task, do the work, then " +
            "complete_task (or fail_task if you can't). `maxwell-cli work` also runs pending tasks unattended.");
        return builder.ToString();
    }

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ActiveSession session,
        string userMessage,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var hookSession = new HookSessionInfo
        {
            AgentName = session.Record.Agent,
            ProjectId = session.ProjectId,
            SessionId = session.Record.SessionId,
        };

        userMessage = await _hooks.RunUserPromptAsync(hookSession, userMessage, cancellationToken);

        // The last reply left the context nearly full (or a request had to be trimmed): compact before sending more.
        if (ShouldAutoCompact(session))
        {
            yield return new ContextCompacting(Automatic: true);
            var outcome = await CompactCoreAsync(session, alwaysSummarize: false, cancellationToken);
            yield return new ContextCompacted(outcome, Automatic: true);
        }

        // @@path references become absolute paths in what the model gets (nothing is read); the
        // transcript keeps the prompt as typed. Like @file, after the hooks run.
        var typedMessage = userMessage;
        var (expanded, pathReferences) = PathReferences.Expand(userMessage, _paths.WorkingRoot);
        if (pathReferences.Count > 0)
        {
            userMessage = expanded;
            yield return new PathsReferenced(pathReferences);
        }

        // @file references are expanded after the hooks run, so a hook can still add/strip them.
        var parsed = AttachmentParser.Parse(userMessage, _paths.WorkingRoot);
        if (parsed.Missing.Count > 0)
        {
            yield return new AttachmentsMissing(parsed.Missing);
        }

        // One file at a time, announcing each first: a UI shows "converting report.pdf..." while
        // the (possibly slow) load runs, i.e. while the caller waits for the next event.
        var loader = new AttachmentLoader(session.AttachmentOptions, PasswordPrompt);
        List<LoadedAttachment> attachments = [];
        foreach (var reference in parsed.References)
        {
            yield return new AttachmentLoading(reference.DisplayPath, AttachmentLoader.DescribeActivity(reference));

            var loadTimer = Stopwatch.StartNew();
            var attachment = await loader.LoadAsync(reference, cancellationToken);
            attachments.Add(attachment);
            yield return new AttachmentLoaded(attachment.ToInfo(), loadTimer.Elapsed);
        }

        session.Record.Turns.Add(new ChatTurnRecord
        {
            Role = "user",
            Content = typedMessage,
            Timestamp = DateTimeOffset.UtcNow,
            Attachments = attachments.Count > 0 ? attachments.Select(a => a.ToInfo()).ToList() : null,
        });

        // Plain prompts keep going through the string overload exactly as before; prompts with
        // attachments become one multimodal user message (text + image/document parts).
        IEnumerable<ChatMessage> messages =
        [
            attachments.Count > 0
                ? AttachmentMessageBuilder.Build(userMessage, attachments)
                : new ChatMessage(ChatRole.User, userMessage),
        ];

        var fullReply = new StringBuilder();
        var reasoning = new StringBuilder();
        List<ToolCallRecord> toolCalls = [];
        Dictionary<string, ToolCallRecord> pendingToolCalls = [];

        // Collect the raw updates (not just their text) so we can reassemble a
        // full AgentResponse afterwards and read its Usage.
        List<AgentResponseUpdate> updates = [];

        var stopwatch = Stopwatch.StartNew();
        double? timeToFirstTokenSeconds = null;

        // The model's stream and the tools' live activity are two producers, so they meet in a
        // channel: the agent runs in the background writing text chunks into it, the tool wrappers
        // (ObservedAIFunction) write start/end events into it while a tool runs, and this method
        // just relays the channel to the caller. Reading the agent's stream directly would hold
        // tool events back until the tool had finished.
        var channel = Channel.CreateUnbounded<StreamEvent>(new UnboundedChannelOptions { SingleReader = true });
        using var pumpCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        session.ToolActivity.Attach(channel.Writer);
        session.ContextGuard.Trimmed = (before, after) => channel.Writer.TryWrite(new ContextTrimmed(before, after));

        // Usage of the last model call alone: a turn with tool calls makes several calls, and their sum
        // would count the conversation several times over.
        UsageDetails? lastCallUsage = null;

        var pump = Task.Run(async () =>
        {
            try
            {
                await foreach (var update in session.Agent.RunStreamingAsync(messages, session.Session, cancellationToken: pumpCancellation.Token))
                {
                    updates.Add(update);

                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case UsageContent usageContent:
                                lastCallUsage = usageContent.Details;
                                break;

                            case TextReasoningContent { Text.Length: > 0 } reasoningContent:
                                timeToFirstTokenSeconds ??= stopwatch.Elapsed.TotalSeconds;
                                reasoning.Append(reasoningContent.Text);
                                await _hooks.RunResponseChunkAsync(hookSession, reasoningContent.Text, isReasoning: true, pumpCancellation.Token);
                                channel.Writer.TryWrite(new StreamChunk(reasoningContent.Text, IsReasoning: true));
                                break;

                            case TextContent { Text.Length: > 0 } textContent:
                                timeToFirstTokenSeconds ??= stopwatch.Elapsed.TotalSeconds;
                                fullReply.Append(textContent.Text);
                                await _hooks.RunResponseChunkAsync(hookSession, textContent.Text, isReasoning: false, pumpCancellation.Token);
                                channel.Writer.TryWrite(new StreamChunk(textContent.Text, IsReasoning: false));
                                break;
                        }
                    }
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        var finished = false;
        try
        {
            while (await channel.Reader.WaitToReadAsync(CancellationToken.None))
            {
                while (channel.Reader.TryRead(out var streamEvent))
                {
                    if (streamEvent is ToolCallStarted started)
                    {
                        var startedRecord = new ToolCallRecord { Name = started.ToolName, Summary = started.Summary };
                        toolCalls.Add(startedRecord);
                        pendingToolCalls[started.CallId] = startedRecord;
                    }
                    else if (streamEvent is ToolCallCompleted completed && pendingToolCalls.Remove(completed.CallId, out var finishedRecord))
                    {
                        finishedRecord.DurationSeconds = completed.Duration.TotalSeconds;
                        finishedRecord.Succeeded = completed.Succeeded;
                        finishedRecord.Error = completed.Error;
                    }

                    yield return streamEvent;
                }
            }

            finished = true;
        }
        finally
        {
            session.ToolActivity.Detach();
            session.ContextGuard.Trimmed = null;

            // The caller stopped early (break / exception / cancellation): stop the agent too.
            if (!pump.IsCompleted)
            {
                await pumpCancellation.CancelAsync();
            }

            try
            {
                await pump;
            }
            catch (Exception)
            {
                // The pump never throws (it completes the channel with the error instead).
            }

            // Interrupted by the user (Ctrl+C / Esc): keep what was said so far in the transcript,
            // marked as such, so a resumed session shows where it stopped. (The model's own history
            // only records completed turns, so it won't treat the half answer as given.)
            if (!finished && cancellationToken.IsCancellationRequested)
            {
                session.Record.Turns.Add(new ChatTurnRecord
                {
                    Role = "assistant",
                    Agent = session.Record.Agent,
                    Content = fullReply.Length > 0 ? $"{fullReply}\n\n[interrupted]" : "[interrupted]",
                    Timestamp = DateTimeOffset.UtcNow,
                    Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null,
                    ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
                });
                _sessions.SaveRecord(session.ProjectId, session.Record);
            }
        }

        // WaitToReadAsync rethrows the agent's error once the channel is drained; reaching here
        // means the agent finished normally.
        stopwatch.Stop();

        AgentResponse response = updates.ToAgentResponse();
        UsageDetails? usage = response.Usage;

        TokenSpeed? speed = null;
        if (usage?.OutputTokenCount is { } outputTokens && outputTokens > 0 && stopwatch.Elapsed.TotalSeconds > 0)
        {
            speed = new TokenSpeed
            {
                OutputTokenCount = outputTokens,
                TotalDurationSeconds = stopwatch.Elapsed.TotalSeconds,
                TokensPerSecond = outputTokens / stopwatch.Elapsed.TotalSeconds,
                TimeToFirstTokenSeconds = timeToFirstTokenSeconds,
            };
        }

        var assistantReply = fullReply.ToString();
        var assistantReasoning = reasoning.Length > 0 ? reasoning.ToString() : null;

        session.Record.Turns.Add(new ChatTurnRecord
        {
            Role = "assistant",
            Agent = session.Record.Agent,
            Content = assistantReply,
            Timestamp = DateTimeOffset.UtcNow,
            Usage = usage,
            Reasoning = assistantReasoning,
            Speed = speed,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
        });

        if (usage is not null)
        {
            session.Record.CumulativeUsage ??= new UsageDetails();
            session.Record.CumulativeUsage.Add(usage);
        }

        if (lastCallUsage is not null)
        {
            session.Record.ContextTokens = lastCallUsage.TotalTokenCount
                                           ?? (lastCallUsage.InputTokenCount ?? 0) + (lastCallUsage.OutputTokenCount ?? 0);
        }

        session.Record.SerializedThread = await session.Agent.SerializeSessionAsync(session.Session);

        await _hooks.RunTurnCompletedAsync(hookSession, userMessage, assistantReply, assistantReasoning, usage, speed, cancellationToken);

        _sessions.SaveRecord(session.ProjectId, session.Record);
    }
}
