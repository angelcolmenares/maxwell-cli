using System.Security.Cryptography;
using System.Text;

namespace Maxwell.Agents.Storage;

/// <summary>
/// Copies the libraries that ship inside Maxwell.Agents (embedded from the BuiltInLibraries folder,
/// e.g. <c>vision.sh</c>) into {HomeDirectory}/.maxwell/scripts/, where libraries are trusted and
/// every agent can find them - and keeps them up to date, unless you've changed them:
/// <list type="bullet">
///   <item>{HomeDirectory}/.maxwell/seeded-libraries.txt records each library handled, with the hash of
///   the version Maxwell wrote;</item>
///   <item>a newer Maxwell replaces a library that is still exactly what it wrote;</item>
///   <item>a library you edited is never overwritten, one you deleted stays deleted, and a file that was
///   already there (yours) is left alone. To go back to Maxwell's version, delete the file and its line
///   in seeded-libraries.txt.</item>
/// </list>
/// </summary>
public sealed class BuiltInLibrarySeeder(MaxwellPaths paths)
{
    private const string ResourcePrefix = "BuiltInLibraries/";

    /// <summary>
    /// The versions shipped before seeded-libraries.txt recorded hashes (lines with a name only): a file
    /// still equal to one of them is Maxwell's, not an edit. Later versions are recorded when written, so
    /// this never needs to grow.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> ShippedBeforeHashes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vision.sh"] = ["ea96926fa72179623ee9e7000a4d4ece5a7a7c65a475aa3e5e5363b08810f53c"],
        ["resize-images.sh"] = ["9b3ad027e283ca6c932ad664f21baebd4487dd48bbb240376f3996ec5ae253d8"],
        ["convert-docs.sh"] = ["189d4897a1d849900866077563a9674d0a665f1463c62f84bee23d0d36c537a6"],
    };

    private string SeededFile => Path.Combine(paths.HomeMaxwellDir, "seeded-libraries.txt");

    /// <returns>The libraries written by this call: new ones, and updates of untouched ones.</returns>
    public IReadOnlyList<string> Seed()
    {
        var assembly = typeof(BuiltInLibrarySeeder).Assembly;
        var libraries = assembly
            .GetManifestResourceNames()
            .Select(original => (Original: original, Name: original.Replace('\\', '/')))
            .Where(r => r.Name.StartsWith(ResourcePrefix, StringComparison.Ordinal) && !r.Name[ResourcePrefix.Length..].Contains('/'))
            .Select(r => (r.Original, Name: r.Name[ResourcePrefix.Length..]))
            .ToList();

        // name → the hash of what Maxwell last wrote ("" for lines from before hashes were recorded).
        var records = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(SeededFile))
        {
            foreach (var line in File.ReadAllLines(SeededFile).Where(l => l.Length > 0))
            {
                var parts = line.Split('\t', 2);
                records[parts[0]] = parts.Length > 1 ? parts[1] : string.Empty;
            }
        }

        var written = new List<string>();
        var changed = false;
        foreach (var (original, name) in libraries)
        {
            var content = Read(assembly, original, name);
            var hash = Hash(content);
            var destination = Path.Combine(paths.HomeScriptsDir, name);

            if (!records.TryGetValue(name, out var recorded))
            {
                // First time: copy it, unless a file of the same name (yours) is there.
                changed = true;
                if (File.Exists(destination))
                {
                    records[name] = Hash(Normalize(File.ReadAllText(destination), name)) == hash ? hash : string.Empty;
                    continue;
                }

                Write(destination, content);
                records[name] = hash;
                written.Add(name);
                continue;
            }

            if (!File.Exists(destination) || recorded == hash)
            {
                continue; // deleted: stays deleted; or already this version
            }

            var current = Hash(Normalize(File.ReadAllText(destination), name));
            if (current == hash)
            {
                records[name] = hash; // already this version (e.g. updated by hand)
                changed = true;
                continue;
            }

            var maxwells = recorded.Length > 0 ? current == recorded : ShippedBeforeHashes.GetValueOrDefault(name)?.Contains(current) == true;
            if (!maxwells)
            {
                continue; // edited: yours now
            }

            Write(destination, content);
            records[name] = hash;
            written.Add(name);
            changed = true;
        }

        if (changed)
        {
            Directory.CreateDirectory(paths.HomeMaxwellDir);
            File.WriteAllLines(SeededFile, records.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase).Select(r => r.Value.Length > 0 ? $"{r.Key}\t{r.Value}" : r.Key));
        }

        return written;
    }

    private static string Read(System.Reflection.Assembly assembly, string resource, string name)
    {
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Normalize(reader.ReadToEnd(), name);
    }

    // A checkout with CRLF line endings would embed them, and bash fails on the \r.
    private static string Normalize(string content, string name) =>
        name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) ? content.Replace("\r\n", "\n") : content;

    internal static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private void Write(string destination, string content)
    {
        Directory.CreateDirectory(paths.HomeScriptsDir);
        File.WriteAllText(destination, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, File.GetUnixFileMode(destination) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }
}
