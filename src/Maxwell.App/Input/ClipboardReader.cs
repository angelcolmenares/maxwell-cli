using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Maxwell.App.Input;

/// <summary>What the system clipboard holds, as far as pasting into the chat goes.</summary>
public abstract record ClipboardContent
{
    /// <summary>An image, saved to <see cref="Path"/>.</summary>
    public sealed record Image(string Path) : ClipboardContent;

    /// <summary>Files copied in a file manager (Explorer, Finder, Nautilus...): their paths.</summary>
    public sealed record Files(IReadOnlyList<string> Paths) : ClipboardContent;

    /// <summary>Text - which the terminal pastes itself.</summary>
    public sealed record Text : ClipboardContent;

    public sealed record Empty : ClipboardContent;

    /// <summary>No clipboard to read here, or no tool to read it with; <see cref="Reason"/> says which and what to do.</summary>
    public sealed record Unavailable(string Reason) : ClipboardContent;
}

/// <summary>Reads what the clipboard holds (an image is saved next to <c>imagePathWithoutExtension</c>).</summary>
public interface IClipboardReader
{
    Task<ClipboardContent> ReadAsync(string imagePathWithoutExtension, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads the system clipboard for Alt+V / <c>/paste</c>. A terminal pastes only text: an image (a
/// screenshot) never reaches the program, so Maxwell reads the clipboard itself, with what each
/// system has:
/// <list type="bullet">
///   <item>Windows: Windows PowerShell and .NET's clipboard API (always installed);</item>
///   <item>macOS: <c>osascript</c> (and <c>pbpaste</c> to tell text);</item>
///   <item>Linux: <c>wl-paste</c> (Wayland, package wl-clipboard) or <c>xclip</c> (X11).</item>
/// </list>
/// The clipboard is the one of the machine Maxwell runs on - over SSH, not the one you type on.
/// </summary>
public sealed class ClipboardReader : IClipboardReader
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
        ["image/bmp"] = ".bmp",
    };

    private readonly Func<string, string?> _environment;
    private readonly Func<string, string> _program;

    /// <param name="environment">Reads DISPLAY / WAYLAND_DISPLAY (tests pass their own).</param>
    /// <param name="program">Where a program is (tests point xclip at a stand-in); by default, found on the PATH.</param>
    public ClipboardReader(Func<string, string?>? environment = null, Func<string, string>? program = null)
    {
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _program = program ?? (name => name);
    }

    /// <summary>
    /// Reads the clipboard. An image is written to <paramref name="imagePathWithoutExtension"/> plus the
    /// extension of its format (.png, usually).
    /// </summary>
    public Task<ClipboardContent> ReadAsync(string imagePathWithoutExtension, CancellationToken cancellationToken = default) =>
        OperatingSystem.IsWindows() ? ReadWindowsAsync(imagePathWithoutExtension, cancellationToken)
        : OperatingSystem.IsMacOS() ? ReadMacAsync(imagePathWithoutExtension, cancellationToken)
        : ReadLinuxAsync(imagePathWithoutExtension, cancellationToken);

    // ---- Windows -------------------------------------------------------------------------------

    private const string WindowsScript = """
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $c = [Windows.Forms.Clipboard]
        if ($c::ContainsFileDropList()) { foreach ($f in $c::GetFileDropList()) { "file`t$f" }; exit 0 }
        if ($c::ContainsImage()) { $c::GetImage().Save($env:MAXWELL_PASTE_TARGET, [Drawing.Imaging.ImageFormat]::Png); "image"; exit 0 }
        if ($c::ContainsText()) { "text"; exit 0 }
        "empty"
        """;

    private static async Task<ClipboardContent> ReadWindowsAsync(string target, CancellationToken cancellationToken)
    {
        var png = target + ".png";
        var result = await RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-STA", "-Command", WindowsScript],
            new Dictionary<string, string> { ["MAXWELL_PASTE_TARGET"] = png },
            cancellationToken);
        if (result is not { ExitCode: 0 } run)
        {
            return new ClipboardContent.Unavailable("Windows PowerShell couldn't read the clipboard" + Detail(result));
        }

        var lines = Lines(run.Stdout);
        var files = lines.Where(l => l.StartsWith("file\t", StringComparison.Ordinal)).Select(l => l[5..]).ToList();
        return files.Count > 0 ? new ClipboardContent.Files(files)
            : lines.Contains("image") && File.Exists(png) ? new ClipboardContent.Image(png)
            : lines.Contains("text") ? new ClipboardContent.Text()
            : new ClipboardContent.Empty();
    }

    // ---- macOS ---------------------------------------------------------------------------------

