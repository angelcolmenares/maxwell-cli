using Maxwell.Agents.Attachments;
using Maxwell.App.Input;
using Maxwell.App.Rendering;

namespace Maxwell.Cli;

/// <summary>What Alt+V or /paste does: text to put at the cursor, and a line to show.</summary>
internal sealed record PasteOutcome(string? Insert, string Message, ConsoleColor Color);

/// <summary>
/// Alt+V (and /paste): the clipboard into the prompt as @references. An image - a screenshot - is saved
/// to {working}/.maxwell/clipboard/paste-yyyyMMdd-HHmmss.png and referenced from there; files copied in
/// a file manager are referenced where they are. The folder gets a .gitignore of "*", so pastes never
/// end up in a commit; old pastes are offered for deletion when the chat starts (<see cref="OfferCleanup"/>).
/// </summary>
internal sealed class ClipboardPaste(string workingRoot, IClipboardReader? reader = null)
{
    public static readonly TimeSpan OldAfter = TimeSpan.FromDays(7);
    private const string DeclinedMarker = ".cleanup-declined";

    private readonly IClipboardReader _reader = reader ?? new ClipboardReader();

    public string Folder => Path.Combine(workingRoot, ".maxwell", "clipboard");

    public async Task<PasteOutcome> PasteAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Folder);
        var ignore = Path.Combine(Folder, ".gitignore");
        if (!File.Exists(ignore))
        {
            File.WriteAllText(ignore, "# Images pasted into Maxwell's chat (Alt+V, /paste) - not for the repository.\n*\n");
        }

        var name = $"paste-{DateTime.Now:yyyyMMdd-HHmmss}";
        for (var n = 2; Directory.EnumerateFiles(Folder, name + ".*").Any(); n++)
        {
            name = $"paste-{DateTime.Now:yyyyMMdd-HHmmss}-{n}";
        }

        var content = await _reader.ReadAsync(Path.Combine(Folder, name), cancellationToken);
        switch (content)
        {
            case ClipboardContent.Image image:
                var info = new FileInfo(image.Path);
                var size = ImageHeader.Read(File.ReadAllBytes(image.Path)) is { } header ? $"{header.Width}x{header.Height}, " : string.Empty;
                return new PasteOutcome(Reference(image.Path), $"  [paste] image saved to {Display(image.Path)} ({size}{AttachmentLoader.FormatBytes(info.Length)})", ConsoleColor.DarkGray);

            case ClipboardContent.Files files:
                var references = string.Join(' ', files.Paths.Select(Reference));
                return new PasteOutcome(references, $"  [paste] {files.Paths.Count} file{(files.Paths.Count == 1 ? "" : "s")} from the clipboard, referenced where {(files.Paths.Count == 1 ? "it is" : "they are")}", ConsoleColor.DarkGray);

            case ClipboardContent.Text:
                return new PasteOutcome(null, "  [paste] the clipboard has text - paste it with your terminal (Ctrl+V, Ctrl+Shift+V or right-click); Alt+V is for images and files", ConsoleColor.Yellow);

            case ClipboardContent.Unavailable unavailable:
                return new PasteOutcome(null, $"  [paste] can't read the clipboard: {unavailable.Reason}", ConsoleColor.Yellow);

            default:
                return new PasteOutcome(null, "  [paste] the clipboard is empty - copy an image (a screenshot) or files first", ConsoleColor.Yellow);
        }
    }

    /// <summary>"@path", relative to the working directory when inside it; quoted when it has spaces.</summary>
    private string Reference(string path)
    {
        var shown = Display(path);
        return shown.Any(char.IsWhiteSpace) || shown.Contains('"') ? $"@\"{shown}\"" : "@" + shown;
    }

    private string Display(string path)
    {
        var relative = Path.GetRelativePath(workingRoot, path);
        var shown = relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
        return shown.Replace('\\', '/');
    }

    /// <summary>The pastes older than <see cref="OldAfter"/>, oldest first.</summary>
    public List<FileInfo> OldPastes(DateTime now) =>
        !Directory.Exists(Folder)
            ? []
            : new DirectoryInfo(Folder).EnumerateFiles("paste-*")
                .Where(f => now - f.LastWriteTime > OldAfter)
                .OrderBy(f => f.LastWriteTime)
                .ToList();

    /// <summary>Whether to ask now: there are old pastes, and the user didn't say "no" in the last 7 days.</summary>
    public bool ShouldAsk(DateTime now, out List<FileInfo> old)
    {
        old = OldPastes(now);
        var declined = Path.Combine(Folder, DeclinedMarker);
        return old.Count > 0 && !(File.Exists(declined) && now - File.GetLastWriteTime(declined) < OldAfter);
    }

    /// <summary>Records a "no": not asked again for 7 days.</summary>
    public void Decline() => File.WriteAllText(Path.Combine(Folder, DeclinedMarker), "Old pastes kept; Maxwell asks again 7 days after this file's date.\n");

    /// <returns>How many were deleted.</returns>
    public static int Delete(IEnumerable<FileInfo> files)
    {
        var deleted = 0;
        foreach (var file in files)
        {
            try
            {
                file.Delete();
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or read-only: left for next time.
            }
        }

        return deleted;
    }

    /// <summary>
    /// When the chat starts: if pastes are older than 7 days, asks before deleting them (an image sent
    /// is in its session already; the file is only needed to attach it again).
    /// </summary>
    public void OfferCleanup()
    {
        if (!LineEditor.IsInteractive || !ShouldAsk(DateTime.Now, out var old))
        {
            return;
        }

        var bytes = old.Sum(f => f.Length);
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write($"  🧹 {old.Count} pasted file{(old.Count == 1 ? " is" : "s are")} older than 7 days in {Display(Folder)} ({AttachmentLoader.FormatBytes(bytes)}). Delete {(old.Count == 1 ? "it" : "them")}? [y/N] › ");
        Console.ResetColor();
        var key = Console.ReadKey(intercept: true);
        Console.WriteLine(key.KeyChar is 'y' or 'Y' ? "y" : "n");
        if (key.KeyChar is 'y' or 'Y')
        {
            var deleted = Delete(old);
            StreamRenderer.WriteLine($"  deleted {deleted}{(deleted < old.Count ? $" ({old.Count - deleted} in use, left for next time)" : string.Empty)}", ConsoleColor.DarkGray);
        }
        else
        {
            Decline();
            StreamRenderer.WriteLine("  kept - Maxwell asks again in 7 days", ConsoleColor.DarkGray);
        }

        Console.WriteLine();
    }
}
