namespace Maxwell.Agents.Permissions;

/// <summary>
/// Folders as the permission rules compare them: absolute, with <c>/</c> separators, no trailing
/// slash; on Windows Git Bash's <c>/c/code</c> is <c>C:/code</c>, and case doesn't matter.
/// </summary>
public static class PermissionPaths
{
    /// <summary>
    /// <paramref name="path"/> made absolute against <paramref name="baseDirectory"/> (null when it's
    /// relative and there's no base). <c>~</c> is the user's home.
    /// </summary>
    public static string? Normalize(string path, string? baseDirectory) => Normalize(path, baseDirectory, OperatingSystem.IsWindows());

    internal static string? Normalize(string path, string? baseDirectory, bool windows)
    {
        path = path.Trim();
        if (path.Length == 0)
        {
            return null;
        }

        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        }

        path = path.Replace('\\', '/');
        if (windows && path.Length >= 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && (path.Length == 2 || path[2] == '/'))
        {
            path = $"{char.ToUpperInvariant(path[1])}:{(path.Length == 2 ? "/" : path[2..])}";
        }

        var rooted = windows ? path.Length >= 2 && path[1] == ':' || path.StartsWith("//", StringComparison.Ordinal) : path.StartsWith('/');
        if (!rooted)
        {
            if (baseDirectory is null)
            {
                return null;
            }

            path = baseDirectory.TrimEnd('/') + "/" + path;
        }

        return Collapse(path);
    }

    /// <summary>Is <paramref name="directory"/> <paramref name="folder"/> or inside it (both normalized)?</summary>
    public static bool IsWithin(string directory, string folder)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(directory, folder, comparison) ||
               directory.StartsWith(folder.TrimEnd('/') + "/", comparison);
    }

    /// <summary>Resolves "." and ".." segments and drops a trailing slash (wildcards are left alone).</summary>
    private static string Collapse(string path)
    {
        var prefixLength = path.StartsWith("//", StringComparison.Ordinal) ? 2 : path.Length >= 2 && path[1] == ':' ? 3 : 1;
        var prefix = path[..Math.Min(prefixLength, path.Length)];
        if (prefix.Length == 2 && prefix[1] == ':')
        {
            prefix += "/";
        }

        var parts = new List<string>();
        foreach (var part in path[Math.Min(prefixLength, path.Length)..].Split('/'))
        {
            switch (part)
            {
                case "" or ".":
                    break;
                case "..":
                    if (parts.Count > 0)
                    {
                        parts.RemoveAt(parts.Count - 1);
                    }

                    break;
                default:
                    parts.Add(part);
                    break;
            }
        }

        return prefix + string.Join('/', parts);
    }
}
