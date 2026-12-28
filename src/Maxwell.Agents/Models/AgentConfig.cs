namespace Maxwell.Agents.Models;

/// <summary>
/// One entry from {HomeDirectory}/.maxwell/agents.json, e.g.:
/// { "name": "Maxwell", "connection": "llama-cpp", "model": "gemma" }
/// </summary>
public sealed class AgentConfig
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Name of the <see cref="ConnectionConfig"/> to use.</summary>
    public string Connection { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Which OpenAI wire protocol to use: "ChatCompletion" or "ResponsesApi".
    /// Optional - defaults to "ChatCompletion" in <see cref="Providers.OpenAIAgentProvider"/>
    /// when omitted or unrecognized. llama.cpp's server only supports the
    /// Chat Completions API today: pointing it at the Responses API fails with
    /// "llama.cpp does not support 'previous_response_id'." Set this to
    /// "ResponsesApi" only for backends that actually support it (e.g. real
    /// OpenAI, or a proxy that does) - that's also what's needed to get
    /// reasoning/"thinking" content back on streamed replies.
    /// </summary>
    public string? ClientType { get; set; }

    /// <summary>
    /// Which built-in tool set this agent gets: "Filesystem" (default) gives
    /// read/bash/edit/write rooted at the working directory; "SkillAuthoring"
    /// gives read/edit/write/validate_skill rooted at {HomeDirectory}/.maxwell/skills/
    /// instead, with no bash access - see <see cref="Tools.AgentToolset"/>. Skill-
    /// and plugin-contributed tools are layered on top regardless of profile.
    /// </summary>
    public string? ToolProfile { get; set; }

    /// <summary>
    /// Whether this agent reaches its non-essential tools (task board, plugin tools) through
    /// search_tools/call_tool instead of having them all loaded up front. Defaults to true
    /// when omitted - it keeps the tool list in the model's context short. Set to false to
    /// load every tool directly, e.g. for a capable hosted model where native function
    /// calling for each tool is more reliable than the call_tool indirection.
    /// </summary>
    public bool? ToolDiscovery { get; set; }

    /// <summary>
    /// Whether this agent's model accepts images natively, so <c>@picture.png</c> in a prompt is
    /// sent as an image part. Defaults to true when omitted. For llama.cpp this needs the model's
    /// multimodal projector loaded (<c>llama-server --mmproj ...</c>, or <c>-hf</c> with a repo
    /// that ships one); set it to false for text-only models, and @images are then skipped with
    /// a warning instead of the request failing.
    /// </summary>
    public bool? SupportsImages { get; set; }

    /// <summary>
    /// Largest image, in pixels, sent to this agent's model: bigger <c>@</c> images are shrunk to it
    /// first, keeping their proportions (e.g. 1000000: a 1400x900 screenshot goes as 1247x801). For
    /// servers that crash or crawl on big images. Omitted: images are sent as they are.
    /// </summary>
    public long? MaxImagePixels { get; set; }

    /// <summary>
    /// Whether this agent gets the libraries in {Home,Working}/.maxwell/scripts/ (catalog in its
    /// instructions plus get_library/run_library). Defaults to true when omitted; only agents with
    /// the default Filesystem tool profile get them.
    /// </summary>
    public bool? Libraries { get; set; }

    /// <summary>
    /// The model's context window in tokens. Optional: when omitted, Maxwell asks the llama.cpp server
    /// (<c>GET /props</c>, its <c>-c</c>/<c>--ctx-size</c>). Set it for servers that can't say, or to
    /// make Maxwell treat the window as smaller than it is.
    /// </summary>
    public int? ContextWindow { get; set; }

    /// <summary>
    /// Whether Maxwell compacts the conversation by itself when the context gets full (see
    /// <see cref="CompactAt"/>). Defaults to true. When false, it only warns; <c>/compact</c> still works.
    /// </summary>
    public bool? AutoCompact { get; set; }

    /// <summary>
    /// How full the context window may get (0.1-0.95) before Maxwell compacts it before the next
    /// message. Defaults to 0.8.
    /// </summary>
    public double? CompactAt { get; set; }

    /// <summary>How many recent user turns compaction keeps word for word (1-20). Defaults to 4.</summary>
    public int? CompactKeepTurns { get; set; }

    /// <summary>
    /// Fraction of the context window a compaction aims to leave in use (default 0.4; kept at least 0.1
    /// below <see cref="CompactAt"/>). Fewer recent turns are kept word for word when that's what it takes.
    /// </summary>
    public double? CompactTarget { get; set; }

    /// <summary>
    /// The longest reply, in tokens. Anthropic only (the API requires a limit): defaults to the model's
    /// own maximum, capped at 32,000.
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// Anthropic prompt caching: "5m" (the default), "1h", or "off". Each call of an agent resends the
    /// whole conversation; with the cache, the part already sent is read at about a tenth of the price.
    /// </summary>
    public string? PromptCache { get; set; }

    /// <summary>Anthropic: "adaptive" (the default - the model decides how much to think) or "off".</summary>
    public string? Thinking { get; set; }

    /// <summary>Anthropic: how much effort the model puts in - "low", "medium", "high", "xhigh" or "max". Default: the model's.</summary>
    public string? Effort { get; set; }
}
