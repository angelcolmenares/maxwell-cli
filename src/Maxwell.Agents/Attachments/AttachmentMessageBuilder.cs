using System.Text;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Attachments;

/// <summary>
/// Builds the multimodal user <see cref="ChatMessage"/> for a prompt with @attachments:
/// the prompt text first, then one labelled part per attachment, in the order they were
/// referenced. Images become <see cref="DataContent"/> (which the OpenAI chat client sends
/// as an image_url data URI - what llama.cpp's server expects for vision models); everything
/// else becomes a <see cref="TextContent"/> block wrapped in &lt;attachment&gt; tags.
/// </summary>
public static class AttachmentMessageBuilder
{
    public static ChatMessage Build(string prompt, IReadOnlyList<LoadedAttachment> attachments)
    {
        List<AIContent> contents = [new TextContent(prompt)];

        foreach (var attachment in attachments)
        {
            var path = attachment.Reference.DisplayPath;
            switch (attachment.Kind)
            {
                case AttachmentKind.Image:
                    contents.Add(new TextContent($"\n\n[Attached image {attachment.Reference.Token} ({path}):]"));
                    contents.Add(new DataContent(attachment.Data!, attachment.MediaType) { Name = Path.GetFileName(path) });
                    break;

                case AttachmentKind.Text:
                case AttachmentKind.Converted:
                case AttachmentKind.Directory:
                    contents.Add(new TextContent(FormatTextBlock(attachment)));
                    break;

                case AttachmentKind.Failed:
                    // Tell the model too, so it doesn't pretend to have read the file.
                    contents.Add(new TextContent(
                        $"\n\n[Attachment {attachment.Reference.Token} ({path}) could not be loaded: {attachment.Error}]"));
                    break;
            }
        }

        return new ChatMessage(ChatRole.User, contents);
    }

    internal static string FormatTextBlock(LoadedAttachment attachment)
    {
        var source = attachment.Kind switch
        {
            AttachmentKind.Converted => $" converted=\"{attachment.Converter ?? LoadedAttachment.BuiltInConverter}\"",
            AttachmentKind.Directory => " type=\"directory-listing\"",
            _ => string.Empty,
        };

        var builder = new StringBuilder();
        builder.Append("\n\n<attachment path=\"").Append(attachment.Reference.DisplayPath).Append('"')
               .Append(" media-type=\"").Append(attachment.MediaType).Append('"')
               .Append(source)
               .Append(attachment.Truncated ? " truncated=\"true\"" : string.Empty)
               .AppendLine(">");
        builder.AppendLine(attachment.Text?.TrimEnd());
        builder.Append("</attachment>");
        return builder.ToString();
    }
}
