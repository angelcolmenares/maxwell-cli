using Maxwell.Agents.Batches;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Images;

namespace Maxwell.App.Commands;

/// <summary>
/// <c>maxwell-cli image resize</c> (and the chat's <c>/resize</c>): one line per image on stdout, then a
/// summary. Exit code 0 when no image failed, 1 when some did, 2 when the request can't run.
/// </summary>
public static class ImageConsole
{
    public static async Task<int> ResizeAsync(ImageBatchRequest request, CancellationToken cancellationToken, string indent = "")
    {
        try
        {
            var result = await ImageBatch.RunAsync(request, ImageResizer.Default, item =>
            {
                Console.ForegroundColor = item.Status switch
                {
                    ImageBatchStatus.Failed => ConsoleColor.Red,
                    ImageBatchStatus.Skipped => ConsoleColor.Yellow,
                    _ => ConsoleColor.Gray,
                };
                Console.WriteLine(indent + item);
                Console.ResetColor();
                LibraryProgress.Report(item.ToString(), item.Status == ImageBatchStatus.Failed);
            }, cancellationToken);

            Console.WriteLine(indent + result.Summary());
            return result.Failed > 0 ? 1 : 0;
        }
        catch (FileBatchException ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"{indent}image resize: {ex.Message}");
            Console.ResetColor();
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"{indent}image resize: canceled - the images already written stay");
            return 130;
        }
    }
}
