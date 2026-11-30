using System.Diagnostics;
using Maxwell.Agents;
using Maxwell.Agents.Models;
using Maxwell.App.Rendering;
using Maxwell.App.Rendering.Markdown;
using Terminal.Gui.App;
using MdStyle = Maxwell.App.Rendering.Markdown.TextStyle;

namespace Maxwell.Tui;

/// <summary>
/// Draws a turn's <see cref="StreamEvent"/>s into the transcript - the TUI counterpart of
/// maxwell-cli's StreamRenderer, sharing its Markdown renderer and its line formats:
/// answers as Markdown after "Maxwell>", reasoning dimmed, and one live line per tool call /
/// attachment / held-back table (spinner + elapsed time) that becomes its ✓/✗ line when done.
/// Every method runs on the UI thread.
/// </summary>
internal sealed class TuiRenderer(IApplication app, TranscriptView view, string agentName)
{
    private static readonly string[] Frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    private MarkdownStreamWriter? _answer;
    private MarkdownStreamWriter? _reasoning;

    // The live line (one at a time: tools run one after another).
    private int _liveLine = -1;
    private string? _liveCallId;
    private Func<TimeSpan, string>? _liveMessage;
    private readonly Stopwatch _liveTimer = new();
    private object? _tick;
    private int _frame;
    private string _toolSummary = string.Empty;

    public void Handle(StreamEvent streamEvent)
    {
        switch (streamEvent)
        {
            case AttachmentsMissing missing:
                EndText();
                foreach (var token in missing.Tokens)
                {
                    Line(new Run($"  [attach] {token}: file not found, sent as plain text", Accent: Accent.Warning));
                }

                break;

            case AttachmentLoading loading:
                StartLive(null, elapsed => $"{loading.Path}: {loading.Activity}…{Elapsed(elapsed)}");
                break;

            case AttachmentLoaded loaded:
                var (attachLine, attachColor) = StreamRenderer.FormatAttachment(loaded.Attachment, loaded.Elapsed);
                StopLive(null, new Run(attachLine, Accent: attachColor == ConsoleColor.Yellow ? Accent.Warning : Accent.Success));
                break;

            case ToolCallStarted started:
                _toolSummary = string.IsNullOrEmpty(started.Summary) ? string.Empty : "  " + started.Summary;
                StartLive(started.CallId, elapsed => $"{started.ToolName}{_toolSummary}{Elapsed(elapsed)}");
                break;

            case ToolCallCompleted completed:
                var summary = _liveCallId == completed.CallId ? _toolSummary : string.Empty;
                var duration = ActivityIndicator.FormatDuration(completed.Duration);
                StopLive(completed.CallId, completed.Succeeded
                    ? new Run($"  ✓ {completed.ToolName}{summary}  {duration}", Accent: Accent.Success)
                    : new Run($"  ✗ {completed.ToolName}{summary}  {duration} - {completed.Error}", Accent: Accent.Warning));
                break;

            case StreamChunk { IsReasoning: true } reasoning:
                if (_reasoning is null)
                {
                    EndText();
                    view.EnsureLineStart();
                    view.Append(new Run("(thinking) ", MdStyle.Muted | MdStyle.Italic));
                    _reasoning = new MarkdownStreamWriter(new TranscriptSink(view, MdStyle.Muted | MdStyle.Italic), () => view.WrapWidth, "(thinking) ".Length);
                }

                _reasoning.Write(reasoning.Text);
                break;

            case StreamChunk answer:
                if (_answer is null)
                {
                    EndText();
                    view.EnsureLineStart();
                    var label = $"{agentName}> ";
                    view.Append(new Run(label, Accent: Accent.AgentLabel));
                    _answer = new MarkdownStreamWriter(new TranscriptSink(view), () => view.WrapWidth, label.Length)
                    {
                        TablePending = OnTablePending,
                    };
                }

                _answer.Write(answer.Text);
                break;
        }
    }

    /// <summary>Writes the user's prompt as its own line.</summary>
    public void UserPrompt(string text)
    {
        view.EnsureLineStart();
        view.Append(new Run("you> ", Accent: Accent.UserLabel));
        view.Append(new Run(text.ReplaceLineEndings(" ")));
        view.NewLine();
        view.ScrollToEnd();
    }

    /// <summary>A stored answer (resumed session), drawn like a live one.</summary>
    public void PastAnswer(string content)
    {
        Handle(new StreamChunk(content, IsReasoning: false));
        EndText();
    }

    public void Note(string text, Accent accent = Accent.Success) => Line(new Run(text, Accent: accent));

    /// <summary>The turn ended: finish open text, close a live line (interrupted if it was still running).</summary>
    public void EndTurn(bool interrupted)
    {
        EndText();
        if (_liveLine >= 0)
        {
            StopLive(_liveCallId, new Run("  ⏹ interrupted", Accent: Accent.Warning));
        }
        else if (interrupted)
        {
            Line(new Run("  ⏹ interrupted", Accent: Accent.Warning));
        }

        view.EnsureLineStart();
        view.NewLine(); // a blank line between turns
    }

    private void EndText()
    {
        _answer?.Complete();
        _answer = null;
        _reasoning?.Complete();
        _reasoning = null;
    }

    private void Line(Run run)
    {
        EndText();
        view.EnsureLineStart();
        view.Append(run);
        view.NewLine();
    }

    // ---- Live lines ------------------------------------------------------------------------------

    private void StartLive(string? callId, Func<TimeSpan, string> message)
    {
        if (_liveLine >= 0)
        {
            StopLive(_liveCallId, new Run("  … (still running)", Accent: Accent.Success));
        }

        EndText();
        view.EnsureLineStart();
        _liveLine = view.CurrentLine;
        _liveCallId = callId;
        _liveMessage = message;
        _liveTimer.Restart();
        DrawLive();
        view.NewLine();

        _tick ??= app.AddTimeout(TimeSpan.FromMilliseconds(100), () =>
        {
            if (_liveLine < 0)
            {
                _tick = null;
                return false; // stop the timer
            }

            _frame = (_frame + 1) % Frames.Length;
            DrawLive();
            return true;
        });
    }

    private void DrawLive()
    {
        if (_liveLine >= 0 && _liveMessage is not null)
        {
            view.SetLine(_liveLine, [new Run($"  {Frames[_frame]} {_liveMessage(_liveTimer.Elapsed)}", MdStyle.Muted)]);
        }
    }

    private void StopLive(string? callId, Run finalLine)
    {
        if (_liveLine >= 0 && _liveCallId == callId)
        {
            view.SetLine(_liveLine, [finalLine]);
            _liveLine = -1;
            _liveCallId = null;
            _liveMessage = null;
            return;
        }

        Line(finalLine); // an end without a matching start
    }

    // "building table… 3 rows" on the line where the table will be drawn (see MarkdownStreamWriter.TablePending).
    private void OnTablePending(int rows)
    {
        var line = view.CurrentLine;
        if (rows == 0)
        {
            view.SetLine(line, []);
            return;
        }

        var dataRows = Math.Max(0, rows - 2);
        view.SetLine(line, [new Run(dataRows > 0 ? $"  building table… {dataRows} row{(dataRows == 1 ? "" : "s")}" : "  building table…", MdStyle.Muted)]);
    }

    private static string Elapsed(TimeSpan elapsed) =>
        elapsed.TotalSeconds >= 1 ? $"  {ActivityIndicator.FormatDuration(elapsed)}" : string.Empty;
}
