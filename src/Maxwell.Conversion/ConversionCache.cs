using System.Security.Cryptography;
using System.Text;

namespace Maxwell.Conversion;

/// <summary>
/// Converted documents on disk, so a document isn't converted again - attaching it a second time, or
/// <c>read</c> paging through it (each page request converts the whole file). Keyed by the file's
/// content (SHA-256) and by what converted it, so an edited file or a newer Maxwell converts afresh.
/// Only successful conversions are kept. The oldest entries go when the cache passes its size limit.
/// </summary>
public sealed class ConversionCache
{
    /// <summary>The built-in converters' identity: changes with every build of Maxwell.Conversion, so a fixed converter never serves stale output.</summary>
    internal static readonly string BuiltInVersion = typeof(ConversionCache).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];

    private readonly object _pruneLock = new();

    /// <param name="directory">Where entries are kept (created on first write).</param>
    /// <param name="maxBytes">Past this total size the least recently used entries are removed.</param>
    public ConversionCache(string directory, long maxBytes = 256L * 1024 * 1024)
    {
        Directory = directory;
        MaxBytes = maxBytes;
    }

    public string Directory { get; }

    public long MaxBytes { get; }

    /// <summary>
    /// The cached Markdown for <paramref name="path"/> converted by <paramref name="converter"/> (e.g.
    /// "maxwell:complete", "markitdown"), or the result of <paramref name="convert"/>, which is then kept.
    /// Exceptions from <paramref name="convert"/> pass through and nothing is stored.
    /// </summary>
    public async Task<string> GetOrAddAsync(string path, string converter, Func<Task<string>> convert, CancellationToken cancellationToken = default)
    {
        var entry = await TryEntryPathAsync(path, converter, cancellationToken);
        if (entry is not null && TryRead(entry) is { } cached)
        {
            return cached;
        }

        var markdown = await convert();
        if (entry is not null)
        {
            Write(entry, markdown);
        }

        return markdown;
    }

    /// <summary>The cached conversion of <paramref name="path"/> by <paramref name="converter"/>, or null.</summary>
    public async Task<string?> TryGetAsync(string path, string converter, CancellationToken cancellationToken = default) =>
        await TryEntryPathAsync(path, converter, cancellationToken) is { } entry ? TryRead(entry) : null;

    /// <summary>Keeps <paramref name="markdown"/> as the conversion of <paramref name="path"/> by <paramref name="converter"/>.</summary>
    public async Task SetAsync(string path, string converter, string markdown, CancellationToken cancellationToken = default)
    {
        if (await TryEntryPathAsync(path, converter, cancellationToken) is { } entry)
        {
            Write(entry, markdown);
        }
    }

    private async Task<string?> TryEntryPathAsync(string path, string converter, CancellationToken cancellationToken)
    {
        try
        {
            return await EntryPathAsync(path, converter, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // can't hash the file (locked?): no cache for it this time
        }
    }

    private async Task<string> EntryPathAsync(string path, string converter, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        var content = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        var variant = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(converter)))[..12];
        return Path.Combine(Directory, content[..2], $"{content}-{variant}.md");
    }

    private static string? TryRead(string entry)
    {
        try
        {
            if (!File.Exists(entry))
            {
                return null;
            }

            var text = File.ReadAllText(entry);
            File.SetLastWriteTimeUtc(entry, DateTime.UtcNow); // recently used: keep it when pruning
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(string entry, string markdown)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(entry)!);

            // Write then rename, so a reader never sees half an entry (two Maxwells may share the cache).
            var temporary = $"{entry}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, markdown);
            File.Move(temporary, entry, overwrite: true);
            Prune();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cache that can't be written is just a slower Maxwell.
        }
    }

    /// <summary>Removes the least recently used entries until the cache is at 80% of its limit.</summary>
    internal void Prune()
    {
        lock (_pruneLock)
        {
            var files = new DirectoryInfo(Directory).EnumerateFiles("*.md", SearchOption.AllDirectories).ToList();
            var total = files.Sum(f => f.Length);
            if (total <= MaxBytes)
            {
                return;
            }

            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= MaxBytes * 0.8)
                {
                    break;
                }

                try
                {
                    total -= file.Length;
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
