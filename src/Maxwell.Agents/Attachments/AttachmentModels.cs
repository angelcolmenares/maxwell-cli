namespace Maxwell.Agents.Attachments;

/// <summary>How an @-referenced file ends up in the message sent to the model.</summary>
public enum AttachmentKind
{
    /// <summary>Sent natively as image bytes (an OpenAI-style image_url part; llama.cpp needs an mmproj loaded).</summary>
    Image,

    /// <summary>A plain-text file (source code, Markdown, JSON, CSV, ...) inlined as-is.</summary>
    Text,

    /// <summary>A binary document (PDF, DOCX, PPTX, XLSX, ...) converted to Markdown with markitdown, then inlined.</summary>
    Converted,

    /// <summary>A directory: a file listing is inlined so the model knows what's there (it can then use its read tool).</summary>
    Directory,

    /// <summary>The file was found but couldn't be attached (too big, conversion failed, model has no vision, ...). See <see cref="LoadedAttachment.Error"/>.</summary>
    Failed,
}

/// <summary>One @reference found in the prompt, resolved to a real path on disk.</summary>
/// <param name="Token">The text as written in the prompt, including the @ (and quotes, if any).</param>
/// <param name="FullPath">Absolute path of the file or directory.</param>
/// <param name="DisplayPath">Path relative to the working directory when possible, for labels shown to the model and the user.</param>
public sealed record AttachmentReference(string Token, string FullPath, string DisplayPath);

/// <summary>Result of <see cref="AttachmentParser.Parse"/>.</summary>
/// <param name="References">Distinct references that point at an existing file or directory, in prompt order.</param>
/// <param name="Missing">Tokens that look like file paths (have an extension or a separator) but don't exist - worth a warning.</param>
public sealed record ParsedPrompt(IReadOnlyList<AttachmentReference> References, IReadOnlyList<string> Missing);

/// <summary>An attachment after it has been read/converted, ready to be put into a chat message.</summary>
public sealed class LoadedAttachment
{
    public required AttachmentReference Reference { get; init; }
    public required AttachmentKind Kind { get; init; }

    /// <summary>MIME type (e.g. image/png, application/pdf, text/plain).</summary>
    public string MediaType { get; init; } = "application/octet-stream";

    /// <summary>Raw bytes - only for <see cref="AttachmentKind.Image"/>.</summary>
    public byte[]? Data { get; init; }

    /// <summary>Text to inline - for Text, Converted and Directory.</summary>
    public string? Text { get; init; }

    /// <summary>True when <see cref="Text"/> was cut to <see cref="AttachmentOptions.MaxTextChars"/>.</summary>
    public bool Truncated { get; init; }

    /// <summary>Size of the file on disk, in bytes (0 for directories).</summary>
    public long SizeBytes { get; init; }

    /// <summary>Why the attachment couldn't be loaded - only for <see cref="AttachmentKind.Failed"/>.</summary>
    public string? Error { get; init; }

    /// <summary>Lightweight description for the transcript and the CLI (no bytes, no text).</summary>
    public AttachmentInfo ToInfo() => new()
    {
        Path = Reference.DisplayPath,
        Kind = Kind.ToString(),
        MediaType = MediaType,
        SizeBytes = SizeBytes,
        TextChars = Text?.Length,
        Truncated = Truncated,
        Error = Error,
    };
}

/// <summary>Limits and external tools used when loading attachments.</summary>
public sealed class AttachmentOptions
{
    /// <summary>Whether the target model accepts images natively. When false, images become <see cref="AttachmentKind.Failed"/> with a clear reason.</summary>
    public bool SupportsImages { get; init; } = true;

    /// <summary>Largest image sent to the model. Bigger images fail instead of blowing up the request.</summary>
    public long MaxImageBytes { get; init; } = 20 * 1024 * 1024;

    /// <summary>Largest input file read as text or handed to markitdown.</summary>
    public long MaxFileBytes { get; init; } = 50 * 1024 * 1024;

    /// <summary>Inlined text (plain or converted) is cut to this many characters, so one big PDF can't fill the whole context window.</summary>
    public int MaxTextChars { get; init; } = 100_000;

    /// <summary>Most entries listed for an @directory reference.</summary>
    public int MaxDirectoryEntries { get; init; } = 200;

    /// <summary>
    /// Command used to convert documents to Markdown. Defaults to the MAXWELL_MARKITDOWN
    /// environment variable, or "markitdown" on PATH (<c>pip install 'markitdown[all]'</c>).
    /// </summary>
    public string MarkItDownCommand { get; init; } =
        Environment.GetEnvironmentVariable("MAXWELL_MARKITDOWN") is { Length: > 0 } fromEnv ? fromEnv : "markitdown";

    public TimeSpan MarkItDownTimeout { get; init; } = TimeSpan.FromSeconds(120);
}

/// <summary>What was attached to a user turn - stored in the transcript and surfaced to the CLI.</summary>
public sealed class AttachmentInfo
{
    public string Path { get; set; } = string.Empty;

    /// <summary>One of <see cref="AttachmentKind"/>'s names: Image, Text, Converted, Directory, Failed.</summary>
    public string Kind { get; set; } = string.Empty;

    public string MediaType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }

    /// <summary>Characters of text inlined (Text/Converted/Directory only).</summary>
    public int? TextChars { get; set; }

    public bool Truncated { get; set; }
    public string? Error { get; set; }
}
