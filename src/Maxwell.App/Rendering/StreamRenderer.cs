using Maxwell.Agents;
using Maxwell.Agents.Context;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Models;
using Maxwell.App.Rendering.Markdown;

namespace Maxwell.App.Rendering;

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
    private Func<TimeSpan, string>? _activityMessage;

    // The running tool's argument summary, kept for its final "✓ name  summary  1.2s" line.
    private string _toolSummary = string.Empty;

    /// <summary>Also print the first part of each tool's result under its line (<c>/verbose</c> in the chat).</summary>
    public bool ShowToolOutput { get; set; }

    /// <summary>
    /// Render answers as formatted Markdown (<c>/markdown</c> in the chat toggles it). Off when output
    /// is redirected: logs and pipes get the model's Markdown exactly as written.
    /// </summary>
    public bool RenderMarkdown { get; set; } = !Console.IsOutputRedirected;

    // The answer being rendered, while in answer mode with RenderMarkdown on.
    private MarkdownStreamWriter? _markdown;

    // "building table… 3 rows" while the Markdown writer holds a table back.
    private ActivityIndicator? _tableIndicator;
    private int _tableRows;

    // ContextTrimmed can come once per model call; one line per turn is enough.
    private bool _trimmedShown;

    private const string CompactionActivity = "maxwell:compaction";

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

            case PathsReferenced paths:
                lock (_consoleLock)
                {
                    EnsureLineStart();
                    foreach (var reference in paths.References)
                    {
                        WriteLine($"  [path] {FormatPathReference(reference)}", reference.Exists ? ConsoleColor.DarkGray : ConsoleColor.DarkYellow);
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

            case ToolProgress progress:
                // Printed above the running tool's spinner line, which keeps going below it.
                Interrupt(() =>
                {
                    EnsureLineStart();
                    WriteLine($"    │ {progress.Message}", progress.Kind switch
                    {
                        ToolProgressKind.Success => ConsoleColor.Green,
                        ToolProgressKind.Failure => ConsoleColor.Red,
                        _ => ConsoleColor.DarkGray,
                    });
                    return 0;
                });
                break;

            case ContextCompacting compacting:
                StartActivity(CompactionActivity, elapsed =>
                    $"{(compacting.Automatic ? "context nearly full - compacting" : "compacting context")}…{ElapsedSuffix(elapsed)}");
                break;

            case ContextCompacted compacted:
                var (compactedLine, compactedColor) = FormatCompaction(compacted.Outcome);
                StopActivity(CompactionActivity, compactedLine, compactedColor);
                break;

            case ContextTrimmed trimmed when !_trimmedShown:
                _trimmedShown = true;
                lock (_consoleLock)
                {
                    EnsureLineStart();
                    _mode = Mode.None;
                    WriteLine(
                        $"  ✂ trimmed old tool output to fit the context window (≈{ContextFormat.Tokens(trimmed.TokensBefore)} → {ContextFormat.Tokens(trimmed.TokensAfter)})",
                        ConsoleColor.DarkYellow);
                }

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
                        var label = $"{agentName}> ";
                        Write(label, RenderMarkdown ? ConsoleColor.Cyan : null);
                        Console.ResetColor();
                        _mode = Mode.Answer;
                        _markdown = RenderMarkdown ? CreateMarkdownWriter(label.Length) : null;
                        if (_markdown is not null)
                        {
                            _markdown.TablePending = OnTablePending;
                        }
                    }

                    if (_markdown is not null)
                    {
                        _markdown.Write(answer.Text);
                        _atLineStart = _markdown.AtLineStart;
                    }
                    else
                    {
                        Write(answer.Text, ConsoleColor.Cyan);
                    }
                }

                break;
        }
    }

    /// <summary>
    /// Call when the turn ends (normally or not): closes a still-running activity line and the last
    /// text line. <paramref name="interrupted"/>: the user stopped it - say so where it stopped.
    /// </summary>
    /// <summary>"/home/me/project/ (folder, not attached)" - what the agent got for an @@path.</summary>
    public static string FormatPathReference(Maxwell.Agents.Attachments.PathReference reference) =>
        $"{reference.FullPath} ({(reference.IsDirectory ? "folder" : reference.Exists ? "file" : "doesn't exist yet")} - the agent gets the path, not the contents)";

    public void EndTurn(bool interrupted = false)
    {
        if (_activity is not null)
        {
            StopActivity(_activityCallId, "  ⏹ interrupted", ConsoleColor.Yellow);
        }
        else if (interrupted)
        {
            lock (_consoleLock)
            {
                EnsureLineStart();
                WriteLine("  ⏹ interrupted", ConsoleColor.Yellow);
            }
        }

        lock (_consoleLock)
        {
            Console.ResetColor();
            EnsureLineStart();
            _mode = Mode.None;
            _trimmedShown = false;
        }
    }

    /// <summary>The line that replaces the "compacting…" spinner.</summary>
    public static (string Line, ConsoleColor Color) FormatCompaction(CompactionOutcome outcome)
    {
        if (!outcome.Changed)
        {
            if (outcome.Skipped is { } why)
            {
                return ($"  · context left as it is: {why}", ConsoleColor.DarkGray);
            }

            return outcome.Warning is { } problem
                ? ($"  ✗ couldn't compact the context: {problem}", ConsoleColor.Yellow)
                : ("  · nothing to compact yet: the context is all recent turns", ConsoleColor.DarkGray);
        }

        var line = $"  ✓ context compacted: {ContextFormat.Describe(outcome)}";
        return outcome.Warning is { } warning
            ? ($"{line} - {warning}", ConsoleColor.Yellow)
            : (line, ConsoleColor.DarkGray);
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

        // All under the console lock: a tool may ask the user a question from its own thread
        // (Interrupt) at the same moment, and it must see either no spinner yet or a complete one.
        lock (_consoleLock)
        {
            EnsureLineStart();
            _mode = Mode.None; // text after this needs its "agent>" label again

            _activityCallId = callId;
            _activityMessage = message;
            _activity = ActivityIndicator.Start(_consoleLock, message, indent: "  ");
        }
    }

    /// <summary>
    /// Runs a console interaction (a y/n question) in the middle of a turn: the running tool's
    /// spinner line is cleared first and started again afterwards, and nothing else draws meanwhile.
    /// Called from the tool's own thread while the turn waits for it.
    /// </summary>
    public T Interrupt<T>(Func<T> interaction)
    {
        lock (_consoleLock)
        {
            var running = _activity;
            running?.Clear();

            try
            {
                return interaction();
            }
            finally
            {
                if (running is not null && _activityMessage is { } message)
                {
                    _activity = ActivityIndicator.Start(_consoleLock, message, indent: "  ");
                }
            }
        }
    }

    private void StopActivity(string? callId, string finalLine, ConsoleColor color)
    {
        lock (_consoleLock)
        {
            if (_activity is not null && _activityCallId == callId)
            {
                _activity.Stop(finalLine, color);
                _activity = null;
                _activityCallId = null;
                return;
            }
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

    // Called by the Markdown writer (already under the console lock) while it holds a table back.
    private void OnTablePending(int rows)
    {
        if (rows == 0)
        {
            _tableIndicator?.Clear();
            _tableIndicator = null;
            return;
        }

        // Rows so far minus the header and |---| lines = data rows.
        _tableRows = Math.Max(0, rows - 2);
        _tableIndicator ??= ActivityIndicator.Start(
            _consoleLock,
            _ => _tableRows > 0 ? $"building table… {_tableRows} row{(_tableRows == 1 ? "" : "s")}" : "building table…",
            indent: "  ");
    }

    /// <summary>Prints a whole stored answer (resumed sessions) the same way a live one is drawn.</summary>
    public static void PrintAnswer(string agentName, string content, bool markdown)
    {
        var label = $"{agentName}> ";
        if (!markdown)
        {
            Console.WriteLine(label + content);
            return;
        }

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.Write(label);
        Console.ResetColor();
        var writer = CreateMarkdownWriter(label.Length);
        writer.Write(content);
        writer.Complete();
    }

    private static MarkdownStreamWriter CreateMarkdownWriter(int startColumn) =>
        new(Console.Out, ConsoleWidth, ConsoleAnsi.IsSupported, startColumn);

    private static int ConsoleWidth()
    {
        try
        {
            return Console.IsOutputRedirected ? 100 : Math.Max(20, Console.BufferWidth - 1);
        }
        catch (IOException)
        {
            return 100;
        }
    }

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
            nameof(AttachmentKind.Image) => $"image, {size}" + (attachment.Resized is { } r
                ? $", reduced {r.OriginalWidth}x{r.OriginalHeight} → {r.Width}x{r.Height}{(r.Tool is { } tool ? " with " + tool : string.Empty)} ({AttachmentLoader.FormatBytes(r.SentBytes)})"
                : string.Empty),
            nameof(AttachmentKind.Text) => $"text, {attachment.TextChars:N0} chars",
            nameof(AttachmentKind.Converted) => $"{Path.GetExtension(attachment.Path).TrimStart('.').ToUpperInvariant()} → markdown" +
                                                (attachment.Converter is { } via && via != LoadedAttachment.BuiltInConverter ? $" via {via}" : string.Empty) +
                                                $", {attachment.TextChars:N0} chars",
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
        if (_markdown is not null)
        {
            // Leaving the answer (tool call, reasoning, end of turn): write what it still holds back.
            _markdown.Complete();
            _markdown = null;
            _atLineStart = true;
        }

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
