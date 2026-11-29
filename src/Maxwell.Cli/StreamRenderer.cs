using Maxwell.Agents;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Models;

namespace Maxwell.Cli;

/// <summary>
/// Draws one agent turn's <see cref="StreamEvent"/>s on the console - shared by the chat and
/// <c>maxwell-cli work</c> so both look the same:
///
/// <code>
///   [attach] docs/report.pdf (PDF → markdown, 48,210 chars, 6.2s)
/// Maxwell> Let me check the tests.
///   ✓ bash  dotnet test  12.4s
///   ✗ read_file  src/missing.cs  0.0s - file not found
/// Maxwell> All 181 tests pass.
/// </code>
///
/// While an attachment loads or a tool runs, its line is a spinner with the elapsed time,
/// replaced in place when it finishes.
/// </summary>
internal sealed class StreamRenderer(string agentName)
{
    private enum Mode
    {
        None,
        Reasoning,
        Answer,
    }

    private readonly object _consoleLock = new();
    private Mode _mode = Mode.None;
    private bool _atLineStart = true;
    private ActivityIndicator? _activity;
    private string? _activityCallId;

    // The running tool's argument summary, kept for its final "✓ name  summary  1.2s" line.
    private string _toolSummary = string.Empty;

    /// <summary>Also print the first part of each tool's result under its line (<c>/verbose</c> in the chat).</summary>
    public bool ShowToolOutput { get; set; }

    public void Handle(StreamEvent streamEvent)
    {
        switch (streamEvent)
        {
            case AttachmentsMissing missing:
                lock (_consoleLock)
                {
                    EnsureLineStart();
                    foreach (var token in missing.Tokens)
                    {
                        WriteLine($"  [attach] {token}: file not found, sent as plain text", ConsoleColor.Yellow);
                    }
                }

                break;

            case AttachmentLoading loading:
                StartActivity(null, elapsed => $"{loading.Path}: {loading.Activity}…{ElapsedSuffix(elapsed)}");
                break;

            case AttachmentLoaded loaded:
                var (line, color) = FormatAttachment(loaded.Attachment, loaded.Elapsed);
                StopActivity(null, line, color);
                break;

            case ToolCallStarted started:
                _toolSummary = string.IsNullOrEmpty(started.Summary) ? string.Empty : "  " + started.Summary;
                StartActivity(started.CallId, elapsed => $"{started.ToolName}{_toolSummary}{ElapsedSuffix(elapsed)}");
                break;

            case ToolCallCompleted completed:
                OnToolCompleted(completed);
                break;

            case StreamChunk { IsReasoning: true } reasoning:
                lock (_consoleLock)
                {
                    if (_mode != Mode.Reasoning)
                    {
                        EnsureLineStart();
                        Write("  (thinking) ", ConsoleColor.DarkGray);
                        _mode = Mode.Reasoning;
                    }

                    Write(reasoning.Text, ConsoleColor.DarkGray);
                }

                break;

            case StreamChunk answer:
                lock (_consoleLock)
                {
                    if (_mode != Mode.Answer)
                    {
                        EnsureLineStart();
                        Write($"{agentName}> ", null);
                        _mode = Mode.Answer;
                    }

                    Write(answer.Text, ConsoleColor.Cyan);
                }

                break;
        }
    }

    /// <summary>Call when the turn ends (normally or not): closes a still-running activity line and the last text line.</summary>
    public void EndTurn()
    {
        if (_activity is not null)
        {
            StopActivity(_activityCallId, "  … interrupted", ConsoleColor.Yellow);
        }

        lock (_consoleLock)
        {
            Console.ResetColor();
            EnsureLineStart();
            _mode = Mode.None;
        }
    }

    private void OnToolCompleted(ToolCallCompleted completed)
    {
        var duration = ActivityIndicator.FormatDuration(completed.Duration);
        var summary = _activityCallId == completed.CallId ? _toolSummary : null;
        var line = completed.Succeeded
            ? $"  ✓ {completed.ToolName}{summary}  {duration}"
            : $"  ✗ {completed.ToolName}{summary}  {duration} - {completed.Error}";
        var color = completed.Succeeded ? ConsoleColor.DarkGray : ConsoleColor.Yellow;

        StopActivity(completed.CallId, line, color);

        if (ShowToolOutput && completed.Succeeded && !string.IsNullOrEmpty(completed.ResultPreview))
        {
            lock (_consoleLock)
            {
                WriteLine($"      {completed.ResultPreview}", ConsoleColor.DarkGray);
            }
        }
    }

