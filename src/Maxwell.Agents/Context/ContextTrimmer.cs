using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>
/// The gentle step of compaction: shortens the bulky parts of older messages - tool results
/// (whole files, long command output), long tool arguments (a file passed to <c>write</c>) and
/// @file attachments - drops their "thinking" (the model already acted on it), and leaves the
/// conversation itself (what the user asked, what the agent answered) untouched. Tool calls stay paired with their results, so the history stays valid.
///
/// Never mutates its input: changed messages are copies.
/// </summary>
internal static class ContextTrimmer
{
    /// <summary>Content longer than this many characters gets trimmed.</summary>
    public const int MaxChars = 1500;

    /// <summary>How much of trimmed content is kept, so the model still knows roughly what it was.</summary>
    public const int KeepChars = 400;

    /// <param name="messages">The history (or request) to trim.</param>
    /// <param name="protectFrom">Messages from this index on are left as they are (the recent turns).</param>
    /// <returns>The trimmed list, and whether anything changed.</returns>
    public static (List<ChatMessage> Messages, bool Changed) Trim(IReadOnlyList<ChatMessage> messages, int protectFrom)
    {
        var result = new List<ChatMessage>(messages.Count);
        var changed = false;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (i >= protectFrom)
            {
                result.Add(message);
                continue;
            }

            var trimmed = TrimMessage(message);
            changed |= !ReferenceEquals(trimmed, message);
            if (trimmed.Contents.Count > 0 || message.Contents.Count == 0)
            {
                result.Add(trimmed); // a message that was only "thinking" goes entirely
            }
        }

        return (result, changed);
    }

    private static ChatMessage TrimMessage(ChatMessage message)
    {
        List<AIContent>? contents = null;
        for (var i = 0; i < message.Contents.Count; i++)
        {
            var original = message.Contents[i];

            // A user message's first part is what they typed; later parts are @file attachments.
            var isAttachment = message.Role == ChatRole.User && i > 0;
            var replacement = original is TextReasoningContent ? null : TrimContent(original, isAttachment);
            if (!ReferenceEquals(replacement, original))
            {
                contents ??= [.. message.Contents];
                contents[i] = replacement!;
            }
        }

        contents?.RemoveAll(content => content is null);

        if (contents is null)
        {
            return message;
        }

        return new ChatMessage(message.Role, contents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties,
        };
    }

    private static AIContent TrimContent(AIContent content, bool isAttachment)
    {
        switch (content)
        {
            case FunctionResultContent result:
            {
                var text = ContextEstimator.ResultText(result.Result);
                return text.Length > MaxChars ? new FunctionResultContent(result.CallId, Shorten(text)) : content;
            }

            case FunctionCallContent call when call.Arguments is { Count: > 0 } arguments:
            {
                Dictionary<string, object?>? shortened = null;
                foreach (var (name, value) in arguments)
                {
                    var text = value as string ?? (value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element ? element.GetString() : null);
                    if (text is { Length: > MaxChars })
                    {
                        shortened ??= new Dictionary<string, object?>(arguments);
                        shortened[name] = Shorten(text);
                    }
                }

                return shortened is null ? content : new FunctionCallContent(call.CallId, call.Name, shortened);
            }

            case TextContent text when isAttachment && text.Text.Length > MaxChars:
                return new TextContent(Shorten(text.Text));

            case DataContent data when isAttachment:
                return new TextContent($"[{Describe(data)} removed by Maxwell to save context]");

            default:
                return content;
        }
    }

    private static string Describe(DataContent data) =>
        (data.HasTopLevelMediaType("image") ? "image" : "attachment") + (data.Name is { Length: > 0 } name ? $" {name}" : "");

    internal static string Shorten(string text) =>
        $"{text[..KeepChars]}\n… [{text.Length - KeepChars} more characters trimmed by Maxwell to save context]";
}
