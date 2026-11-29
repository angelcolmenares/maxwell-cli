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
///   from the tool wrapper (not after the fact), so a long <c>bash</c> call can show a spinner.</item>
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
