using System.Globalization;
using System.Text;
using Maxwell.Agents.Attachments;

namespace Maxwell.Cli;

internal enum EditAction
{
    /// <summary>The line changed (or the cursor moved): redraw it.</summary>
    Redraw,

    /// <summary>Enter: the line is done.</summary>
    Submit,

    /// <summary>Ctrl+D or Ctrl+C on an empty line: end of input, like Console.ReadLine returning null.</summary>
    EndOfInput,

    /// <summary>Ctrl+C with text on the line: drop it and start a fresh prompt (as shells do).</summary>
    CancelLine,

    /// <summary>Tab was ambiguous: print <see cref="EditResult.Candidates"/> under the prompt, then redraw.</summary>
    ShowCandidates,

    /// <summary>Nothing to do (e.g. Tab with no match).</summary>
    None,
}

internal readonly record struct EditResult(EditAction Action, IReadOnlyList<PathCandidate>? Candidates = null);

/// <summary>
/// The console-free half of <see cref="LineEditor"/>: a text buffer, a cursor, history and
/// @path Tab completion, driven one <see cref="ConsoleKeyInfo"/> at a time. Kept separate from
/// the drawing code so the key handling can be unit-tested.
///
/// Tab follows the bash/PowerShell mix most people expect: the first Tab completes as far as
/// it's unambiguous; if it can't extend anything it lists the candidates; pressing Tab again
/// then cycles through them (Shift+Tab goes backwards). Any other key ends the cycle.
/// </summary>
internal sealed class LineEditorState(Func<string, int, PathCompletion?> completer)
{
    private readonly StringBuilder _text = new();
    private readonly List<string> _history = [];
    private int _historyIndex;
    private string _draft = string.Empty;

    // Tab state: the completion being cycled, which candidate is shown, and where its text sits.
    private PathCompletion? _cycle;
    private int _cycleIndex;
    private int _cycleStart;
    private int _cycleLength;
    private bool _listShown;

    public string Text => _text.ToString();
    public int Cursor { get; private set; }
    public IReadOnlyList<string> History => _history;

    /// <summary>
    /// Puts <paramref name="text"/> at the cursor (a paste), with a space before it when it would touch the
    /// previous word - an @reference must start a word - and one after it.
    /// </summary>
    public void Insert(string text)
    {
        EndCompletion();
        if (Cursor > 0 && !char.IsWhiteSpace(_text[Cursor - 1]))
        {
            text = " " + text;
        }

        if (Cursor == _text.Length || !char.IsWhiteSpace(_text[Cursor]))
        {
            text += " ";
        }

        _text.Insert(Cursor, text);
        Cursor += text.Length;
    }

    /// <summary>Clears the buffer for a new prompt (history is kept).</summary>
    public void Reset()
    {
        _text.Clear();
        Cursor = 0;
        _historyIndex = _history.Count;
        _draft = string.Empty;
        EndCompletion();
    }

    public EditResult Handle(ConsoleKeyInfo key)
    {
        var isTab = key.Key == ConsoleKey.Tab;
        if (!isTab)
        {
            EndCompletion();
        }

        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                var line = Text;
                if (line.Trim().Length > 0 && (_history.Count == 0 || _history[^1] != line))
                {
                    _history.Add(line);
                }

                _historyIndex = _history.Count;
                return new EditResult(EditAction.Submit);

            case ConsoleKey.Tab:
                return Complete(backwards: key.Modifiers.HasFlag(ConsoleModifiers.Shift));

            case ConsoleKey.Backspace:
                if (ctrl)
                {
                    return DeletePreviousWord();
                }

                if (Cursor == 0)
                {
                    return new EditResult(EditAction.None);
                }

                // A whole character: an emoji is two chars (or more: 👍🏽, 🇨🇴), an accent may be a second code point.
                var previous = PreviousBoundary(Cursor);
                _text.Remove(previous, Cursor - previous);
                Cursor = previous;
                return Redraw();

            case ConsoleKey.Delete:
                if (Cursor == _text.Length)
                {
                    return new EditResult(EditAction.None);
                }

                _text.Remove(Cursor, NextBoundary(Cursor) - Cursor);
                return Redraw();

            case ConsoleKey.LeftArrow:
                Cursor = ctrl ? PreviousWordStart() : PreviousBoundary(Cursor);
                return Redraw();

            case ConsoleKey.RightArrow:
                Cursor = ctrl ? NextWordEnd() : NextBoundary(Cursor);
                return Redraw();

            case ConsoleKey.Home:
                Cursor = 0;
                return Redraw();

            case ConsoleKey.End:
                Cursor = _text.Length;
                return Redraw();

            case ConsoleKey.UpArrow:
                return MoveInHistory(-1);

            case ConsoleKey.DownArrow:
                return MoveInHistory(+1);

            case ConsoleKey.Escape:
                SetText(string.Empty);
                return Redraw();
        }

