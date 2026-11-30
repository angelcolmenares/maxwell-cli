using System.Collections.Concurrent;
using Maxwell.Agents.Attachments;

namespace Maxwell.Cli;

/// <summary>
/// A small replacement for <see cref="Console.ReadLine"/> with Tab completion of @file
/// references, history (Up/Down) and the usual editing keys (Left/Right, Home/End, Ctrl+A/E,
/// Ctrl+Left/Right, Ctrl+W, Ctrl+U/K, Esc to clear). Key handling lives in
/// <see cref="LineEditorState"/>; this class only draws.
///
/// When input or output is redirected (piped prompts, CI, terminals without a real console such
/// as plain mintty) it falls back to <see cref="Console.ReadLine"/>, so scripts keep working.
/// </summary>
internal sealed class LineEditor
{
    private const int MaxListedCandidates = 100;

    private readonly LineEditorState _state;

    // Keys typed while the agent was busy (collected by TurnKeyWatcher), replayed into the next prompt.
    private readonly ConcurrentQueue<ConsoleKeyInfo> _typeAhead = new();

    // Where the editable text starts on screen (right after the prompt) and how many cells the
    // last draw used, so a shorter redraw can blank the leftovers.
    private int _originLeft;
    private int _originTop;
    private int _drawnLength;

    public LineEditor(string workingRoot)
        : this((line, cursor) => AttachmentPathCompleter.Complete(line, cursor, workingRoot))
    {
    }

    public LineEditor(Func<string, int, PathCompletion?> completer)
    {
        _state = new LineEditorState(completer);
    }

    public static bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>Queues a key typed while no prompt was showing; the next <see cref="ReadLine"/> starts with it.</summary>
    public void EnqueueTypeAhead(ConsoleKeyInfo key) => _typeAhead.Enqueue(key);

    /// <summary>Shows <paramref name="prompt"/> and reads one line; null at end of input (Ctrl+D / closed stdin).</summary>
    public string? ReadLine(string prompt)
    {
        Console.Write(prompt);
        if (!IsInteractive)
        {
            return Console.ReadLine();
        }

        try
        {
            return ReadInteractive(prompt);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            // The terminal didn't let us position the cursor / read raw keys after all: degrade gracefully.
            Console.WriteLine();
            Console.Write(prompt);
            return Console.ReadLine();
        }
    }

    private string? ReadInteractive(string prompt)
    {
        _state.Reset();
        StartAtCursor();

        // While editing, Ctrl+C is a key (drop the line / exit on an empty one), not a signal that
        // kills the process. Restored before the agent runs, when Ctrl+C means "stop the turn".
        var treatControlCAsInput = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            return ReadKeys(prompt);
        }
        finally
        {
            Console.TreatControlCAsInput = treatControlCAsInput;
        }
    }

    private string? ReadKeys(string prompt)
    {
        while (true)
        {
            var key = _typeAhead.TryDequeue(out var early) ? early : Console.ReadKey(intercept: true);
            var result = _state.Handle(key);

            switch (result.Action)
            {
                case EditAction.CancelLine:
                    MoveCursorTo(_drawnLength);
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine("^C");
                    Console.ResetColor();
                    return string.Empty;

                case EditAction.Submit:
                    MoveCursorTo(_state.Text.Length);
                    Console.WriteLine();
                    return _state.Text;

                case EditAction.EndOfInput:
                    Console.WriteLine();
                    return null;

                case EditAction.ShowCandidates:
                    MoveCursorTo(_state.Text.Length);
                    Console.WriteLine();
                    PrintCandidates(result.Candidates!);
                    Console.Write(prompt);
                    StartAtCursor();
                    Draw();
                    break;

                case EditAction.Redraw:
                    Draw();
                    break;
            }
        }
    }

    private void StartAtCursor()
    {
        _originLeft = Console.CursorLeft;
        _originTop = Console.CursorTop;
        _drawnLength = 0;
    }

    private void Draw()
    {
        var text = _state.Text;
        var width = Math.Max(1, Console.BufferWidth);

        Console.SetCursorPosition(_originLeft, _originTop);
        Console.Write(text);
        var padding = Math.Max(0, _drawnLength - text.Length);
        if (padding > 0)
        {
            Console.Write(new string(' ', padding));
        }

        // Writing past the bottom of the window scrolls it: shift the origin up by as many rows.
        var written = text.Length + padding;
        if (written > 0)
        {
            var lastRow = _originTop + (_originLeft + written - 1) / width;
            var overflow = lastRow - (Console.BufferHeight - 1);
            if (overflow > 0)
            {
                _originTop -= overflow;
            }
        }

        _drawnLength = text.Length;
        MoveCursorTo(_state.Cursor);
    }

    private void MoveCursorTo(int index)
    {
        var width = Math.Max(1, Console.BufferWidth);
        var offset = _originLeft + index;
        var row = _originTop + offset / width;
        var column = offset % width;

        // The cursor sits just past a line that exactly fills the bottom row: scroll one line.
        if (row >= Console.BufferHeight)
        {
            Console.SetCursorPosition(width - 1, Console.BufferHeight - 1);
            Console.WriteLine();
            _originTop -= row - (Console.BufferHeight - 1);
            row = Console.BufferHeight - 1;
        }

        Console.SetCursorPosition(column, Math.Max(0, row));
    }

    private static void PrintCandidates(IReadOnlyList<PathCandidate> candidates)
    {
        var shown = candidates.Take(MaxListedCandidates).ToList();
        var columnWidth = shown.Max(c => c.DisplayName.Length) + 2;
        var columns = Math.Max(1, (Math.Max(1, Console.BufferWidth) - 1) / columnWidth);
        var rows = (shown.Count + columns - 1) / columns;

        // Column-major order, like ls / bash completion lists.
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var index = column * rows + row;
                if (index >= shown.Count)
                {
                    break;
                }

                var candidate = shown[index];
                Console.ForegroundColor = candidate.IsDirectory ? ConsoleColor.Blue : ConsoleColor.Gray;
                Console.Write(candidate.DisplayName.PadRight(columnWidth));
            }

            Console.ResetColor();
            Console.WriteLine();
        }

        if (candidates.Count > shown.Count)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"... and {candidates.Count - shown.Count} more (type more of the name to narrow it down)");
            Console.ResetColor();
        }
    }
}
