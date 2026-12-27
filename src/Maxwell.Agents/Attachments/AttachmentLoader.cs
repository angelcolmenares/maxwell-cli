using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Maxwell.Conversion;

namespace Maxwell.Agents.Attachments;

/// <summary>
/// Turns an <see cref="AttachmentReference"/> into something a chat message can carry,
/// picking a strategy by extension (and, for unknown extensions, by sniffing the bytes):
///
/// - images (png/jpg/gif/webp/bmp) → raw bytes, sent natively to the vision model;
/// - documents (docx/pptx/xlsx/xls/epub/html/ipynb/zip) → Markdown with the built-in converters
///   (<see cref="DocumentConverters"/>); other documents (pdf, msg, audio) → an external markitdown, if installed;
/// - text files (code, md, json, csv, ...) → inlined as-is;
/// - directories → a file listing;
/// - anything else → try the external converter, otherwise <see cref="AttachmentKind.Failed"/>.
/// </summary>
public sealed class AttachmentLoader(AttachmentOptions? options = null, IPasswordPrompt? passwordPrompt = null)
{
    private readonly AttachmentOptions _options = options ?? new AttachmentOptions();

    public AttachmentOptions Options => _options;

    // Formats llama.cpp's mtmd image decoder (stb_image) handles.
    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
    };

    // Binary or markup-heavy formats converted to Markdown (built in, or by an external markitdown).
    private static readonly Dictionary<string, string> ConvertibleTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".docm"] = "application/vnd.ms-word.document.macroEnabled.12",
        [".dotx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.template",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".pptm"] = "application/vnd.ms-powerpoint.presentation.macroEnabled.12",
        [".ppsx"] = "application/vnd.openxmlformats-officedocument.presentationml.slideshow",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".xlsm"] = "application/vnd.ms-excel.sheet.macroEnabled.12",
        [".xlsb"] = "application/vnd.ms-excel.sheet.binary.macroEnabled.12",
        [".xls"] = "application/vnd.ms-excel",
        [".xhtml"] = "application/xhtml+xml",
        [".epub"] = "application/epub+zip",
        [".msg"] = "application/vnd.ms-outlook",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".ipynb"] = "application/x-ipynb+json",
        [".zip"] = "application/zip",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".m4a"] = "audio/mp4",
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".maxwell", "bin", "obj", "node_modules", ".vs", ".idea", "__pycache__", ".venv",
    };

    /// <summary>What <see cref="LoadAsync"/> is about to do with a reference, for progress messages.</summary>
    public static string DescribeActivity(AttachmentReference reference) =>
        DescribeActivity(reference, DocumentConverters.Default);

    internal static string DescribeActivity(AttachmentReference reference, DocumentConverters converters)
    {
        if (Directory.Exists(reference.FullPath))
        {
            return "listing";
        }

        var extension = Path.GetExtension(reference.FullPath);
        if (ImageTypes.ContainsKey(extension))
        {
            return "reading image";
        }

        if (converters.TryGet(extension, out _))
        {
            return "converting";
        }

        return ConvertibleTypes.ContainsKey(extension) ? "converting with markitdown" : "reading";
    }

    public async Task<LoadedAttachment> LoadAsync(AttachmentReference reference, CancellationToken cancellationToken = default)
    {
        try
        {
            if (Directory.Exists(reference.FullPath))
            {
                return LoadDirectory(reference);
            }

            var info = new FileInfo(reference.FullPath);
            var extension = info.Extension;

            if (ImageTypes.TryGetValue(extension, out var imageType))
            {
                return await LoadImageAsync(reference, info, imageType, cancellationToken);
            }

            if (info.Length > _options.MaxFileBytes)
            {
                return Fail(reference, info.Length, $"file is {FormatBytes(info.Length)}, over the {FormatBytes(_options.MaxFileBytes)} limit");
            }

            if (_options.Converters.TryGet(extension, out _))
            {
                return await ConvertBuiltInAsync(reference, info, MediaTypeOf(extension), cancellationToken);
            }

            if (ConvertibleTypes.TryGetValue(extension, out var docType))
            {
                return await ConvertExternallyAsync(reference, info, docType, cancellationToken);
            }

            var bytes = await File.ReadAllBytesAsync(reference.FullPath, cancellationToken);
            if (TryDecodeText(bytes, out var text))
            {
                return TextAttachment(reference, AttachmentKind.Text, "text/plain", text, info.Length);
            }

            // Unknown binary: an external markitdown understands a few more formats than we list; give it a go.
            return await ConvertExternallyAsync(reference, info, "application/octet-stream", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(reference, 0, ex.Message);
        }
    }

    private async Task<LoadedAttachment> LoadImageAsync(AttachmentReference reference, FileInfo info, string mediaType, CancellationToken cancellationToken)
    {
        if (!_options.SupportsImages)
        {
            return Fail(reference, info.Length, "this agent's model doesn't accept images (agents.json: \"supportsImages\": false)", mediaType);
        }

        // With a pixel limit a big file may still fit once shrunk; it only has to be readable.
        var readLimit = _options.MaxImagePixels is null ? _options.MaxImageBytes : Math.Max(_options.MaxImageBytes, _options.MaxFileBytes);
        if (info.Length > readLimit)
        {
            return Fail(reference, info.Length, $"image is {FormatBytes(info.Length)}, over the {FormatBytes(readLimit)} limit", mediaType);
        }

        var data = await File.ReadAllBytesAsync(reference.FullPath, cancellationToken);
        ImageResizer.Resized? resized = null;
        if (_options.MaxImagePixels is { } maxPixels)
        {
            if (ImageHeader.Read(data) is not { } header)
            {
                return Fail(reference, info.Length, $"its contents aren't a PNG, JPEG, GIF, WebP or BMP image, so Maxwell can't check it against this agent's {maxPixels:N0} pixels (agents.json \"maxImagePixels\")", mediaType);
            }

            try
            {
                resized = await _options.ImageResizer.FitWithinAsync(data, maxPixels, cancellationToken);
            }
            catch (ImageResizeException ex)
            {
                return Fail(reference, info.Length, $"it's {header.Width}x{header.Height}, over this agent's {maxPixels:N0} pixels (agents.json \"maxImagePixels\"), and {ex.Message}", mediaType);
            }
        }

        var sent = resized?.Data ?? data;
        if (sent.LongLength > _options.MaxImageBytes)
        {
            return Fail(reference, info.Length, $"image is {FormatBytes(sent.LongLength)}, over the {FormatBytes(_options.MaxImageBytes)} limit", mediaType);
        }

        return new LoadedAttachment
        {
            Reference = reference,
            Kind = AttachmentKind.Image,
            MediaType = resized?.MediaType ?? mediaType,
            Data = sent,
            SizeBytes = info.Length,
            Resized = resized is null ? null : new ImageResize(resized.OriginalWidth, resized.OriginalHeight, resized.Width, resized.Height, sent.LongLength, resized.Tool),
        };
    }

    private static string MediaTypeOf(string extension) =>
        ConvertibleTypes.TryGetValue(extension, out var mediaType) ? mediaType : "application/octet-stream";

    /// <summary>
    /// Converts with the built-in converters. If one can't read the file (damaged, or a variant it doesn't
    /// handle), an external markitdown gets a try before giving up.
    /// </summary>
    private async Task<LoadedAttachment> ConvertBuiltInAsync(AttachmentReference reference, FileInfo info, string mediaType, CancellationToken cancellationToken)
    {
        string markdown;
        bool decrypted;
        try
        {
            (markdown, decrypted) = await DocumentPasswords.ConvertWithPasswordAsync(
                _options.Converters, reference.FullPath, reference.DisplayPath, passwordPrompt, cancellationToken, complete: _options.Complete);
        }
        catch (DocumentPasswordException ex)
        {
            return Fail(reference, info.Length, ex.Message, mediaType); // an external converter can't open it either
        }
        catch (DocumentConversionException ex)
        {
            var fallback = await ConvertExternallyAsync(reference, info, mediaType, cancellationToken, quietWhenMissing: true);
            return fallback is { Kind: AttachmentKind.Converted } ? fallback : Fail(reference, info.Length, ex.Message, mediaType);
        }

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return Fail(reference, info.Length, "the document has no text", mediaType);
        }

        return TextAttachment(reference, AttachmentKind.Converted, mediaType, markdown, info.Length, LoadedAttachment.BuiltInConverter, decrypted);
    }

    /// <summary>
    /// Whether <c>convert</c> turns files like this into Markdown: the built-in converters' formats and the
    /// ones the external markitdown handles (.msg, audio...). Plain text, Markdown and images aren't.
    /// </summary>
    public static bool IsConvertible(string extension, DocumentConverters converters) =>
        converters.TryGet(extension, out _) || ConvertibleTypes.ContainsKey(extension);

    private async Task<LoadedAttachment> ConvertExternallyAsync(
        AttachmentReference reference, FileInfo info, string mediaType, CancellationToken cancellationToken, bool quietWhenMissing = false)
    {
        var commands = _options.MarkItDownCommand is { } configured ? [configured] : AttachmentOptions.DefaultMarkItDownCommands;
        var cache = _options.Converters.Cache;
        foreach (var command in commands)
        {
            // External tools are the slow ones (markitdown on a long PDF): reuse an earlier conversion.
            var cacheKey = $"external:{command}";
            if (cache is not null && await cache.TryGetAsync(reference.FullPath, cacheKey, cancellationToken) is { } cached)
            {
                return TextAttachment(reference, AttachmentKind.Converted, mediaType, cached, info.Length, Path.GetFileNameWithoutExtension(command));
            }

            var (started, ok, output) = await RunMarkItDownAsync(command, reference.FullPath, cancellationToken);
            if (!started)
            {
                continue; // not installed: try the next one
            }

            if (!ok)
            {
                return Fail(reference, info.Length, output, mediaType);
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                return Fail(reference, info.Length, $"{command} produced no text (scanned PDF without OCR, or an unsupported format?)", mediaType);
            }

            // For formats it doesn't know, markitdown just echoes the raw bytes back - don't feed that to the model.
            if (!LooksLikeText(output))
            {
                return Fail(reference, info.Length, $"unsupported binary format ({(info.Extension.Length > 0 ? info.Extension : "no extension")})", mediaType);
            }

            if (cache is not null)
            {
                await cache.SetAsync(reference.FullPath, cacheKey, output, cancellationToken);
            }

            return TextAttachment(reference, AttachmentKind.Converted, mediaType, output, info.Length, Path.GetFileNameWithoutExtension(command));
        }

        var kind = info.Extension.Length > 0 ? $"'{info.Extension}' files" : "files without an extension";
        return Fail(reference, info.Length,
            quietWhenMissing
                ? "no external converter installed to try instead"
                : $"Maxwell can't convert {kind} by itself. Install markitdown (`pip install 'markitdown[all]'`) or " +
                  "markitdown-dotnet (`dotnet tool install -g ElBruno.MarkItDotNet.Cli`), or point MAXWELL_MARKITDOWN at a converter" +
                  (_options.MarkItDownCommand is { } tried ? $" (tried '{tried}')" : string.Empty),
            mediaType);
    }

    /// <summary>Runs an external converter. <c>Started</c> is false when the command isn't installed.</summary>
    private async Task<(bool Started, bool Ok, string Output)> RunMarkItDownAsync(string command, string path, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(path);

        // markitdown is Python: make sure it writes UTF-8 to the pipe on Windows too.
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return (false, false, string.Empty); // not found (or not executable)
        }

        using var timeoutCts = new CancellationTokenSource(_options.MarkItDownTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(linked.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linked.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                return (true, false, $"{command} failed (exit {process.ExitCode}): {LastLine(stderr)}");
            }

            return (true, true, stdout);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return (true, false, $"{command} timed out after {_options.MarkItDownTimeout.TotalSeconds:0}s");
        }
    }

    private LoadedAttachment LoadDirectory(AttachmentReference reference)
    {
        var builder = new StringBuilder();
        var count = 0;
        var truncated = false;

        void Walk(string dir, string indent)
        {
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception)
            {
                return; // unreadable subfolder - skip it
            }

            foreach (var entry in entries)
            {
                if (count >= _options.MaxDirectoryEntries)
                {
                    truncated = true;
                    return;
                }

                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (SkippedDirectories.Contains(name))
                    {
                        continue;
                    }

                    builder.Append(indent).Append(name).AppendLine("/");
                    count++;
                    Walk(entry, indent + "  ");
                }
                else
                {
                    builder.Append(indent).AppendLine(name);
                    count++;
                }
            }
        }

        Walk(reference.FullPath, string.Empty);
        if (truncated)
        {
            builder.AppendLine($"... (listing stopped at {_options.MaxDirectoryEntries} entries)");
        }

        return new LoadedAttachment
        {
            Reference = reference,
            Kind = AttachmentKind.Directory,
            MediaType = "inode/directory",
            Text = count == 0 ? "(empty directory)" : builder.ToString(),
            Truncated = truncated,
        };
    }

    private LoadedAttachment TextAttachment(AttachmentReference reference, AttachmentKind kind, string mediaType, string text, long size, string? converter = null, bool decrypted = false)
    {
        var truncated = text.Length > _options.MaxTextChars;
        if (truncated)
        {
            // read shows text files and built-in conversions in full; an external tool's output it can't.
            var rest = converter is null || converter == LoadedAttachment.BuiltInConverter
                ? "use the read tool to see the rest"
                : $"the rest isn't available through the read tool; run {converter} on the file with bash if you need it";
            text = text[.._options.MaxTextChars] +
                   $"\n\n... [truncated: showing the first {_options.MaxTextChars:N0} of {text.Length:N0} characters; {rest}]";
        }

        return new LoadedAttachment
        {
            Reference = reference,
            Kind = kind,
            MediaType = mediaType,
            Text = text,
            Truncated = truncated,
            SizeBytes = size,
            Converter = converter,
            Decrypted = decrypted,
        };
    }

    /// <summary>See <see cref="TextBytes.TryDecode"/>.</summary>
    internal static bool TryDecodeText(byte[] bytes, out string text) => TextBytes.TryDecode(bytes, out text);

    private static bool LooksLikeText(string text)
    {
        var sample = text.AsSpan(0, Math.Min(text.Length, 8192));
        var control = 0;
        foreach (var c in sample)
        {
            if (c == '\0' || c == '\uFFFD')
            {
                return false;
            }

            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
            {
                control++;
            }
        }

        return control <= sample.Length * 0.02;
    }

    private static LoadedAttachment Fail(AttachmentReference reference, long size, string error, string mediaType = "application/octet-stream") =>
        new()
        {
            Reference = reference,
            Kind = AttachmentKind.Failed,
            MediaType = mediaType,
            SizeBytes = size,
            Error = error,
        };

    private static string LastLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "(no error output)" : lines[^1];
    }

    public static string FormatBytes(long bytes) => TextBytes.FormatSize(bytes);
}
