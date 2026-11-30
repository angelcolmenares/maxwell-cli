using AngleSharp.Html.Parser;
using ReverseMarkdown;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// HTML → Markdown (GitHub flavour) with ReverseMarkdown: headings, emphasis, links, lists, tables, code
/// blocks. Scripts, styles and comments are dropped, and so are images embedded as base64 (kilobytes of
/// noise for the model). The page's character set is detected from its BOM or <c>&lt;meta charset&gt;</c>.
/// </summary>
internal sealed class HtmlConverter : IDocumentConverter
{
    public IReadOnlyCollection<string> Extensions { get; } = [".html", ".htm", ".xhtml"];

    public string Convert(Stream input, ConversionContext context)
    {
        // AngleSharp reads the bytes the way a browser would (BOM, <meta charset>, then a fallback).
        var document = new HtmlParser().ParseDocument(input);
        return ToMarkdown(document.DocumentElement.OuterHtml);
    }

    internal static string ToMarkdown(string html)
    {
        var config = new Config { GithubFlavored = true };
        config.Formatting.RemoveComments = true;
        config.Formatting.ListBulletChar = '-';
        config.Links.SmartHref = true;
        config.Tags.Unknown = Config.UnknownTagsOption.Bypass;
        config.Images.Base64Handling = Config.Base64ImageHandling.Skip;

        return new Converter(config).Convert(html);
    }
}
