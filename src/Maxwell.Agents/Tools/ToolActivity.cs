using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Tools;

/// <summary>
/// Where an <see cref="ObservedAIFunction"/> sends its start/end events. One per
/// <see cref="ActiveSession"/>: the session's tools are created once and close over it, and
/// <see cref="MaxwellSessionService.StreamAsync"/> attaches the current turn's channel for the
/// duration of the turn. Outside a turn (nothing attached) events are simply dropped.
/// </summary>
internal sealed class ToolActivityRelay
{
    private volatile ChannelWriter<StreamEvent>? _writer;

    public void Attach(ChannelWriter<StreamEvent> writer) => _writer = writer;

    public void Detach() => _writer = null;

    public void Publish(StreamEvent streamEvent) => _writer?.TryWrite(streamEvent);
}

/// <summary>
/// Reports every invocation of a tool as <see cref="ToolCallStarted"/> / <see cref="ToolCallCompleted"/>,
/// with exact timing, while the tool runs. Wraps the outside of the hook wrapper, so it sees the
/// arguments hooks rewrote and the "blocked" result when a hook vetoes the call.
///
/// Why not read tool calls off the model's update stream: Microsoft.Extensions.AI's function
/// invocation reports a batch's results only after every call in the batch has run, so a UI could
/// neither show a call as "running" nor time each call.
/// </summary>
internal sealed class ObservedAIFunction(AIFunction inner, ToolActivityRelay relay) : AIFunction
{
    public override string Name => inner.Name;

    public override string Description => inner.Description;

    public override JsonElement JsonSchema => inner.JsonSchema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var callId = Guid.NewGuid().ToString("N");
        var argumentsCopy = new Dictionary<string, object?>(arguments, StringComparer.Ordinal);
        relay.Publish(new ToolCallStarted(callId, inner.Name, ToolCallFormatting.Summarize(argumentsCopy), argumentsCopy));

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await inner.InvokeAsync(arguments, cancellationToken);
            var text = ToolCallFormatting.ToText(result);

            var blocked = text.StartsWith(ToolCallFormatting.BlockedPrefix, StringComparison.Ordinal);
            relay.Publish(new ToolCallCompleted(
                callId,
                inner.Name,
                stopwatch.Elapsed,
                Succeeded: !blocked,
                ResultPreview: blocked ? null : ToolCallFormatting.Preview(text),
                Error: blocked ? text[ToolCallFormatting.BlockedPrefix.Length..].Trim() : null));

            return result;
        }
        catch (Exception ex)
        {
            relay.Publish(new ToolCallCompleted(
                callId,
                inner.Name,
                stopwatch.Elapsed,
                Succeeded: false,
                ResultPreview: null,
                Error: ex is OperationCanceledException ? "cancelled" : ex.Message));
            throw;
        }
    }
}

/// <summary>Turns tool arguments and results into short, single-line text for display.</summary>
public static class ToolCallFormatting
{
    /// <summary>What <c>HookedAIFunction</c> returns when a hook blocks a call.</summary>
    internal const string BlockedPrefix = "Tool call blocked:";

    // The argument that best says what a call does, for the common tool shapes.
    private static readonly string[] PrimaryArguments =
        ["command", "path", "file_path", "filePath", "query", "url", "name", "taskId", "pattern"];

    /// <summary>
    /// One line describing a call: its "primary" argument (the bash command, the file path, the
    /// search query, ...) when it has one, otherwise <c>key=value</c> pairs.
    /// </summary>
    public static string Summarize(IReadOnlyDictionary<string, object?> arguments, int maxLength = 120)
    {
        if (arguments.Count == 0)
        {
            return string.Empty;
        }

        foreach (var key in PrimaryArguments)
        {
            if (arguments.TryGetValue(key, out var value) && ToText(value) is { Length: > 0 } text)
            {
                return Shorten(text, maxLength);
            }
        }

        if (arguments.Count == 1)
        {
            return Shorten(ToText(arguments.First().Value), maxLength);
        }

        return Shorten(string.Join(", ", arguments.Select(pair => $"{pair.Key}={ToText(pair.Value)}")), maxLength);
    }

    /// <summary>The first part of a tool's result, on one line.</summary>
    public static string Preview(string text, int maxLength = 160) => Shorten(text, maxLength);

    /// <summary>
    /// A tool's return value (or an argument value) as plain text. AIFunctionFactory-created
    /// functions hand back their return value serialized as a <see cref="JsonElement"/>, so JSON
    /// strings are unwrapped rather than shown in quotes with escaped newlines.
    /// </summary>
    public static string ToText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => string.Empty,
        JsonElement element => element.GetRawText(),
        _ => JsonSerializer.Serialize(value),
    };

    private static string Shorten(string text, int maxLength)
    {
        var singleLine = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= maxLength ? singleLine : singleLine[..(maxLength - 1)] + "…";
    }
}
