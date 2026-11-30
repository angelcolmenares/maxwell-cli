using System.Runtime.InteropServices;

namespace Maxwell.App.Rendering.Markdown;

/// <summary>Whether the console understands ANSI escape sequences (colours, bold, italic, underline).</summary>
internal static class ConsoleAnsi
{
    private static readonly Lazy<bool> Supported = new(Detect);

    /// <summary>
    /// True when styles can be written: not disabled with NO_COLOR (https://no-color.org) or
    /// TERM=dumb, and - on Windows - virtual terminal processing could be switched on for the
    /// console. Windows Terminal and VS Code's terminal already have it; the classic console host
    /// (conhost) needs the flag set, which is what this does once, on first use.
    /// </summary>
    public static bool IsSupported => Supported.Value;

    private static bool Detect()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")) ||
            string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !OperatingSystem.IsWindows() || TryEnableWindowsVirtualTerminal();
    }

    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    private static bool TryEnableWindowsVirtualTerminal()
    {
        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1) || !GetConsoleMode(handle, out var mode))
            {
                return false;
            }

            return (mode & EnableVirtualTerminalProcessing) != 0 ||
                   SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
}
