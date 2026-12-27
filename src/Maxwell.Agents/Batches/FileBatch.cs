namespace Maxwell.Agents.Batches;

/// <summary>A mistake in a batch request itself (exit code 2): no output folder, a missing source...</summary>
public sealed class FileBatchException(string message) : Exception(message);

/// <summary>
/// What batch commands over files share - <c>image resize</c> and <c>convert</c>: resolving the paths given,
/// walking folders (directly inside, or with subfolders), showing paths, and reporting results in the
/// order the files were found while they finish in parallel.
/// </summary>
public static class FileBatch
{
    public static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>A file to process: its full path, how it's shown, and its path inside the output folder.</summary>
    public sealed record Source(string FullPath, string Display, string RelativeOutput, bool FromFolder);

    /// <summary>The full paths of what was given; a missing one is a <see cref="FileBatchException"/>.</summary>
    public static List<string> Resolve(IReadOnlyList<string> given, string workingDirectory, string nothingGiven)
    {
        if (given.Count == 0)
        {
            throw new FileBatchException(nothingGiven);
        }

        var full = given.Select(s => Path.TrimEndingDirectorySeparator(Path.GetFullPath(s, workingDirectory))).ToList();
        foreach (var (path, original) in full.Zip(given))
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                throw new FileBatchException($"not found: {original}");
            }
        }

        return full;
    }

    /// <summary>
    /// The files to process, in order: each file given, and the files of each folder (sorted) that
    /// <paramref name="wanted"/> accepts - the others are counted as ignored. Nothing inside
    /// <paramref name="skipFolder"/> (the output folder, when it's inside a source).
    /// </summary>
    public static (List<Source> Sources, int Ignored) Collect(
        IEnumerable<string> paths, bool recursive, string workingDirectory, Func<string, bool> wanted, string? skipFolder)
    {
        var sources = new List<Source>();
        var seen = new HashSet<string>(PathComparer);
        var ignored = 0;
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                if (seen.Add(path))
                {
                    sources.Add(new Source(path, Display(path, workingDirectory), Path.GetFileName(path), FromFolder: false));
                }

                continue;
            }

            var files = Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = recursive,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            });
            foreach (var file in files.Order(PathComparer))
            {
                if (skipFolder is not null && IsInside(file, skipFolder))
                {
                    continue;
                }

                if (!wanted(file))
                {
                    ignored++;
                    continue;
                }

                if (seen.Add(file))
                {
                    sources.Add(new Source(file, Display(file, workingDirectory), Path.GetRelativePath(path, file), FromFolder: true));
                }
            }
        }

        return (sources, ignored);
    }

    /// <summary>
    /// The default output folder: "&lt;folder&gt;&lt;suffix&gt;" next to a single folder given; null when
    /// files were given (each one's output goes next to it) - when <paramref name="filesMayStay"/>.
    /// </summary>
    public static string? OutputFolder(string? given, IReadOnlyList<string> paths, string workingDirectory, string suffix, bool filesMayStay)
    {
        if (given is { Length: > 0 })
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(given, workingDirectory));
        }

        if (paths is [var only] && Directory.Exists(only))
        {
            if (Path.GetDirectoryName(only) is null)
            {
                throw new FileBatchException("give --out: there's no folder next to a drive's root");
            }

            return only + suffix;
        }

        if (filesMayStay && paths.All(File.Exists))
        {
            return null;
        }

        throw new FileBatchException(filesMayStay
            ? $"give --out: the default (\"<folder>{suffix}\", next to it) is for a single folder, and files alone go next to themselves"
            : $"give --out: the default (\"<folder>{suffix}\", next to it) is only for a single folder");
    }

    /// <summary>The output folder can't be one of the folders being processed.</summary>
    public static void CheckNotASource(string? output, IEnumerable<string> paths, string workingDirectory, string what)
    {
        foreach (var path in paths.Where(Directory.Exists))
        {
            if (output is not null && PathComparer.Equals(path, output))
            {
                throw new FileBatchException($"the output folder can't be the folder being {what} ({Display(output, workingDirectory)}): give another with --out");
            }
        }
    }

    public static bool IsInside(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Relative to the working directory when inside it; the full path otherwise.</summary>
    public static string Display(string path, string workingDirectory)
    {
        var relative = Path.GetRelativePath(workingDirectory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }

    /// <summary>Reports results in their original order as soon as every earlier one is in.</summary>
    public sealed class OrderedReport<T>(int count, Action<T> report) where T : class
    {
        private readonly T?[] _items = new T?[count];
        private readonly object _gate = new();
        private int _next;

        public IEnumerable<T> Items => _items.Select(i => i!);

        public void Set(int index, T item)
        {
            lock (_gate)
            {
                _items[index] = item;
            }
        }

        public void Done(int index, T item)
        {
            Set(index, item);
            Flush();
        }

        public void Flush()
        {
            lock (_gate)
            {
                while (_next < _items.Length && _items[_next] is { } ready)
                {
                    report(ready);
                    _next++;
                }
            }
        }
    }
}
