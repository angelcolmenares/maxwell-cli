using Maxwell.Agents;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Maxwell.Tui;

/// <summary>
/// maxwell-tui's chat: the conversation above, a prompt line below, a status bar at the bottom.
///
/// Enter sends; Esc stops the agent mid-answer (as in maxwell-cli); PgUp/PgDn scroll; Ctrl+Q,
/// /exit, /quit or /q quit. Permission and library questions open as dialogs. Everything the
/// agent does comes from the same <see cref="MaxwellSessionService.StreamAsync"/> events as in
/// the console, so attachments (@file), permissions, libraries and tool display behave the same.
///
/// Set MAXWELL_TUI_INLINE=1 to try Terminal.Gui's inline mode: drawn at the bottom of the normal
/// terminal buffer instead of the full-screen alternate buffer.
/// </summary>
internal static class TuiChat
{
    public static Task RunAsync(MaxwellSessionService service, ActiveSession session, CancellationToken cancellationToken)
    {
        using IApplication app = Application.Create();
        if (Environment.GetEnvironmentVariable("MAXWELL_TUI_INLINE") == "1")
        {
            app.AppModel = AppModel.Inline;
        }

        app.Init();

        var window = new ChatWindow(app, service, session);
        if (app.AppModel == AppModel.Inline)
        {
            // Inline mode sizes the app to its content; give the conversation most of the screen.
            window.Height = Dim.Percent(70);
            window.Width = Dim.Fill();
        }

        app.Run(window);
        window.Dispose();
        return Task.CompletedTask;
    }

    private sealed class ChatWindow : Runnable
    {
        private readonly IApplication _app;
        private readonly MaxwellSessionService _service;
        private readonly ActiveSession _session;
        private readonly TranscriptView _transcript;
        private readonly TextField _input;
        private readonly Shortcut _status;
        private readonly TuiRenderer _renderer;
        private CancellationTokenSource? _turn;

        public ChatWindow(IApplication app, MaxwellSessionService service, ActiveSession session)
        {
            _app = app;
            _service = service;
            _session = session;

            _transcript = new TranscriptView(() => app.Screen.Width) { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(3) };
            var promptLabel = new Label { Text = "you>", X = 0, Y = Pos.AnchorEnd(2) };
            _input = new TextField { X = 5, Y = Pos.AnchorEnd(2), Width = Dim.Fill() };
            _status = new Shortcut { Title = string.Empty, CanFocus = false };
            var statusBar = new StatusBar(
            [
                new Shortcut(Key.Esc, "Stop", null),
                new Shortcut(Key.Q.WithCtrl, "Quit", null),
                _status,
            ]);

            Add(_transcript, promptLabel, _input, statusBar);

            _renderer = new TuiRenderer(app, _transcript, session.Record.Agent);
            var prompts = new TuiPrompts(app);
            service.PermissionPrompt = prompts;
            service.LibraryApprover = prompts;

            _input.Accepting += (_, e) =>
            {
                e.Handled = true;
                Submit(_input.Text);
            };

            app.Keyboard.KeyDown += OnKey;

            // A resumed session's history is wrapped to the window's width, which is only known once
            // the terminal has reported its size and the window has been laid out.
            app.AddTimeout(TimeSpan.FromMilliseconds(30), () =>
            {
                if (_transcript.Viewport.Width <= 0)
                {
                    return true; // not laid out yet: check again
                }

                ShowHistory();
                return false;
            });
            UpdateStatus();
            _input.SetFocus();
        }

        // Esc / Ctrl+Q / PgUp / PgDn, before the default key bindings - but only while no dialog is open,
        // so Esc still closes a dialog.
        private void OnKey(object? sender, Key key)
        {

            if (_app.TopRunnableView != this)
            {
                return;
            }

            if (key == Key.Esc)
            {
                _turn?.Cancel(); // stops the turn; never quits
                key.Handled = true;
            }
            else if (key == Key.Q.WithCtrl)
            {
                _turn?.Cancel();
                _app.RequestStop();
                key.Handled = true;
            }
            else if (key == Key.PageUp || key == Key.PageDown)
            {
                _transcript.ScrollPage(key == Key.PageUp ? -1 : 1);
                key.Handled = true;
            }
        }

        private void Submit(string? text)
        {
            var prompt = (text ?? string.Empty).Trim();
            if (prompt.Length == 0)
            {
                return;
            }

            if (prompt.ToLowerInvariant() is "/exit" or "/quit" or "/q" or "exit" or "quit")
            {
                _app.RequestStop();
                return;
            }

            if (_turn is not null)
            {
                _renderer.Note("  (still working - Esc stops it)", Accent.Warning);
                return;
            }

            _input.Text = string.Empty;
            _renderer.UserPrompt(prompt);

            var turn = new CancellationTokenSource();
            _turn = turn;
            UpdateStatus("working… (Esc stops)");

            // The agent runs off the UI thread; every event is drawn on it, in order.
            _ = Task.Run(async () =>
            {
                var interrupted = false;
                string? error = null;
                try
                {
                    await foreach (var streamEvent in _service.StreamAsync(_session, prompt, turn.Token))
                    {
                        _app.Invoke(() => _renderer.Handle(streamEvent));
                    }
                }
                catch (Exception) when (turn.IsCancellationRequested)
                {
                    interrupted = true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                _app.Invoke(() =>
                {
                    _renderer.EndTurn(interrupted);
                    if (error is not null)
                    {
                        _renderer.Note($"error> {error}", Accent.Error);
                    }

                    _turn = null;
                    turn.Dispose();
                    UpdateStatus();
                });
            });
        }

        private void ShowHistory()
        {
            foreach (var turn in _session.Record.Turns)
            {
                if (turn.Role == "user")
                {
                    _renderer.UserPrompt(turn.Content);
                }
                else
                {
                    _renderer.PastAnswer(turn.Content);
                    _renderer.EndTurn(interrupted: false);
                }
            }
        }

        private void UpdateStatus(string? activity = null)
        {
            // Short: the status bar shares one line with the shortcuts.
            var id = _session.Record.SessionId;
            var parts = new List<string> { _session.Record.Agent, id.Length > 6 ? "…" + id[^6..] : id };
            if (_session.Record.Turns.LastOrDefault(t => t.Speed is not null)?.Speed is { } speed)
            {
                parts.Add($"{speed.TokensPerSecond:0.#} tok/s");
            }

            if (_session.Permissions.AllowAll)
            {
                parts.Add("permissions off");
            }
            if (activity is not null)
            {
                parts.Add(activity);
            }

            _status.Title = string.Join(" · ", parts);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _app.Keyboard.KeyDown -= OnKey;
                _turn?.Cancel();
            }

            base.Dispose(disposing);
        }
    }
}