    private static async Task<ClipboardContent> ReadMacAsync(string target, CancellationToken cancellationToken)
    {
        // A file copied in Finder.
        var file = await RunAsync("osascript", ["-e", "POSIX path of (the clipboard as «class furl»)"], null, cancellationToken);
        if (file is { ExitCode: 0 } copied && Lines(copied.Stdout).FirstOrDefault() is { Length: > 0 } path && (File.Exists(path) || Directory.Exists(path)))
        {
            return new ClipboardContent.Files([path]);
        }

        var png = target + ".png";
        var image = await RunAsync(
            "osascript",
            [
                "-e", "on run argv",
                "-e", "set png to (the clipboard as «class PNGf»)",
                "-e", "set f to open for access (POSIX file (item 1 of argv)) with write permission",
                "-e", "set eof f to 0",
                "-e", "write png to f",
                "-e", "close access f",
                "-e", "end run",
                png,
            ],
            null,
            cancellationToken);
        if (image is { ExitCode: 0 } && new FileInfo(png) is { Exists: true, Length: > 0 })
        {
            return new ClipboardContent.Image(png);
        }

        File.Delete(png);
        var text = await RunAsync("pbpaste", [], null, cancellationToken);
        return text is { ExitCode: 0, Stdout.Length: > 0 } ? new ClipboardContent.Text() : new ClipboardContent.Empty();
    }

    // ---- Linux ---------------------------------------------------------------------------------

    private async Task<ClipboardContent> ReadLinuxAsync(string target, CancellationToken cancellationToken)
    {
        var wayland = !string.IsNullOrEmpty(_environment("WAYLAND_DISPLAY"));
        var x11 = !string.IsNullOrEmpty(_environment("DISPLAY"));
        if (!wayland && !x11)
        {
            return new ClipboardContent.Unavailable(
                "there's no graphical session here, so no clipboard (over SSH, Maxwell would read the remote machine's anyway)");
        }

        // wl-paste for Wayland; xclip for X11 - and for Wayland too, through XWayland, when wl-paste isn't installed.
        (string Program, Func<string?, string[]> Arguments)[] readers =
        [
            .. wayland ? [("wl-paste", type => type is null ? ["--list-types"] : ["--no-newline", "--type", type])] : Array.Empty<(string, Func<string?, string[]>)>(),
            .. x11 ? [("xclip", type => ["-selection", "clipboard", "-o", "-t", type ?? "TARGETS"])] : Array.Empty<(string, Func<string?, string[]>)>(),
        ];

        foreach (var (name, arguments) in readers)
        {
            var program = _program(name);
            var types = await RunAsync(program, arguments(null), null, cancellationToken);
            if (types is null)
            {
                continue; // not installed
            }

            if (types.Value.ExitCode != 0)
            {
                return new ClipboardContent.Empty(); // both say "nothing to paste" this way
            }

            var offered = Lines(types.Value.Stdout);
            if (offered.Contains("text/uri-list"))
            {
                var uris = await RunAsync(program, arguments("text/uri-list"), null, cancellationToken);
                var files = Lines(uris?.Stdout ?? [])
                    .Where(l => l.StartsWith("file://", StringComparison.Ordinal))
                    .Select(l => new Uri(l).LocalPath)
                    .ToList();
                if (files.Count > 0)
                {
                    return new ClipboardContent.Files(files);
                }
            }

            if (offered.FirstOrDefault(ImageTypes.ContainsKey) is { } type)
            {
                var image = await RunAsync(program, arguments(type), null, cancellationToken);
                if (image is { ExitCode: 0, Stdout.Length: > 0 } bytes)
                {
                    var path = target + ImageTypes[type];
                    await File.WriteAllBytesAsync(path, bytes.Stdout, cancellationToken);
                    return new ClipboardContent.Image(path);
                }
            }

            return offered.Any(t => t.StartsWith("text/", StringComparison.Ordinal) || t is "UTF8_STRING" or "STRING" or "TEXT")
                ? new ClipboardContent.Text()
                : new ClipboardContent.Empty();
        }

        return new ClipboardContent.Unavailable(wayland
            ? "install wl-clipboard (wl-paste) to paste images - or xclip"
            : "install xclip to paste images");
    }

    // ---- Running ---------------------------------------------------------------------------------

    private static List<string> Lines(byte[] output) =>
        Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Detail((int ExitCode, byte[] Stdout, string Stderr)? result) =>
        result is { } run && run.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } lines ? ": " + lines[^1].Trim() : string.Empty;

    /// <summary>Null when the program isn't installed (or hung).</summary>
    private static async Task<(int ExitCode, byte[] Stdout, string Stderr)?> RunAsync(
        string program, string[] arguments, Dictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? [])
        {
            start.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Win32Exception)
        {
            return null;
        }

        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(Timeout);
            process.StandardInput.Close();
            try
            {
                var stdout = new MemoryStream();
                var reading = process.StandardOutput.BaseStream.CopyToAsync(stdout, timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await Task.WhenAll(reading, errors);
                await process.WaitForExitAsync(timeout.Token);
                return (process.ExitCode, stdout.ToArray(), await errors);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return null;
            }
        }
    }
}