    private void StartActivity(string? callId, Func<TimeSpan, string> message)
    {
        // Normally one thing runs at a time; if a second starts anyway, close the first as-is.
        if (_activity is not null)
        {
            StopActivity(_activityCallId, "  … (still running)", ConsoleColor.DarkGray);
        }

        lock (_consoleLock)
        {
            EnsureLineStart();
            _mode = Mode.None; // text after this needs its "agent>" label again
        }

        _activityCallId = callId;
        _activity = ActivityIndicator.Start(_consoleLock, message, indent: "  ");
    }

    private void StopActivity(string? callId, string finalLine, ConsoleColor color)
    {
        if (_activity is not null && _activityCallId == callId)
        {
            _activity.Stop(finalLine, color);
            _activity = null;
            _activityCallId = null;
            return;
        }

        // An end without a matching start (shouldn't happen): just print it.
        lock (_consoleLock)
        {
            EnsureLineStart();
            WriteLine(finalLine, color);
        }
    }

    private static string ElapsedSuffix(TimeSpan elapsed) =>
        elapsed.TotalSeconds >= 1 ? $"  {ActivityIndicator.FormatDuration(elapsed)}" : string.Empty;

    /// <summary>The "[attach] ..." line for a loaded attachment (also used when replaying history).</summary>
    public static (string Line, ConsoleColor Color) FormatAttachment(AttachmentInfo attachment, TimeSpan? elapsed = null)
    {
        var took = elapsed is { TotalSeconds: >= 1 } e ? $", {ActivityIndicator.FormatDuration(e)}" : string.Empty;

        if (attachment.Kind == nameof(AttachmentKind.Failed))
        {
            return ($"  [attach] {attachment.Path}: skipped - {attachment.Error}", ConsoleColor.Yellow);
        }

        var size = attachment.SizeBytes > 0 ? AttachmentLoader.FormatBytes(attachment.SizeBytes) : null;
        var detail = attachment.Kind switch
        {
            nameof(AttachmentKind.Image) => $"image, {size}",
            nameof(AttachmentKind.Text) => $"text, {attachment.TextChars:N0} chars",
            nameof(AttachmentKind.Converted) => $"{Path.GetExtension(attachment.Path).TrimStart('.').ToUpperInvariant()} → markdown, {attachment.TextChars:N0} chars",
            nameof(AttachmentKind.Directory) => "directory listing",
            _ => attachment.Kind,
        };

        return ($"  [attach] {attachment.Path} ({detail}{(attachment.Truncated ? ", truncated" : "")}{took})", ConsoleColor.DarkGray);
    }

    /// <summary>The final line for a recorded tool call (used when replaying a resumed session).</summary>
    public static (string Line, ConsoleColor Color) FormatToolCall(ToolCallRecord call)
    {
        var duration = ActivityIndicator.FormatDuration(TimeSpan.FromSeconds(call.DurationSeconds));
        var summary = string.IsNullOrEmpty(call.Summary) ? string.Empty : "  " + call.Summary;
        return call.Succeeded
            ? ($"  ✓ {call.Name}{summary}  {duration}", ConsoleColor.DarkGray)
            : ($"  ✗ {call.Name}{summary}  {duration} - {call.Error}", ConsoleColor.Yellow);
    }

    public static void WriteLine(string text, ConsoleColor? color)
    {
        if (color is { } c)
        {
            Console.ForegroundColor = c;
        }

        Console.WriteLine(text);
        Console.ResetColor();
    }

    private void EnsureLineStart()
    {
        if (!_atLineStart)
        {
            Console.ResetColor();
            Console.WriteLine();
            _atLineStart = true;
        }
    }

    private void Write(string text, ConsoleColor? color)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (color is { } c)
        {
            Console.ForegroundColor = c;
        }
        else
        {
            Console.ResetColor();
        }

        Console.Write(text);
        _atLineStart = text[^1] == '\n';
    }
}
