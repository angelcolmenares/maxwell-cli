using System.Text;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>
/// The strong step of compaction: asks the model to summarize the older part of the conversation,
/// which is then replaced by that summary.
/// </summary>
internal static class ConversationSummarizer
{
    internal const string SystemPrompt =
        """
        You compress a conversation between a user and an AI assistant so the assistant can continue the work
        with a much shorter context. Write a summary of the conversation you are given that keeps:
        - what the user asked for and their goals, preferences and constraints;
        - decisions that were made and why;
        - important facts, names, numbers, file paths, commands and their outcomes;
        - what is finished, what is still pending, and any open questions.
        Leave out pleasantries and anything the assistant would not need. Use short bullet points, at most
        about 400 words. Write in the language the user writes in. Output only the summary.
        """;

    /// <summary>How much of each tool result goes into the text to summarize.</summary>
    private const int ToolResultChars = 300;

    /// <summary>
    /// Asks <paramref name="client"/> for a summary of <paramref name="messages"/>. The transcript sent is
    /// capped at <paramref name="maxInputTokens"/> (≈ tokens): if it's longer, its middle is left out.
    /// </summary>
    public static async Task<string> SummarizeAsync(
        IChatClient client, IReadOnlyList<ChatMessage> messages, long maxInputTokens, CancellationToken cancellationToken)
    {
        var transcript = Cap(Render(messages), maxInputTokens * 4);
        // Streamed, like every other call Maxwell makes: some servers only stream, and Esc stops it promptly.
        var response = await client.GetStreamingResponseAsync(
            [
                new ChatMessage(ChatRole.System, SystemPrompt),
                new ChatMessage(ChatRole.User, $"Summarize this conversation:\n\n{transcript}"),
            ],
            new ChatOptions { MaxOutputTokens = 1024 },
            cancellationToken).ToChatResponseAsync(cancellationToken);

        var summary = response.Text.Trim();
        if (summary.Length == 0)
        {
            throw new InvalidOperationException("the model returned an empty summary");
        }

        return summary;
    }

    /// <summary>The conversation as plain text: who said what, which tools ran, short tool results.</summary>
    internal static string Render(IEnumerable<ChatMessage> messages)
    {
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent { Text.Length: > 0 } part:
                        text.Append(message.Role == ChatRole.User ? "User: " : "Assistant: ").AppendLine(part.Text.Trim());
                        break;

                    case FunctionCallContent call:
                        var arguments = string.Join(", ", (call.Arguments ?? new Dictionary<string, object?>())
                            .Select(a => $"{a.Key}={Clip(ContextEstimator.ResultText(a.Value), 200)}"));
                        text.AppendLine($"Assistant ran tool {call.Name}({arguments})");
                        break;

                    case FunctionResultContent result:
                        text.AppendLine($"Tool result: {Clip(ContextEstimator.ResultText(result.Result), ToolResultChars)}");
                        break;

                    case DataContent data:
                        text.AppendLine($"User attached {(data.HasTopLevelMediaType("image") ? "an image" : "a file")}{(data.Name is { Length: > 0 } name ? $" ({name})" : "")}");
                        break;
                }
            }

            text.AppendLine();
        }

        return text.ToString().TrimEnd();
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text.ReplaceLineEndings(" ") : text[..max].ReplaceLineEndings(" ") + " …";

    private static string Cap(string text, long maxChars)
    {
        if (text.Length <= maxChars || maxChars < 200)
        {
            return text;
        }

        var half = (int)(maxChars / 2);
        return $"{text[..half]}\n\n[… {text.Length - 2 * half} characters of the conversation left out …]\n\n{text[^half..]}";
    }
}
