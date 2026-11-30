namespace Maxwell.Cli;

/// <summary>
/// Watches the keyboard while an agent turn runs (no prompt is showing then):
/// <list type="bullet">
///   <item>Esc stops the turn - the same as Ctrl+C, which arrives as a signal instead (see <see cref="ChatConsole"/>);</item>
///   <item>any other key is kept and replayed into the next prompt, so typing ahead isn't lost.</item>
/// </list>
/// Keys are read with echo off, so typing while the answer streams doesn't scramble it.
///
/// Something else may need the keyboard mid-turn (the library approval question): it takes
/// <see cref="ConsoleInput.Gate"/>, which this watcher also holds whenever it reads, so they never
/// race for the same key.
/// </summary>
internal sealed class TurnKeyWatcher : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private TurnKeyWatcher(LineEditor editor, Action onEscape)
    {
        _loop = Task.Run(() => WatchAsync(editor, onEscape, _stop.Token));
    }

    /// <summary>Starts watching; null when the console isn't interactive (piped input/output).</summary>
    public static TurnKeyWatcher? Start(LineEditor editor, Action onEscape) =>
        LineEditor.IsInteractive ? new TurnKeyWatcher(editor, onEscape) : null;

    private static async Task WatchAsync(LineEditor editor, Action onEscape, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                lock (ConsoleInput.Gate)
                {
                    while (!stop.IsCancellationRequested && Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(intercept: true);
                        if (key.Key == ConsoleKey.Escape)
                        {
                            onEscape();
                        }
                        else
                        {
                            editor.EnqueueTypeAhead(key);
                        }
                    }
                }

                await Task.Delay(40, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return; // no usable keyboard after all
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }
}

/// <summary>Coordinates who reads the keyboard while a turn runs.</summary>
internal static class ConsoleInput
{
    /// <summary>Held while reading keys outside the prompt (the turn's key watcher, the library approval question).</summary>
    public static readonly object Gate = new();
}
