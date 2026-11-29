using System.Diagnostics;
using System.Text;

namespace Maxwell.Agents.Attachments;

/// <summary>
/// Turns an <see cref="AttachmentReference"/> into something a chat message can carry,
/// picking a strategy by extension (and, for unknown extensions, by sniffing the bytes):
///
/// - images (png/jpg/gif/webp/bmp) → raw bytes, sent natively to the vision model;
/// - documents (pdf/docx/pptx/xlsx/epub/html/...) → Markdown via markitdown;
/// - text files (code, md, json, csv, ...) → inlined as-is;
/// - directories → a file listing;
/// - anything else → try markitdown, otherwise <see cref="AttachmentKind.Failed"/>.
/// </summary>
public sealed class AttachmentLoader(AttachmentOptions? options = null)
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

    // Binary or markup-heavy formats markitdown converts to clean Markdown.
    private static readonly Dictionary<string, string> ConvertibleTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".xls"] = "application/vnd.ms-excel",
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
    public static string DescribeActivity(AttachmentReference reference)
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

            if (ConvertibleTypes.TryGetValue(extension, out var docType))
            {
                return await ConvertAsync(reference, info, docType, cancellationToken);
            }

            var bytes = await File.ReadAllBytesAsync(reference.FullPath, cancellationToken);
            if (TryDecodeText(bytes, out var text))
            {
                return TextAttachment(reference, AttachmentKind.Text, "text/plain", text, info.Length);
            }

            // Unknown binary: markitdown understands a few more formats than we list; give it a go.
            return await ConvertAsync(reference, info, "application/octet-stream", cancellationToken);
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

        if (info.Length > _options.MaxImageBytes)
        {
            return Fail(reference, info.Length, $"image is {FormatBytes(info.Length)}, over the {FormatBytes(_options.MaxImageBytes)} limit", mediaType);
        }

        var data = await File.ReadAllBytesAsync(reference.FullPath, cancellationToken);
        return new LoadedAttachment
        {
            Reference = reference,
            Kind = AttachmentKind.Image,
            MediaType = mediaType,
            Data = data,
            SizeBytes = info.Length,
        };
    }

    private async Task<LoadedAttachment> ConvertAsync(AttachmentReference reference, FileInfo info, string mediaType, CancellationToken cancellationToken)
    {
        var (ok, output) = await RunMarkItDownAsync(reference.FullPath, cancellationToken);
        if (!ok)
        {
            return Fail(reference, info.Length, output, mediaType);
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            return Fail(reference, info.Length, "markitdown produced no text (scanned PDF without OCR, or an unsupported format?)", mediaType);
        }

        // For formats it doesn't know, markitdown just echoes the raw bytes back - don't feed that to the model.
        if (!LooksLikeText(output))
        {
            return Fail(reference, info.Length, $"unsupported binary format ({(info.Extension.Length > 0 ? info.Extension : "no extension")})", mediaType);
        }

        return TextAttachment(reference, AttachmentKind.Converted, mediaType, output, info.Length);
    }

    private async Task<(bool Ok, string Output)> RunMarkItDownAsync(string path, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.MarkItDownCommand,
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
        catch (Exception ex)
        {
            return (false,
                $"could not run '{_options.MarkItDownCommand}' ({ex.Message}). Install it with " +
                "`pip install 'markitdown[all]'` or point MAXWELL_MARKITDOWN at the executable");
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
                return (false, $"markitdown failed (exit {process.ExitCode}): {LastLine(stderr)}");
            }

            return (true, stdout);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return (false, $"markitdown timed out after {_options.MarkItDownTimeout.TotalSeconds:0}s");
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

    private LoadedAttachment TextAttachment(AttachmentReference reference, AttachmentKind kind, string mediaType, string text, long size)
    {
        var truncated = text.Length > _options.MaxTextChars;
        if (truncated)
        {
            text = text[.._options.MaxTextChars] +
                   $"\n\n... [truncated: showing the first {_options.MaxTextChars:N0} of {text.Length:N0} characters; " +
                   "use the read tool to see the rest]";
        }

        return new LoadedAttachment
        {
            Reference = reference,
            Kind = kind,
            MediaType = mediaType,
            Text = text,
            Truncated = truncated,
            SizeBytes = size,
        };
    }

    /// <summary>Text if the bytes are valid UTF-8 (BOM optional) with no NUL characters; binary otherwise.</summary>
    internal static bool TryDecodeText(byte[] bytes, out string text)
    {
        text = string.Empty;
        var span = bytes.AsSpan();
        if (span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            span = span[3..];
        }

        if (span.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            // Probably Latin-1/Windows-1252 text or a binary format. Accept it as Latin-1 only if it
            // is overwhelmingly printable, so legacy-encoded text still works but binaries don't.
            var printable = 0;
            foreach (var b in span)
            {
                if (b is >= 0x20 or (byte)'\n' or (byte)'\r' or (byte)'\t')
                {
                    printable++;
                }
            }

            if (span.Length > 0 && printable >= span.Length * 0.95)
            {
                text = Encoding.Latin1.GetString(span);
                return true;
            }

            return false;
        }
    }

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

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };
}
