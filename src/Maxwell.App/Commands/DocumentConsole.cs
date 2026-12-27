using Maxwell.Agents;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Batches;
using Maxwell.Agents.Documents;
using Maxwell.Conversion;

namespace Maxwell.App.Commands;

/// <summary>
/// <c>maxwell-cli convert</c> (and the chat's <c>/convert</c>): one line per document on stdout, then a
/// summary. Exit code 0 when none failed, 1 when some did, 2 when the request can't run.
/// </summary>
public static class DocumentConsole
{
    /// <param name="passwordPrompt">The chat's, so a protected PDF asks; null elsewhere (MAXWELL_PDF_PASSWORD).</param>
    public static async Task<int> ConvertAsync(DocumentBatchRequest request, MaxwellPaths paths, IPasswordPrompt? passwordPrompt, CancellationToken cancellationToken, string indent = "")
    {
        try
        {
            var converters = DocumentConverters.Default.WithCache(new ConversionCache(paths.ConversionCacheDir));
            var result = await DocumentBatch.RunAsync(request, converters, passwordPrompt, item =>
            {
                Console.ForegroundColor = item.Status switch
                {
                    DocumentBatchStatus.Failed => ConsoleColor.Red,
                    DocumentBatchStatus.Skipped => ConsoleColor.Yellow,
                    DocumentBatchStatus.UpToDate => ConsoleColor.DarkGray,
                    _ => item.Decrypted ? ConsoleColor.Yellow : ConsoleColor.Gray,
                };
                Console.WriteLine(indent + item);
                Console.ResetColor();
                LibraryProgress.Report(item.ToString(), item.Status == DocumentBatchStatus.Failed);
            }, cancellationToken);

            Console.WriteLine(indent + result.Summary());
            return result.Failed > 0 ? 1 : 0;
        }
        catch (FileBatchException ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"{indent}convert: {ex.Message}");
            Console.ResetColor();
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"{indent}convert: canceled - the files already written stay");
            return 130;
        }
    }
}
