using Maxwell.Agents.Permissions;
using Maxwell.Agents.Tools;
using Maxwell.App.Rendering;

namespace Maxwell.Cli;

/// <summary>
/// Asks on the console about a bash/write/edit call the permission rules don't settle:
///
/// <code>
///   ⚠ bash wants to run:
///       dotnet publish -c Release
///     [y] yes  [a] always: bash(dotnet publish*)  [n] no  ›
///
///   ⚠ edit wants to change src/Program.cs (−1 +3 lines)
///     [y] yes  [a] all edits this session  [n] no  [d] diff  ›
///
///   ⚠ run_workflow wants to run the workflow sales-report
///       file = data/q3.csv
///     [y] yes  [a] always: workflow(sales-report)  [n] no  ›
/// </code>
///
/// Without an interactive console it answers no (the call is refused and the model told why).
/// </summary>
internal sealed class ConsolePermissionPrompt(StreamRenderer renderer) : IPermissionPrompt
{
    private const int MaxPreviewLines = 60;

    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return Task.FromResult(PermissionAnswer.No);
        }

        // Pause the tool's spinner, and keep the turn's key watcher off the keyboard while we ask.
        return Task.FromResult(renderer.Interrupt(() =>
        {
            lock (ConsoleInput.Gate)
            {
                return Ask(request);
            }
        }));
    }

    private static PermissionAnswer Ask(PermissionRequest request)
    {
        var isBash = request.Tool == "bash";
        string? always;
        string? preview = null;

        if (PermissionPolicy.IsWorkflowTool(request.Tool))
        {
            DescribeWorkflow(request);
            always = request.SuggestedRules.Count > 0 && request.OfferAlways ? $"always: {string.Join(", ", request.SuggestedRules)}" : null;
        }
        else if (isBash)
        {
            StreamRenderer.WriteLine(
                request.Directory is { } directory ? $"  ⚠ bash wants to run, in {directory} (outside the project):" : "  ⚠ bash wants to run:",
                ConsoleColor.Yellow);
            foreach (var line in request.Subject.ReplaceLineEndings("\n").Split('\n'))
            {
                StreamRenderer.WriteLine($"      {line}", null);
            }

            always = request.SuggestedRules.Count > 0 && request.OfferAlways ? $"always: {string.Join(", ", request.SuggestedRules)}" : null;
        }
        else
        {
            var (summary, detail) = Describe(request);
            StreamRenderer.WriteLine($"  ⚠ {request.Tool} wants to {summary}", ConsoleColor.Yellow);
            always = request.OutsideProject || !request.OfferAlways ? null : "all edits this session";
            preview = detail;
            if (request.OutsideProject)
            {
                StreamRenderer.WriteLine("    (outside the project folder)", ConsoleColor.Yellow);
            }
        }

        var options = "[y] yes" + (always is null ? "" : $"  [a] {always}") + "  [n] no" +
                      (preview is null ? "" : request.Tool == "edit" ? "  [d] diff" : "  [d] content");

        while (true)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write($"    {options}  › ");
            Console.ResetColor();

            var key = Console.ReadKey(intercept: true);
            Console.WriteLine(char.IsControl(key.KeyChar) ? string.Empty : key.KeyChar.ToString());

            switch (char.ToLowerInvariant(key.KeyChar))
            {
                case 'y':
                    return PermissionAnswer.Yes;
                case 'a' when always is not null:
                    return PermissionAnswer.Always;
                case 'n':
                case '\u001b': // Esc
                    return PermissionAnswer.No;
                case 'd' when preview is not null:
                    ShowPreview(request.Tool, preview);
                    break;
            }
        }
    }

    /// <summary>What the workflow call would start: which workflow, the inputs, and for a resume the run and step.</summary>
    private static void DescribeWorkflow(PermissionRequest request)
    {
        string Arg(string name) => request.Arguments.TryGetValue(name, out var v) ? ToolCallFormatting.ToText(v) : string.Empty;

        if (request.Tool == "resume_workflow")
        {
            var from = Arg("fromStep");
            StreamRenderer.WriteLine(
                $"  ⚠ resume_workflow wants to resume {Arg("runId")} of the workflow {request.Subject}" +
                (from.Length > 0 ? $", from step {from}" : string.Empty),
                ConsoleColor.Yellow);
        }
        else
        {
            StreamRenderer.WriteLine($"  ⚠ run_workflow wants to run the workflow {request.Subject}", ConsoleColor.Yellow);
        }

        // inputs arrive as a JSON object (JsonElement) from the model.
        if (request.Arguments.TryGetValue("inputs", out var inputs) && inputs is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } json)
        {
            foreach (var input in json.EnumerateObject())
            {
                StreamRenderer.WriteLine($"      {input.Name} = {ToolCallFormatting.ToText(input.Value)}", null);
            }
        }

        StreamRenderer.WriteLine("    (its steps run unattended: only what your rules and the workflow's permissions allow)", ConsoleColor.DarkGray);
    }

    /// <summary>"change src/a.cs (−1 +3 lines)" / "create notes.md (12 lines)" / "overwrite x.json (40 lines, was 38)", plus the preview text.</summary>
    private static (string Summary, string Preview) Describe(PermissionRequest request)
    {
        string Arg(string name) => request.Arguments.TryGetValue(name, out var v) ? ToolCallFormatting.ToText(v) : string.Empty;
        static int Lines(string text) => text.Length == 0 ? 0 : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Length;

        if (request.Tool == "edit")
        {
            var oldText = Arg("oldText");
            var newText = Arg("newText");
            var diff = string.Join('\n',
                oldText.ReplaceLineEndings("\n").Split('\n').Select(l => "- " + l)
                    .Concat(newText.Length == 0 ? Enumerable.Empty<string>() : newText.ReplaceLineEndings("\n").Split('\n').Select(l => "+ " + l)));
            return ($"change {request.Subject} (−{Lines(oldText)} +{Lines(newText)} lines)", diff);
        }

        var content = Arg("content");
        var existing = TryCountExistingLines(request.Subject);
        var what = existing is null
            ? $"create {request.Subject} ({Lines(content)} lines)"
            : $"overwrite {request.Subject} ({Lines(content)} lines, was {existing})";
        return (what, content);
    }

    private static int? TryCountExistingLines(string subject)
    {
        try
        {
            var path = Path.IsPathRooted(subject) ? subject : Path.Combine(Environment.CurrentDirectory, subject);
            return File.Exists(path) ? File.ReadAllLines(path).Length : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void ShowPreview(string tool, string preview)
    {
        var lines = preview.ReplaceLineEndings("\n").Split('\n');
        foreach (var line in lines.Take(MaxPreviewLines))
        {
            var color = tool == "edit"
                ? line.StartsWith("- ", StringComparison.Ordinal) ? ConsoleColor.Red : ConsoleColor.Green
                : ConsoleColor.DarkGray;
            StreamRenderer.WriteLine($"    │ {line}", color);
        }

        if (lines.Length > MaxPreviewLines)
        {
            StreamRenderer.WriteLine($"    │ ... {lines.Length - MaxPreviewLines} more lines", ConsoleColor.DarkGray);
        }
    }
}
