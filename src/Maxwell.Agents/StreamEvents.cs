using Maxwell.Agents.Attachments;

namespace Maxwell.Agents;

/// <summary>
/// Everything <see cref="MaxwellSessionService.StreamAsync"/> reports while a turn runs, in order.
/// A UI switches on the concrete type:
///
/// <list type="bullet">
///   <item><see cref="AttachmentsMissing"/>, then per @file <see cref="AttachmentLoading"/> → <see cref="AttachmentLoaded"/>
///   (before the model is called - converting a big PDF can take a while, so show progress);</item>
///   <item><see cref="StreamChunk"/>: answer text, or reasoning/"thinking" text when <see cref="StreamChunk.IsReasoning"/>;</item>
///   <item><see cref="ToolCallStarted"/> → <see cref="ToolCallCompleted"/> around every tool the model runs, reported live
///   from the tool wrapper (not after the fact), so a long <c>bash</c> call can show a spinner;</item>
///   <item><see cref="ContextCompacting"/> → <see cref="ContextCompacted"/> before the message is sent, when the
///   context window was nearly full; <see cref="ContextTrimmed"/> when old tool output had to be trimmed mid-turn.</item>
/// </list>
/// </summary>
public abstract record StreamEvent;

/// <summary>
/// A piece of the streamed reply. <see cref="IsReasoning"/> is true for reasoning/"thinking" text
/// (streamed TextReasoningContent) and false for the model's actual answer (TextContent), so callers
/// can render the two differently instead of mixing them together.
/// </summary>
public sealed record StreamChunk(string Text, bool IsReasoning) : StreamEvent;

/// <summary>Tokens in the prompt that looked like @files (had an extension or a separator) but don't exist.</summary>
public sealed record AttachmentsMissing(IReadOnlyList<string> Tokens) : StreamEvent;

/// <summary>An @file is about to be read; <see cref="Activity"/> says how (e.g. "converting with markitdown").</summary>
public sealed record AttachmentLoading(string Path, string Activity) : StreamEvent;

/// <summary>An @file was read (or failed - see <see cref="AttachmentInfo.Error"/>).</summary>
public sealed record AttachmentLoaded(AttachmentInfo Attachment, TimeSpan Elapsed) : StreamEvent;

/// <summary>
/// The model started a tool call. Tools run through <c>call_tool</c> are reported under their real
/// name (e.g. <c>create_task</c>), not as <c>call_tool</c>.
/// </summary>
/// <param name="CallId">Pairs this event with its <see cref="ToolCallCompleted"/>.</param>
/// <param name="ToolName">The tool's name.</param>
/// <param name="Summary">One short line describing the call, e.g. the bash command or the file path.</param>
/// <param name="Arguments">The arguments as the tool received them (after any hook rewrote them).</param>
public sealed record ToolCallStarted(
    string CallId,
    string ToolName,
    string Summary,
    IReadOnlyDictionary<string, object?> Arguments) : StreamEvent;

/// <summary>A tool call finished.</summary>
/// <param name="Succeeded">False when the tool threw (the model gets the error) or a hook blocked it.</param>
/// <param name="ResultPreview">First part of the result, on one line, for display.</param>
/// <param name="Error">The exception message or block reason, when <paramref name="Succeeded"/> is false.</param>
public sealed record ToolCallCompleted(
    string CallId,
    string ToolName,
    TimeSpan Duration,
    bool Succeeded,
    string? ResultPreview,
    string? Error) : StreamEvent;

public enum ToolProgressKind
{
    Info,
    Success,
    Failure,
}

/// <summary>
/// A long-running tool reporting what it's doing while it runs - run_workflow's steps starting and
/// finishing. Shown as lines under the tool's running line; the tool's own result still comes last.
/// </summary>
public sealed record ToolProgress(string ToolName, string Message, ToolProgressKind Kind = ToolProgressKind.Info) : StreamEvent;

/// <summary>The prompt's @@path references: the agent got these paths (not the files).</summary>
public sealed record PathsReferenced(IReadOnlyList<Attachments.PathReference> References) : StreamEvent;

/// <summary>
/// Maxwell is compacting the conversation (summarizing older turns, trimming old tool output) - before a
/// message when the context was nearly full (<paramref name="Automatic"/>), or because of <c>/compact</c>.
/// Can take a while: the model writes the summary. <see cref="ContextCompacted"/> follows.
/// </summary>
public sealed record ContextCompacting(bool Automatic) : StreamEvent;

/// <summary>A compaction finished; <see cref="Context.CompactionOutcome.Changed"/> is false when there was nothing to compact.</summary>
public sealed record ContextCompacted(Context.CompactionOutcome Outcome, bool Automatic) : StreamEvent;

/// <summary>
/// In the middle of a turn, a request would have come close to the context window, so the output of
/// older tool calls was trimmed for it (≈ tokens before and after). The stored history is compacted
/// before the next message.
/// </summary>
public sealed record ContextTrimmed(long TokensBefore, long TokensAfter) : StreamEvent;
