namespace Maxwell.Agents;

/// <summary>
/// One piece of a streamed reply. <see cref="IsReasoning"/> is true for
/// reasoning/"thinking" text (from streamed TextReasoningContent items) and
/// false for the model's actual answer text (TextContent), so callers can
/// render the two differently instead of mixing them together.
///
/// When the prompt has @attachments, the stream starts with one chunk per attachment
/// (empty <see cref="Text"/>, <see cref="Attachment"/> set) before anything from the model,
/// so a UI can show "attached report.pdf (converted, 12,345 chars)" right away.
/// </summary>
public readonly record struct StreamChunk(string Text, bool IsReasoning, Attachments.AttachmentInfo? Attachment = null)
{
    /// <summary>Paths in the prompt that looked like @files but don't exist.</summary>
    public IReadOnlyList<string>? MissingAttachments { get; init; }
}
