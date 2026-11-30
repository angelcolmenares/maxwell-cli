using Maxwell.Agents.Libraries;
using Maxwell.Agents.Permissions;
using Maxwell.Agents.Tools;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace Maxwell.Tui;

/// <summary>
/// The permission and library approval questions as dialogs. A tool asks from its own thread
/// while the turn runs; the dialog has to open on the UI thread, so the question is posted there
/// and the tool waits for the answer.
/// </summary>
internal sealed class TuiPrompts(IApplication app) : IPermissionPrompt, ILibraryApprover
{
    private const int MaxPreviewLines = 12;

    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
    {
        var isBash = request.Tool == "bash";
        string title;
        string message;
        if (isBash)
        {
            title = "Run this command?";
            message = request.Subject;
        }
        else
        {
            title = request.Tool == "edit" ? $"Change {request.Subject}?" : $"Write {request.Subject}?";
            message = Preview(request);
            if (request.OutsideProject)
            {
                message = "(outside the project folder)\n" + message;
            }
        }

        var always = isBash
            ? request.SuggestedRules.Count > 0 ? $"Always: {string.Join(", ", request.SuggestedRules)}" : null
            : request.OutsideProject ? null : "All edits this session";

        // Buttons: the last one is the default (Enter) - make that the safe "No".
        string[] buttons = always is null ? ["_Yes", "_No"] : ["_Yes", always, "_No"];

        return Ask(title, message, buttons, cancellationToken).ContinueWith(
            task => task.Result switch
            {
                0 => PermissionAnswer.Yes,
                1 when always is not null => PermissionAnswer.Always,
                _ => PermissionAnswer.No,
            },
            TaskScheduler.Default);
    }

    public Task<bool> ApproveAsync(LibraryApprovalRequest request, CancellationToken cancellationToken)
    {
        var library = request.Library;
        var title = request.Changed ? $"{library.Name} changed - run the new version?" : $"Run project library {library.Name}?";
        var message = $"{library.Description}\n\nruns: {request.CommandLine}";
        return Ask(title, message, ["_Yes, trust this version", "_No"], cancellationToken)
            .ContinueWith(task => task.Result == 0, TaskScheduler.Default);
    }

    /// <summary>Shows a message box on the UI thread; the index of the chosen button, or -1 (Esc / cancelled turn).</summary>
    private Task<int> Ask(string title, string message, string[] buttons, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => answer.TrySetResult(-1));
        app.Invoke(() =>
        {
            if (answer.Task.IsCompleted)
            {
                return;
            }

            var choice = MessageBox.Query(app, title, message, buttons);
            answer.TrySetResult(choice ?? -1);
        });

        return answer.Task;
    }

    private static string Preview(PermissionRequest request)
    {
        string Arg(string name) => request.Arguments.TryGetValue(name, out var v) ? ToolCallFormatting.ToText(v) : string.Empty;

        var lines = request.Tool == "edit"
            ? Arg("oldText").ReplaceLineEndings("\n").Split('\n').Select(l => "- " + l)
                .Concat(Arg("newText").Length == 0 ? [] : Arg("newText").ReplaceLineEndings("\n").Split('\n').Select(l => "+ " + l))
                .ToList()
            : Arg("content").ReplaceLineEndings("\n").Split('\n').ToList();

        var shown = string.Join('\n', lines.Take(MaxPreviewLines));
        return lines.Count > MaxPreviewLines ? $"{shown}\n… {lines.Count - MaxPreviewLines} more lines" : shown;
    }
}
