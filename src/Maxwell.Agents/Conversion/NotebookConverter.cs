using System.Text;
using System.Text.Json;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// Jupyter notebook (.ipynb) → Markdown: Markdown cells as they are, code cells as fenced blocks in the
/// notebook's language, and their text outputs (shortened when long). Images in outputs are left out.
/// </summary>
internal sealed class NotebookConverter : IDocumentConverter
{
    /// <summary>Longest output kept per cell.</summary>
    internal const int MaxOutputChars = 2000;

    public IReadOnlyCollection<string> Extensions { get; } = [".ipynb"];

    public string Convert(Stream input, ConversionContext context)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(input);
        }
        catch (JsonException ex)
        {
            throw new DocumentConversionException($"{context.FileName} isn't a valid notebook (not JSON): {ex.Message}", ex);
        }

        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array)
            {
                throw new DocumentConversionException($"{context.FileName} isn't a Jupyter notebook (no cells)");
            }

            var language = Language(root);
            var output = new StringBuilder();
            foreach (var cell in cells.EnumerateArray())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var source = Text(cell, "source").TrimEnd();
                switch (String(cell, "cell_type"))
                {
                    case "markdown":
                    case "raw":
                        if (source.Length > 0)
                        {
                            output.Append(source).Append("\n\n");
                        }

                        break;

                    case "code":
                        output.Append($"```{language}\n{source}\n```\n\n");
                        var outputs = Outputs(cell);
                        if (outputs.Length > 0)
                        {
                            output.Append($"Output:\n```\n{outputs}\n```\n\n");
                        }

                        break;
                }
            }

            return output.ToString();
        }
    }

    private static string Outputs(JsonElement cell)
    {
        if (!cell.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        foreach (var output in outputs.EnumerateArray())
        {
            switch (String(output, "output_type"))
            {
                case "stream":
                    text.Append(Text(output, "text"));
                    break;

                case "execute_result":
                case "display_data":
                    if (output.TryGetProperty("data", out var data))
                    {
                        var plain = Text(data, "text/plain");
                        text.Append(plain.Length > 0 ? plain : Text(data, "text/markdown")).Append('\n');
                    }

                    break;

                case "error":
                    text.Append($"{String(output, "ename")}: {String(output, "evalue")}\n");
                    break;
            }
        }

        var result = text.ToString().TrimEnd();
        return result.Length <= MaxOutputChars
            ? result
            : $"{result[..MaxOutputChars]}\n… [{result.Length - MaxOutputChars} more characters of output]";
    }

    private static string Language(JsonElement root)
    {
        if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            if (metadata.TryGetProperty("language_info", out var info) && String(info, "name") is { Length: > 0 } name)
            {
                return name;
            }

            if (metadata.TryGetProperty("kernelspec", out var kernel) && String(kernel, "language") is { Length: > 0 } language)
            {
                return language;
            }
        }

        return "python";
    }

    /// <summary>Notebook text is a string or an array of lines.</summary>
    private static string Text(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Concat(value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString())),
            _ => string.Empty,
        };
    }

    private static string String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
