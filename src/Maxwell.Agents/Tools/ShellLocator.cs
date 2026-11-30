namespace Maxwell.Agents.Tools;

/// <summary>
/// Finds the bash used by the <c>bash</c> tool and by <c>.sh</c> libraries.
///
/// <list type="number">
///   <item><c>MAXWELL_BASH</c>, when set - the escape hatch for any setup;</item>
///   <item>Linux/macOS: <c>/bin/bash</c> if it exists, otherwise <c>bash</c> from PATH (e.g. NixOS);</item>
///   <item>Windows: Git for Windows' bash in its usual install folders (Program Files, Program Files (x86),
///   per-user <c>%LOCALAPPDATA%\Programs</c>); then next to a <c>git.exe</c> on PATH - Git's installer
///   puts <c>…\Git\cmd</c> on PATH, so this finds it wherever it was installed; then a <c>bash.exe</c>
///   on PATH, except the WSL launcher in System32 (it runs in a Linux VM that sees a different file
///   system, so Windows paths and the project folder wouldn't line up).</item>
/// </list>
///
/// The result is cached for the process. When nothing is found it returns "bash", so starting the
/// process fails with a clear error instead of something obscure.
/// </summary>
public static class ShellLocator
{
    private static readonly Lazy<string> Cached = new(() => FindBash(
        Environment.GetEnvironmentVariable("MAXWELL_BASH"),
        Environment.GetEnvironmentVariable("PATH"),
        OperatingSystem.IsWindows(),
        File.Exists,
        DefaultInstallRoots()));

    /// <summary>Where Git for Windows is normally installed: Program Files (64/32-bit) and the per-user Programs folder.</summary>
    private static IEnumerable<string?> DefaultInstallRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetEnvironmentVariable("ProgramW6432");
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return string.IsNullOrEmpty(localAppData) ? null : Join(true, localAppData, "Programs");
    }

    /// <summary>The bash to run (cached).</summary>
    public static string Bash => Cached.Value;

    /// <summary>What to tell the user when bash can't be started.</summary>
    public const string InstallHint =
        "Install Git for Windows (https://git-scm.com/download/win), or set MAXWELL_BASH to the full path of bash.exe.";

    /// <summary>The search itself, with its inputs passed in so it can be tested on any OS.</summary>
    internal static string FindBash(
        string? configured,
        string? pathVariable,
        bool isWindows,
        Func<string, bool> fileExists,
        IEnumerable<string?> installRoots)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().Trim('"');
        }

        var pathEntries = (pathVariable ?? string.Empty)
            .Split(isWindows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Trim('"'))
            .ToList();

        if (!isWindows)
        {
            return fileExists("/bin/bash") ? "/bin/bash" : "bash";
        }

        // 1. Git for Windows' standard install folders.
        foreach (var root in installRoots.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var bash = Join(true, root!, "Git", "bin", "bash.exe");
            if (fileExists(bash))
            {
                return bash;
            }
        }

        // 2. Next to git.exe on PATH: …\Git\cmd\git.exe, …\Git\bin\git.exe or …\Git\mingw64\bin\git.exe.
        foreach (var entry in pathEntries)
        {
            if (!fileExists(Join(true, entry, "git.exe")))
            {
                continue;
            }

            foreach (var candidate in GitBashCandidates(entry))
            {
                if (fileExists(candidate))
                {
                    return candidate;
                }
            }
        }

        // 3. Any other bash.exe on PATH - but not WSL's launcher.
        foreach (var entry in pathEntries.Where(entry => !IsWslLauncherFolder(entry)))
        {
            var bash = Join(true, entry, "bash.exe");
            if (fileExists(bash))
            {
                return bash;
            }
        }

        return "bash";
    }

    private static IEnumerable<string> GitBashCandidates(string gitFolder)
    {
        var (parent, name) = Split(gitFolder);

        // …\Git\cmd or …\Git\bin → …\Git\bin\bash.exe
        if (parent is not null && (name.Equals("cmd", StringComparison.OrdinalIgnoreCase) || name.Equals("bin", StringComparison.OrdinalIgnoreCase)))
        {
            // …\Git\mingw64\bin → …\Git\bin\bash.exe
            var (grandParent, parentName) = Split(parent);
            if (grandParent is not null && parentName.StartsWith("mingw", StringComparison.OrdinalIgnoreCase))
            {
                yield return Join(true, grandParent, "bin", "bash.exe");
            }

            yield return Join(true, parent, "bin", "bash.exe");
        }

        yield return Join(true, gitFolder.TrimEnd('\\', '/'), "bash.exe");
    }

    // Path helpers that treat both \ and / as separators, whatever OS this runs on (tests run on Linux).
    private static (string? Parent, string Name) Split(string folder)
    {
        var trimmed = folder.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        return cut <= 0 ? (null, trimmed) : (trimmed[..cut], trimmed[(cut + 1)..]);
    }

    private static string Join(bool windows, params string[] parts) =>
        string.Join(windows ? '\\' : '/', parts.Select((part, i) => i == 0 ? part.TrimEnd('\\', '/') : part.Trim('\\', '/')));

    // C:\Windows\System32 (and SysWOW64 / Sysnative) hold WSL's bash.exe; WindowsApps holds its store alias.
    private static bool IsWslLauncherFolder(string folder)
    {
        var (_, name) = Split(folder);
        return name.Equals("System32", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("SysWOW64", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Sysnative", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase);
    }
}
