using System.Diagnostics;
using System.Text;

namespace Maxwell.Agents.Workflows;

/// <param name="ExitCode">Null when it never started or timed out.</param>
/// <param name="StartError">Why it couldn't start (program not found...).</param>
public sealed record ProcessOutcome(int? ExitCode, string Output, string ErrorOutput, bool TimedOut, string? StartError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs a program for a library/run step or a notification: captures output, reports lines as they come, enforces a timeout.</summary>
internal static class WorkflowProcess
{
    /// <summary>Kept per stream; a step's result is its output, and nobody wants megabytes of it in a prompt.</summary>
    private const int MaxChars = 20_000;

    public static async Task<ProcessOutcome> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        int timeoutSeconds,
        Action<string, bool>? onLine,
        CancellationToken cancellationToken)
    {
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

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => Collect(stdout, e.Data, false);
        process.ErrorDataReceived += (_, e) => Collect(stderr, e.Data, true);

        void Collect(StringBuilder target, string? line, bool isError)
        {
            if (line is null)
            {
                return;
            }

            lock (target)
            {
                if (target.Length < MaxChars)
                {
                    target.AppendLine(line);
                }
            }

            onLine?.Invoke(line, isError);
        }

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new ProcessOutcome(null, string.Empty, string.Empty, false, $"could not start '{fileName}': {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
            process.WaitForExit(); // flush the async readers
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }

            if (!timeout.IsCancellationRequested)
            {
                throw;
            }

            return new ProcessOutcome(null, Text(stdout), Text(stderr), true, null);
        }

        return new ProcessOutcome(process.ExitCode, Text(stdout), Text(stderr), false, null);
    }

    private static string Text(StringBuilder builder)
    {
        lock (builder)
        {
            return builder.ToString().TrimEnd();
        }
    }
}
