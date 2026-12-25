using System.Text.Json;
using Maxwell.Agents.Attachments;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Models;

/// <summary>
/// One entry in a project's sessions.json index file.
/// </summary>
public sealed class SessionSummary
{
    public string SessionId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Agent { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Set when this session is a /fork of another: the session it was copied from.</summary>
    public string? BranchedFromSessionId { get; set; }

    /// <summary>How many prompts the user sent (for /sessions).</summary>
    public int Turns { get; set; }

    /// <summary><see cref="SessionOrigins.Chat"/>, or <see cref="SessionOrigins.Task"/> (`work` and workflow steps). Null for old entries.</summary>
    public string? Origin { get; set; }

    /// <summary>For a session a nested Maxwell ran: the session whose agent started it (see <see cref="NestedRun"/>).</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>Whether `work` or a workflow ran this session - also for entries saved before <see cref="Origin"/> existed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTask => Origin == SessionOrigins.Task ||
                          (Origin is null && Title.StartsWith("You have been assigned a task", StringComparison.Ordinal));
}

public static class SessionOrigins
{
    public const string Chat = "chat";
    public const string Task = "task";
}

/// <summary>
/// Full content of a {sessionId}.json chat file: the agent-framework thread state
/// (so the conversation can be resumed with full model context) plus a
/// human-readable transcript (so the chat can be displayed/exported without
/// re-hydrating an AIAgent).
/// </summary>
public sealed class SessionRecord
{
    public string SessionId { get; set; } = string.Empty;
    public string Agent { get; set; } = string.Empty;
    public string Connection { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// Set when this session is a /fork of another (or the old `--agent` branching): the session it
    /// was copied from. Agent transfers keep the session's id: see <see cref="ChatTurnRecord.HandoffRole"/>.
    /// </summary>
    public string? BranchedFromSessionId { get; set; }

    /// <summary>
    /// Result of AIAgent.SerializeSessionAsync(session). Fed back into
    /// AIAgent.DeserializeSessionAsync(...) to resume the conversation with full
    /// model-visible context.
    /// </summary>
    public JsonElement? SerializedThread { get; set; }

    /// <summary>Human-readable transcript, oldest first.</summary>
    public List<ChatTurnRecord> Turns { get; set; } = new();

    /// <summary><see cref="SessionOrigins.Chat"/> or <see cref="SessionOrigins.Task"/>.</summary>
    public string? Origin { get; set; }

    /// <summary>For a session a nested Maxwell ran: the session whose agent started it.</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>
    /// Running total of token usage across every assistant turn in this session
    /// (built up via UsageDetails.Add(...) as each reply comes in).
    /// </summary>
    public UsageDetails? CumulativeUsage { get; set; }

    /// <summary>
    /// How much of the context window the conversation takes now, in tokens: the last model call's
    /// prompt + reply as the server counted them, or an estimate right after a compaction.
    /// </summary>
    public long? ContextTokens { get; set; }
}

public sealed class ChatTurnRecord
{
    /// <summary>The <see cref="Role"/> of a compaction marker.</summary>
    public const string CompactionRole = "compaction";

    /// <summary>The <see cref="Role"/> of a marker for the conversation moving to another agent ("Maxwell → Writer").</summary>
    public const string HandoffRole = "handoff";

    /// <summary>
    /// "user" | "assistant" | "compaction" (a marker: the model's view of everything before it was
    /// compacted; <see cref="Content"/> says how much) | "handoff" (a marker: another agent continues).
    /// </summary>
    public required string Role { get; set; }
    public required string Content { get; set; }
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>Assistant turns: the agent that answered (a session can change agents).</summary>
    public string? Agent { get; set; }

    /// <summary>
    /// Token usage for this specific turn (assistant turns only - populated from
    /// AgentResponse.Usage once the streamed reply completes).
    /// </summary>
    public UsageDetails? Usage { get; set; }

    /// <summary>
    /// Reasoning/"thinking" text the model produced en route to this reply
    /// (assistant turns only, from streamed TextReasoningContent items). Kept
    /// separate from Content, which is the final answer only.
    /// </summary>
    public string? Reasoning { get; set; }

    /// <summary>Generation speed for this turn (assistant turns only).</summary>
    public TokenSpeed? Speed { get; set; }

    /// <summary>
    /// Files referenced with @path in this turn (user turns only). Metadata only: the bytes /
    /// converted text the model saw live in <see cref="SessionRecord.SerializedThread"/>.
    /// </summary>
    public List<AttachmentInfo>? Attachments { get; set; }

    /// <summary>Tools the agent ran while producing this turn, in order (assistant turns only).</summary>
    public List<ToolCallRecord>? ToolCalls { get; set; }
}

/// <summary>One tool call made during an assistant turn - enough to show "what did it do", not the full result.</summary>
public sealed class ToolCallRecord
{
    public string Name { get; set; } = string.Empty;

    /// <summary>One-line summary of the arguments (the command, the path, ...).</summary>
    public string Summary { get; set; } = string.Empty;

    public double DurationSeconds { get; set; }
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Wall-clock generation speed for one streamed reply, derived from
/// UsageDetails.OutputTokenCount and a Stopwatch spanning the whole
/// RunStreamingAsync call (see MaxwellSessionService.StreamAsync).
/// </summary>
public sealed class TokenSpeed
{
    public long OutputTokenCount { get; set; }
    public double TotalDurationSeconds { get; set; }
    public double TokensPerSecond { get; set; }

    /// <summary>Time from sending the request to the first token (of any kind, reasoning or answer) arriving.</summary>
    public double? TimeToFirstTokenSeconds { get; set; }
}
