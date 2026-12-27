using Maxwell.Agents.Libraries;

namespace Maxwell.App.Commands;

/// <summary>
/// When a command runs inside a library (resize-images.sh, convert-docs.sh), Maxwell shows its stderr
/// <c>::progress::</c> lines live under the agent's <c>run_library</c> - the same per-file lines the
/// command prints, as each file is done, instead of nothing until the whole batch ends.
/// </summary>
internal static class LibraryProgress
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable(LibraryRunner.ProgressVariable) == "1";

    public static void Report(string line, bool failed)
    {
        if (Enabled)
        {
            Console.Error.WriteLine((failed ? "::progress-failure:: " : "::progress:: ") + line);
        }
    }
}
