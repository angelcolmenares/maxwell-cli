using System.Security.Cryptography;
using System.Text.Json;

namespace Maxwell.Agents.Libraries;

/// <summary>
/// Remembers which project libraries the user has allowed to run, in
/// <c>{HomeDirectory}/.maxwell/trusted-libraries.json</c> - kept in the home folder, not the project,
/// so a repository can't ship its own "already trusted" list.
///
/// Trust is for one exact version of a script (path + SHA-256 of its content): if the file changes
/// after it was trusted, the next run asks again.
/// </summary>
public sealed class LibraryTrustStore(string filePath)
{
    private readonly object _gate = new();

    public sealed class Entry
    {
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public DateTimeOffset TrustedAt { get; set; }
    }

    public enum Status
    {
        /// <summary>This exact content was trusted.</summary>
        Trusted,

        /// <summary>Never trusted.</summary>
        Unknown,

        /// <summary>A different version of the file was trusted; it changed since.</summary>
        Changed,
    }

    public Status GetStatus(string fullPath, string sha256)
    {
        var entry = Load().FirstOrDefault(e => SamePath(e.Path, fullPath));
        return entry is null ? Status.Unknown
            : entry.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase) ? Status.Trusted
            : Status.Changed;
    }

    public void Trust(string fullPath, string sha256)
    {
        lock (_gate)
        {
            var entries = Load().Where(e => !SamePath(e.Path, fullPath)).ToList();
            entries.Add(new Entry { Path = fullPath, Sha256 = sha256, TrustedAt = DateTimeOffset.UtcNow });

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(filePath)!);
            var temp = filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, filePath, overwrite: true);
        }
    }

    public static string HashFile(string fullPath)
    {
        using var stream = File.OpenRead(fullPath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private List<Entry> Load()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(filePath)
                    ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(filePath)) ?? []
                    : [];
            }
            catch (Exception)
            {
                return []; // a corrupt file means "nothing trusted": the user is simply asked again
            }
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(
            System.IO.Path.GetFullPath(a),
            System.IO.Path.GetFullPath(b),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
