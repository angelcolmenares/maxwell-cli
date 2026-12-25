namespace Maxwell.Agents.Storage;

/// <summary>
/// Copies the libraries that ship inside Maxwell.Agents (embedded from the BuiltInLibraries folder,
/// e.g. <c>vision.sh</c>) into {HomeDirectory}/.maxwell/scripts/, where libraries are trusted and
/// every agent can find them.
///
/// Like <see cref="BuiltInSkillSeeder"/>, a one-time gift, not a sync: each library is recorded in
/// {HomeDirectory}/.maxwell/seeded-libraries.txt once handled, so a library you delete stays deleted
/// and one you edit is never overwritten; a file that already exists (yours) is left alone. To get a
/// fresh copy, delete the file and its line in seeded-libraries.txt.
/// </summary>
public sealed class BuiltInLibrarySeeder(MaxwellPaths paths)
{
    private const string ResourcePrefix = "BuiltInLibraries/";

    private string SeededFile => Path.Combine(paths.HomeMaxwellDir, "seeded-libraries.txt");

    /// <returns>The file names copied into the scripts folder by this call.</returns>
    public IReadOnlyList<string> Seed()
    {
        var assembly = typeof(BuiltInLibrarySeeder).Assembly;
        var libraries = assembly
            .GetManifestResourceNames()
            .Select(original => (Original: original, Name: original.Replace('\\', '/')))
            .Where(r => r.Name.StartsWith(ResourcePrefix, StringComparison.Ordinal) && !r.Name[ResourcePrefix.Length..].Contains('/'))
            .Select(r => (r.Original, Name: r.Name[ResourcePrefix.Length..]))
            .ToList();

        var handled = File.Exists(SeededFile)
            ? File.ReadAllLines(SeededFile).Where(line => line.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var copied = new List<string>();
        var changed = false;
        foreach (var (original, name) in libraries)
        {
            if (!handled.Add(name))
            {
                continue;
            }

            changed = true;
            var destination = Path.Combine(paths.HomeScriptsDir, name);
            if (File.Exists(destination))
            {
                continue;
            }

            Directory.CreateDirectory(paths.HomeScriptsDir);
            using (var source = assembly.GetManifestResourceStream(original)!)
            using (var target = File.Create(destination))
            {
                source.CopyTo(target);
            }

            // A checkout with CRLF line endings would embed them, and bash fails on the \r.
            if (name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(destination, File.ReadAllText(destination).Replace("\r\n", "\n"));
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(destination, File.GetUnixFileMode(destination) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            copied.Add(name);
        }

        if (changed)
        {
            Directory.CreateDirectory(paths.HomeMaxwellDir);
            File.WriteAllLines(SeededFile, handled.Order(StringComparer.OrdinalIgnoreCase));
        }

        return copied;
    }
}
