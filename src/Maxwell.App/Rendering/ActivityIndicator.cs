using System.Diagnostics;

namespace Maxwell.App.Rendering;

/// <summary>
/// A single console line that shows something is in progress - a spinner plus a message that can
/// include the elapsed time (<c>⠹ bash  dotnet test  3s</c>) - and is then replaced in place by
/// its final line (<c>✓ bash  dotnet test  12.4s</c>).
///
/// Animation needs a real console; when output is redirected (logs, CI) nothing is drawn while
/// running and only the final line is written, so logs stay clean.
/// </summary>
internal sealed class ActivityIndicator
{
    private static readonly string[] Frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    private readonly object _consoleLock;
    private readonly Func<TimeSpan, string> _message;
    private readonly bool _animate;
    private readonly string _indent;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private Timer? _timer;
    private int _frame;
    private int _drawnLength;
    private bool _stopped;

    private ActivityIndicator(object consoleLock, Func<TimeSpan, string> message, bool animate, string indent)
    {
        _indent = indent;
        _consoleLock = consoleLock;
        _message = message;
        _animate = animate;
    }

    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <summary>
    /// Starts drawing at the beginning of the current line (callers make sure it's empty), as
    /// <c>{indent}{spinner} {message}</c> - so the spinner sits where the final line's ✓ will.
    /// </summary>
    public static ActivityIndicator Start(object consoleLock, Func<TimeSpan, string> message, string indent = "")
    {
        var indicator = new ActivityIndicator(consoleLock, message, animate: !Console.IsOutputRedirected, indent);
        if (indicator._animate)
        {
            lock (consoleLock)
            {
                indicator.Draw();
            }

            indicator._timer = new Timer(_ => indicator.Tick(), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        }

        return indicator;
    }

    /// <summary>Replaces the activity line with <paramref name="finalLine"/> and ends the line.</summary>
    public void Stop(string finalLine, ConsoleColor color)
    {
        lock (_consoleLock)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _timer?.Dispose();

            if (_animate)
            {
                Console.Write('\r');
            }

            Console.ForegroundColor = color;
            Console.Write(Fit(finalLine));
            Console.ResetColor();
            Clear(Markdown.TextWidth.Of(Fit(finalLine)));
            Console.WriteLine();
        }
    }

    /// <summary>Removes the activity line without writing anything in its place (the cursor stays on that line).</summary>
    public void Clear()
    {
        lock (_consoleLock)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _timer?.Dispose();

            if (_animate)
            {
                Console.ResetColor();
                Console.Write('\r');
                Console.Write(new string(' ', _drawnLength));
                Console.Write('\r');
            }
        }
    }

    private void Tick()
    {
        lock (_consoleLock)
        {
            if (_stopped)
            {
                return;
            }

            _frame = (_frame + 1) % Frames.Length;
            Draw();
        }
    }

    private void Draw()
    {
        try
        {
            var line = Fit($"{_indent}{Frames[_frame]} {_message(_stopwatch.Elapsed)}");
            Console.Write('\r');
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Write(line);
            Console.ResetColor();
            Clear(Markdown.TextWidth.Of(line));
        }
        catch (IOException)
        {
            // Console went away mid-draw (closed terminal) - nothing useful to do.
        }
    }

    // Blank whatever a longer previous draw left at the end of the line.
    private void Clear(int length)
    {
        if (_drawnLength > length)
        {
            Console.Write(new string(' ', _drawnLength - length));
        }

        _drawnLength = length;
    }

    /// <summary>Keeps a line within the console width: a wrapped line can't be redrawn with '\r'.</summary>
    private static string Fit(string line)
    {
        int width;
        try
        {
            width = Console.IsOutputRedirected ? int.MaxValue : Math.Max(20, Console.BufferWidth - 1);
        }
        catch (IOException)
        {
            width = 120;
        }

        return Markdown.TextWidth.Of(line) <= width ? line : Markdown.TextWidth.Split(line, width - 1).Head + "…";
    }

    public static string FormatDuration(TimeSpan elapsed) => elapsed.TotalSeconds switch
    {
        < 10 => $"{elapsed.TotalSeconds:0.0}s",
        < 60 => $"{elapsed.TotalSeconds:0}s",
        _ => $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s",
    };
}
