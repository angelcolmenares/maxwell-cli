using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Context;

/// <summary>
/// Rough token counts for chat messages, without a tokenizer: about four characters per token for
/// text, a flat cost for images. Good enough to decide *whether* to trim or compact and to show
/// "≈" figures; the real numbers come back from the server with each reply
/// (see <see cref="ContextGuardChatClient"/>, which calibrates against them).
/// </summary>
internal static class ContextEstimator
{
    /// <summary>What an image roughly costs a vision model, whatever its size in bytes.</summary>
    public const int ImageTokens = 1000;

    /// <summary>Per-message framing (role markers, separators) in the chat template.</summary>
    private const int MessageOverhead = 4;

    public static long Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(Estimate);

    public static long Estimate(ChatMessage message) =>
        MessageOverhead + message.Contents.Sum(Estimate);

    public static long Estimate(AIContent content) => content switch
    {
        TextContent text => Chars(text.Text),
        TextReasoningContent reasoning => Chars(reasoning.Text),
        FunctionCallContent call => Chars(call.Name) + Chars(Serialize(call.Arguments)),
        FunctionResultContent result => Chars(ResultText(result.Result)),
        DataContent data when data.HasTopLevelMediaType("image") => ImageTokens,
        DataContent data => data.Data.Length / 4,
        _ => 0,
    };

    /// <summary>The system prompt and tool definitions sent with each request.</summary>
    public static long EstimateOverhead(ChatOptions? options)
    {
        if (options is null)
        {
            return 0;
        }

        long total = Chars(options.Instructions);
        foreach (var tool in options.Tools ?? [])
        {
            total += Chars(tool.Name) + Chars(tool.Description);
            if (tool is AIFunctionDeclaration function)
            {
                total += Chars(function.JsonSchema.GetRawText());
            }
        }

        return total;
    }

    /// <summary>A tool result as the model sees it: strings as-is, anything else as JSON.</summary>
    public static string ResultText(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        _ => Serialize(result),
    };

    private static string Serialize(object? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        try
        {
            return JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);
        }
        catch (Exception)
        {
            return value.ToString() ?? string.Empty;
        }
    }

    private static long Chars(string? text) => string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;
}
