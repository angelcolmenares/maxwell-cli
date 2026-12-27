using System.Collections.Concurrent;
using Maxwell.Agents.Attachments;
using Maxwell.App.Rendering;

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
    // Where the last drawing ended, in cells from the origin row's first column (row * width + column):
    // what has to be blanked when the text gets shorter.
    private int _drawnEnd;

    public LineEditor(string workingRoot)
        : this((line, cursor) => AttachmentPathCompleter.Complete(line, cursor, workingRoot))
    {
    }

    public LineEditor(Func<string, int, PathCompletion?> completer)
    {
        _state = new LineEditorState(completer);
    }

    public static bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>Alt+V: reads the clipboard; what it returns is inserted at the cursor, its message shown above the prompt.</summary>
    public Func<PasteOutcome>? Paste { get; set; }

    // Text the next prompt starts with (what /paste put there).
    private string? _prefill;

    /// <summary>The next <see cref="ReadLine"/> starts with this text, cursor at its end.</summary>
    public void Prefill(string text) => _prefill = text;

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
        if (_prefill is { } prefill)
        {
            _prefill = null;
            _state.Insert(prefill);
            Draw();
        }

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

            // Alt+V pastes images and files (the terminal's own paste, Ctrl+V, only does text).
            // Not Ctrl+Alt+V: on Windows that's AltGr, which types characters on some layouts.
            if (key.Key == ConsoleKey.V && key.Modifiers.HasFlag(ConsoleModifiers.Alt) && !key.Modifiers.HasFlag(ConsoleModifiers.Control) && Paste is { } paste)
            {
                var outcome = paste();
                MoveCursorTo(_state.Text.Length);
                Console.WriteLine();
                StreamRenderer.WriteLine(outcome.Message, outcome.Color);
                if (outcome.Insert is { } inserted)
                {
                    _state.Insert(inserted);
                }

                Console.Write(prompt);
                StartAtCursor();
                Draw();
                continue;
            }

            var result = _state.Handle(key);

            switch (result.Action)
            {
                case EditAction.CancelLine:
                    MoveToDrawnEnd(); // the text is already cleared: go past what's still on screen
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
        _drawnEnd = _originLeft;
    }

    private void Draw()
    {
        var text = _state.Text;
        var width = Math.Max(1, Console.BufferWidth);

        // Clear from the prompt's start to the end of the screen, then write: nothing of a longer previous
        // text is left behind, even where the terminal draws a character wider than we count (some draw
        // an emoji with a skin tone as two emoji). Cleared before writing, so a line that ends exactly at
        // the last column isn't cut.
        Console.SetCursorPosition(_originLeft, _originTop);
        Console.Write("\u001b[J");
        Console.Write(text);

        var (endRow, endColumn) = Locate(text, text.Length, _originLeft, width);
        var end = endRow * width + endColumn;

        // Writing past the bottom of the window scrolls it: shift the origin up by as many rows.
        var reached = Math.Max(end, _drawnEnd);
        if (reached > _originLeft)
        {
            var lastRow = _originTop + (reached - 1) / width;
            var overflow = lastRow - (Console.BufferHeight - 1);
            if (overflow > 0)
            {
                _originTop -= overflow;
            }
        }

        _drawnEnd = end;
        MoveCursorTo(_state.Cursor);
    }

    /// <summary>
    /// Where the character at <paramref name="index"/> of <paramref name="text"/> lands on screen, as a row
    /// (from the origin's) and column, when the text starts at <paramref name="originLeft"/> in a
    /// <paramref name="width"/>-column terminal. Counts columns, not chars: emoji and CJK take two
    /// (and a two-column character that doesn't fit at the end of a row wraps whole, as terminals do),
    /// accents and joiners none.
    /// </summary>
    internal static (int Row, int Column) Locate(string text, int index, int originLeft, int width)
    {
        var (row, column) = (0, originLeft);
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text[..Math.Min(index, text.Length)]);
        while (elements.MoveNext())
        {
            var cells = Maxwell.App.Rendering.Markdown.TextWidth.OfElement(elements.GetTextElement());
            if (cells == 0)
            {
                continue;
            }

            if (column + cells > width)
            {
                (row, column) = (row + 1, 0);
            }

            column += cells;
            if (column >= width)
            {
                (row, column) = (row + 1, 0);
            }
        }

        return (row, column);
    }

    private void MoveToDrawnEnd()
    {
        var width = Math.Max(1, Console.BufferWidth);
        Console.SetCursorPosition(_drawnEnd % width, Math.Clamp(_originTop + _drawnEnd / width, 0, Console.BufferHeight - 1));
    }

    private void MoveCursorTo(int index)
    {
        var width = Math.Max(1, Console.BufferWidth);
        var (rowOffset, column) = Locate(_state.Text, index, _originLeft, width);
        var row = _originTop + rowOffset;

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
