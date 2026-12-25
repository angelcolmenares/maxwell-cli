using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Maxwell.Agents;

/// <summary>
/// A short "Environment" block appended to every agent's instructions: the operating system, the
/// shell behind the bash tool, the working directory and today's date. Without it a model sees a
/// bash tool, assumes Linux, and spends its first calls looking for C:\ under /mnt/c.
/// </summary>
public static class EnvironmentSection
{
    public static string Build(string workingRoot, bool includeShell, IReadOnlyList<string>? extraDirectories = null) => Build(
        OperatingSystem.IsWindows(),
        RuntimeInformation.OSDescription,
        includeShell ? Tools.ShellLocator.Bash : null,
        workingRoot,
        DateTime.Now,
        extraDirectories);

    /// <summary>The text itself, with its inputs passed in so it can be tested on any OS.</summary>
    internal static string Build(bool isWindows, string osDescription, string? bash, string workingRoot, DateTime now, IReadOnlyList<string>? extraDirectories = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## Environment");

        var os = osDescription.Trim();
        builder.AppendLine(isWindows
            ? $"- Operating system: Windows ({os})"
            : $"- Operating system: {os}");

        if (bash is not null)
        {
            if (isWindows)
            {
                builder.AppendLine($"- The bash tool runs Git Bash ({bash}), not WSL: Windows paths work as C:/dir/file " +
                                   "or /c/dir/file (there is no /mnt/c). The other file tools take C:\\dir\\file as is.");
            }
            else
            {
                builder.AppendLine($"- The bash tool runs {bash}.");
            }
        }

        builder.AppendLine($"- Working directory: {workingRoot}");
        if (extraDirectories is { Count: > 0 })
        {
            builder.AppendLine($"- Also yours to work in (the user added them): {string.Join(", ", extraDirectories)}");
        }
        // Invariant: a Spanish Windows would otherwise say "miércoles" in an English prompt.
        builder.Append(string.Create(CultureInfo.InvariantCulture, $"- Today: {now:yyyy-MM-dd} ({now:dddd})"));
        return builder.ToString();
    }
}
