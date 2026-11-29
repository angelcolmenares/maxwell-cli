using System.Diagnostics;
using System.Text;

namespace Maxwell.Agents.Libraries;

/// <summary>
/// Runs a library script with the interpreter for its type, in the project's working directory:
///
/// <list type="table">
///   <item><term>.sh .bash</term><description><c>bash script args</c> (on Windows, Git for Windows' bash - see <see cref="FindBash"/>)</description></item>
///   <item><term>.py</term><description><c>python3 script args</c> (<c>python</c> on Windows)</description></item>
///   <item><term>.js .mjs .cjs</term><description><c>node script args</c></description></item>
///   <item><term>.ps1</term><description><c>pwsh -NoProfile -File script args</c></description></item>
///   <item><term>.cs</term><description><c>dotnet run script -- args</c> (.NET 10 file-based apps)</description></item>
/// </list>
///
/// The frontmatter's <c>interpreter:</c> replaces that (e.g. <c>uv run</c>, <c>bun</c>); the script path
/// and arguments are appended. The script also gets MAXWELL_WORKING_DIR, MAXWELL_LIBRARY_DIR and
/// MAXWELL_LIBRARY_NAME in its environment.
/// </summary>
public static class LibraryRunner
{
    public const int DefaultTimeoutSeconds = 120;
    public const int MaxTimeoutSeconds = 600;
    private const int MaxOutputChars = 30_000;

    /// <summary>The command line for a library - exposed for display ("it will run: ...") and tests.</summary>
    public static (string FileName, List<string> Arguments) BuildCommand(LibraryDefinition library, IReadOnlyList<string> arguments)
    {
        List<string> command;
        if (library.Interpreter is { } interpreter)
        {
            command = [.. SplitCommandLine(interpreter), library.FullPath, .. arguments];
        }
        else
        {
            command = Path.GetExtension(library.FullPath).ToLowerInvariant() switch
            {
                ".sh" or ".bash" => [FindBash(), library.FullPath, .. arguments],
                ".py" => [OperatingSystem.IsWindows() ? "python" : "python3", library.FullPath, .. arguments],
                ".js" or ".mjs" or ".cjs" => ["node", library.FullPath, .. arguments],
                ".ps1" => ["pwsh", "-NoProfile", "-File", library.FullPath, .. arguments],
                ".cs" => ["dotnet", "run", library.FullPath, "--", .. arguments],
                var other => throw new InvalidOperationException($"No interpreter for '{other}' files; set 'interpreter:' in the frontmatter."),
            };
        }

        return (command[0], command.Skip(1).ToList());
    }

    /// <summary>Runs the library and returns a report like the bash tool's: command, exit code, stdout, stderr.</summary>
    public static async Task<string> RunAsync(
        LibraryDefinition library,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string? standardInput,
        int? timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var (fileName, commandArguments) = BuildCommand(library, arguments);
        var timeout = Math.Clamp(timeoutSeconds ?? library.TimeoutSeconds ?? DefaultTimeoutSeconds, 1, MaxTimeoutSeconds);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in commandArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["MAXWELL_WORKING_DIR"] = workingDirectory;
        startInfo.Environment["MAXWELL_LIBRARY_DIR"] = Path.GetDirectoryName(library.FullPath);
        startInfo.Environment["MAXWELL_LIBRARY_NAME"] = library.Name;
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (stdout) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };

        var header = new StringBuilder();
        header.AppendLine($"$ {library.Name}{(arguments.Count > 0 ? " " + string.Join(' ', arguments.Select(Quote)) : string.Empty)}");

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return header.AppendLine($"Error: could not start '{fileName}': {ex.Message}. " +
                                     "Is it installed and on PATH? A library can name another program with 'interpreter:' in its frontmatter.")
                .ToString();
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            if (!string.IsNullOrEmpty(standardInput))
            {
                await process.StandardInput.WriteAsync(standardInput);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The script exited without reading its input - not an error in itself.
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token);
            process.WaitForExit(); // flush the async output readers
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }

            if (!timedOut)
            {
                throw;
            }
        }

        header.AppendLine(timedOut ? $"Error: timed out after {timeout}s and was killed." : $"exit code: {process.ExitCode}");
        Append(header, "stdout", stdout);
        Append(header, "stderr", stderr);

        var report = header.ToString();
        return report.Length <= MaxOutputChars
            ? report
            : string.Concat(report.AsSpan(0, MaxOutputChars), $"\n... [{report.Length - MaxOutputChars} more characters truncated] ...");
    }

    /// <summary>
    /// bash for .sh libraries. On Windows: MAXWELL_BASH if set, then Git for Windows' usual install
    /// locations, then whatever "bash" is on PATH (note: that can be WSL's bash, which sees a different
    /// file system - set MAXWELL_BASH if so).
    /// </summary>
    public static string FindBash()
    {
        if (Environment.GetEnvironmentVariable("MAXWELL_BASH") is { Length: > 0 } configured)
        {
            return configured;
        }

        if (!OperatingSystem.IsWindows())
        {
            return "bash";
        }

        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        };

        foreach (var root in candidates.Where(r => !string.IsNullOrEmpty(r)))
        {
            var bash = Path.Combine(root, "Git", "bin", "bash.exe");
            if (File.Exists(bash))
            {
                return bash;
            }
        }

        return "bash";
    }

    private static void Append(StringBuilder report, string label, StringBuilder stream)
    {
        string content;
        lock (stream)
        {
            content = stream.ToString().TrimEnd('\n', '\r');
        }

        if (content.Length > 0)
        {
            report.AppendLine($"--- {label} ---").AppendLine(content);
        }
    }

    private static string Quote(string argument) =>
        argument.Length == 0 || argument.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? $"\"{argument.Replace("\"", "\\\"")}\"" : argument;

    /// <summary>Splits "uv run --python 3.12" into words; double quotes group words with spaces.</summary>
    internal static List<string> SplitCommandLine(string commandLine)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }
}