        // Ctrl+letter shortcuts arrive as control characters. AltGr (= Ctrl+Alt on Windows) also
        // sets the Control flag but produces a printable character - e.g. '@' on Spanish and
        // Latin American keyboards - so check the character, not the modifiers.
        switch (key.KeyChar)
        {
            case '\u0001': // Ctrl+A
                Cursor = 0;
                return Redraw();
            case '\u0005': // Ctrl+E
                Cursor = _text.Length;
                return Redraw();
            case '\u0015': // Ctrl+U - delete to start of line
                _text.Remove(0, Cursor);
                Cursor = 0;
                return Redraw();
            case '\u000B': // Ctrl+K - delete to end of line
                _text.Remove(Cursor, _text.Length - Cursor);
                return Redraw();
            case '\u0017': // Ctrl+W - delete previous word
                return DeletePreviousWord();
            case '\u0003': // Ctrl+C (delivered as a key while the prompt is being edited)
                if (_text.Length == 0)
                {
                    return new EditResult(EditAction.EndOfInput);
                }

                SetText(string.Empty);
                return new EditResult(EditAction.CancelLine);

            case '\u0004': // Ctrl+D - end of input on an empty line, delete forward otherwise
                if (_text.Length == 0)
                {
                    return new EditResult(EditAction.EndOfInput);
                }

                if (Cursor < _text.Length)
                {
                    _text.Remove(Cursor, NextBoundary(Cursor) - Cursor);
                }

                return Redraw();
        }

        if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar))
        {
            _text.Insert(Cursor++, key.KeyChar);

            // An emoji arrives as two keys (a surrogate pair): draw once it's whole, not half a character.
            return char.IsHighSurrogate(key.KeyChar) ? new EditResult(EditAction.None) : Redraw();
        }

        return new EditResult(EditAction.None);
    }

    private EditResult Complete(bool backwards)
    {
        // Already cycling: swap the shown candidate for the next/previous one.
        if (_cycle is { } cycle)
        {
            var count = cycle.Candidates.Count;
            _cycleIndex = ((_cycleIndex + (backwards ? -1 : 1)) % count + count) % count;
            ReplaceRange(_cycleStart, _cycleLength, cycle.Render(cycle.Candidates[_cycleIndex]));
            return Redraw();
        }

        var completion = completer(Text, Cursor);
        if (completion is null)
        {
            _listShown = false;
            return new EditResult(EditAction.None);
        }

        if (completion.CanExtend)
        {
            _listShown = false;
            ReplaceRange(completion.ReplaceStart, completion.ReplaceLength, completion.RenderCommonPrefix());
            return Redraw();
        }

        // Ambiguous and nothing more to fill in: list first, cycle on the next Tab.
        if (!_listShown)
        {
            _listShown = true;
            return new EditResult(EditAction.ShowCandidates, completion.Candidates);
        }

        _cycle = completion;
        _cycleIndex = backwards ? completion.Candidates.Count - 1 : 0;
        _cycleStart = completion.ReplaceStart;
        _cycleLength = completion.ReplaceLength;
        ReplaceRange(_cycleStart, _cycleLength, completion.Render(completion.Candidates[_cycleIndex]));
        return Redraw();
    }

    private void ReplaceRange(int start, int length, string replacement)
    {
        _text.Remove(start, length);
        _text.Insert(start, replacement);
        Cursor = start + replacement.Length;

        if (_cycle is not null)
        {
            _cycleLength = replacement.Length;
        }
    }

    private void EndCompletion()
    {
        _cycle = null;
        _listShown = false;
    }

    private EditResult MoveInHistory(int direction)
    {
        var target = _historyIndex + direction;
        if (target < 0 || target > _history.Count)
        {
            return new EditResult(EditAction.None);
        }

        if (_historyIndex == _history.Count)
        {
            _draft = Text; // remember what was being typed before browsing history
        }

        _historyIndex = target;
        SetText(target == _history.Count ? _draft : _history[target]);
        return Redraw();
    }

    /// <summary>Where the character (grapheme cluster) before <paramref name="index"/> starts.</summary>
    internal int PreviousBoundary(int index)
    {
        var text = _text.ToString();
        var start = 0;
        while (start < index)
        {
            var length = Math.Max(1, StringInfo.GetNextTextElementLength(text, start));
            if (start + length >= index)
            {
                return start;
            }

            start += length;
        }

        return 0;
    }

    /// <summary>Where the character (grapheme cluster) at <paramref name="index"/> ends.</summary>
    internal int NextBoundary(int index) =>
        index >= _text.Length ? _text.Length : Math.Min(_text.Length, index + Math.Max(1, StringInfo.GetNextTextElementLength(_text.ToString(), index)));

    private EditResult DeletePreviousWord()
    {
        var start = PreviousWordStart();
        _text.Remove(start, Cursor - start);
        Cursor = start;
        return Redraw();
    }

    private int PreviousWordStart()
    {
        var i = Cursor;
        while (i > 0 && char.IsWhiteSpace(_text[i - 1])) i--;
        while (i > 0 && !char.IsWhiteSpace(_text[i - 1])) i--;
        return i;
    }

    private int NextWordEnd()
    {
        var i = Cursor;
        while (i < _text.Length && char.IsWhiteSpace(_text[i])) i++;
        while (i < _text.Length && !char.IsWhiteSpace(_text[i])) i++;
        return i;
    }

    private void SetText(string text)
    {
        _text.Clear().Append(text);
        Cursor = text.Length;
    }

    private static EditResult Redraw() => new(EditAction.Redraw);
}
