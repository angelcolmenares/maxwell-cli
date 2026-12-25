using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>What moving a conversation to another agent changed in it (for the CLI's message).</summary>
/// <param name="FromAgent">The agent that had the conversation.</param>
/// <param name="Messages">Messages carried over (not counting the handoff note).</param>
/// <param name="RemovedReasoning">"Thinking" blocks dropped: another model can't take them (Claude's are signed).</param>
/// <param name="RemovedImages">Images replaced by a note, for an agent with <c>supportsImages: false</c>.</param>
public sealed record SessionTransfer(string FromAgent, int Messages, int RemovedReasoning, int RemovedImages);

/// <summary>
/// Prepares a conversation's messages for another agent - <c>/agent</c>, <c>/switch &lt;id&gt; &lt;agent&gt;</c>,
/// <c>/fork &lt;agent&gt;</c>. Everything the user and the agents said, and the tool calls with their
/// results, is kept: it's what happened. What only the old model can use is dropped: its reasoning
/// ("thinking" - Anthropic rejects blocks it didn't sign, and another model gains nothing from them),
/// and, when the new agent can't see images, the images (a note says one was there). A user/assistant
/// pair at the end tells the new agent it's taking over, so it doesn't mistake the earlier replies
/// for its own instructions or repeat finished work. The new agent's own instructions and tools come
/// with its session, as always.
/// </summary>
public static class HistoryTransfer
{
    public static (List<ChatMessage> Messages, SessionTransfer Transfer) Prepare(
        IReadOnlyList<ChatMessage> history, string fromAgent, string toAgent, bool supportsImages)
    {
        var messages = new List<ChatMessage>();
        var reasoning = 0;
        var images = 0;

        foreach (var message in history)
        {
            var contents = new List<AIContent>();
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextReasoningContent:
                        reasoning++;
                        break;

                    case DataContent data when !supportsImages && data.HasTopLevelMediaType("image"):
                        images++;
                        contents.Add(new TextContent($"[An image ({data.MediaType}{(data.Name is { } name ? $", {name}" : string.Empty)}) was here; {toAgent} can't see images.]"));
                        break;

                    default:
                        contents.Add(content);
                        break;
                }
            }

            // A reply that was only reasoning leaves nothing to keep.
            if (contents.Count == 0)
            {
                continue;
            }

            messages.Add(new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                MessageId = message.MessageId,
                CreatedAt = message.CreatedAt,
                AdditionalProperties = message.AdditionalProperties,
            });
        }

        var carried = messages.Count;
        if (carried > 0)
        {
            messages.Add(new ChatMessage(ChatRole.User,
                $"[Maxwell: from here on you, {toAgent}, continue this conversation. The assistant replies above were " +
                $"written by {fromAgent}, with its own instructions and tools - you have yours. Pick up where it left off " +
                "rather than starting over or redoing finished work.]"));
            messages.Add(new ChatMessage(ChatRole.Assistant, $"Understood - I'm {toAgent}, and I'll continue from here."));
        }

        return (messages, new SessionTransfer(fromAgent, carried, reasoning, images));
    }
}
