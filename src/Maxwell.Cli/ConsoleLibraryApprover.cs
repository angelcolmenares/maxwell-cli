using Maxwell.Agents.Libraries;
using Maxwell.App.Rendering;

namespace Maxwell.Cli;

/// <summary>
/// Asks on the console before a project library runs for the first time (or after it changed):
///
/// <code>
///   ⚠ Run project library deploy.sh for the first time?
///     Deploys the static site to the staging bucket.
///     runs: bash /repo/.maxwell/scripts/deploy.sh --dry-run
///     [y] yes, trust this version   [n] no   [v] view the script
/// </code>
///
/// "y" trusts that exact version (path + content hash) so it isn't asked again until the file
/// changes. Without an interactive console it declines.
/// </summary>
internal sealed class ConsoleLibraryApprover(StreamRenderer renderer) : ILibraryApprover
{
    private const int MaxPreviewLines = 80;

    public Task<bool> ApproveAsync(LibraryApprovalRequest request, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return Task.FromResult(false);
        }

        // The turn's key watcher stops reading while we ask (it holds the same gate when it reads).
        return Task.FromResult(renderer.Interrupt(() =>
        {
            lock (ConsoleInput.Gate)
            {
                return Ask(request);
            }
        }));
    }

    private static bool Ask(LibraryApprovalRequest request)
    {
        var library = request.Library;
        StreamRenderer.WriteLine(
            request.Changed
                ? $"  ⚠ Project library {library.Name} changed since you approved it. Run the new version?"
                : $"  ⚠ Run project library {library.Name} for the first time?",
            ConsoleColor.Yellow);
        StreamRenderer.WriteLine($"    {library.Description.ReplaceLineEndings(" ")}", null);
        StreamRenderer.WriteLine($"    runs: {request.CommandLine}", ConsoleColor.DarkGray);

        while (true)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write("    [y] yes, trust this version   [n] no   [v] view the script  › ");
            Console.ResetColor();

            var key = Console.ReadKey(intercept: true);
            Console.WriteLine(char.IsControl(key.KeyChar) ? string.Empty : key.KeyChar.ToString());

            switch (char.ToLowerInvariant(key.KeyChar))
            {
                case 'y':
                    return true;

                case 'n':
                case '\u001b': // Esc
                    return false;

                case 'v':
                    ShowScript(library.FullPath);
                    break;
            }
        }
    }

    private static void ShowScript(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex)
        {
            StreamRenderer.WriteLine($"    (can't read it: {ex.Message})", ConsoleColor.Red);
            return;
        }

        foreach (var line in lines.Take(MaxPreviewLines))
        {
            StreamRenderer.WriteLine($"    │ {line}", ConsoleColor.DarkGray);
        }

        if (lines.Length > MaxPreviewLines)
        {
            StreamRenderer.WriteLine($"    │ ... {lines.Length - MaxPreviewLines} more lines - open {path} to see them all", ConsoleColor.DarkGray);
        }
    }
}
