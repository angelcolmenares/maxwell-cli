using System.Collections.Concurrent;
using Maxwell.Conversion;

namespace Maxwell.Agents.Attachments;

/// <summary>What the password prompt is told: which file, and whether the last password was wrong.</summary>
/// <param name="DisplayPath">The file as the user referenced it.</param>
/// <param name="Attempt">1 for the first ask, up to <see cref="DocumentPasswords.MaxAttempts"/>.</param>
/// <param name="WrongPassword">The previous password (typed, or MAXWELL_PDF_PASSWORD) didn't open it.</param>
public sealed record PasswordRequest(string DisplayPath, int Attempt, bool WrongPassword);

/// <summary>Asks the user for a protected document's password (the chat asks on the console, input hidden).</summary>
public interface IPasswordPrompt
{
    /// <returns>The password, or null/empty to skip the file.</returns>
    Task<string?> AskAsync(PasswordRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Opens password-protected PDFs. The password is only ever handed to the PDF reader: never to the model,
/// never into the session, the command history or the conversion cache. It comes from, in order:
/// <list type="number">
///   <item>one typed earlier for the same file, unchanged since (kept in this process's memory only);</item>
///   <item><c>MAXWELL_PDF_PASSWORD</c> - read once at startup and removed from the environment, so the
///   processes Maxwell starts (an agent's bash) don't inherit it;</item>
///   <item>the chat's prompt, when there is one - up to <see cref="MaxAttempts"/> tries.</item>
/// </list>
/// Where nothing can ask (<c>-t</c>, <c>work</c>, workflows, nested runs) a file the variable doesn't open
/// is skipped with the reason.
/// </summary>
public static class DocumentPasswords
{
    public const string EnvironmentVariable = "MAXWELL_PDF_PASSWORD";
    public const int MaxAttempts = 3;

    private static readonly ConcurrentDictionary<string, string> Remembered = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly Lazy<string?> FromEnvironment = new(() =>
    {
        var value = Environment.GetEnvironmentVariable(EnvironmentVariable);
        Environment.SetEnvironmentVariable(EnvironmentVariable, null);
        return string.IsNullOrEmpty(value) ? null : value;
    });

    /// <summary>
    /// Takes MAXWELL_PDF_PASSWORD out of the environment (keeping it for Maxwell). Called at startup,
    /// before any tool can start a process; safe to call again.
    /// </summary>
    public static void CaptureEnvironment() => _ = FromEnvironment.Value;

    /// <summary>For tests: forget the passwords typed in this process.</summary>
    internal static void Forget() => Remembered.Clear();

    // A file is "the same" while its size and modification time are: a replaced file is asked about again.
    private static string Key(string fullPath)
    {
        var info = new FileInfo(fullPath);
        return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>
    /// Converts <paramref name="fullPath"/> with the built-in converters, opening it with a password when it
    /// needs one. Throws <see cref="DocumentPasswordException"/> when no password opened it (the message
    /// says why and what to do), or <see cref="DocumentConversionException"/> for other failures.
    /// </summary>
    public static async Task<string> ConvertAsync(
        DocumentConverters converters,
        string fullPath,
        string displayPath,
        IPasswordPrompt? prompt,
        CancellationToken cancellationToken,
        bool complete = false,
        string? environmentPassword = null,
        bool useEnvironment = true) =>
        (await ConvertWithPasswordAsync(converters, fullPath, displayPath, prompt, cancellationToken, complete, environmentPassword, useEnvironment)).Text;

    /// <summary>Like <see cref="ConvertAsync"/>, also saying whether a password opened it (the text is no longer protected).</summary>
    public static async Task<(string Text, bool Decrypted)> ConvertWithPasswordAsync(
        DocumentConverters converters,
        string fullPath,
        string displayPath,
        IPasswordPrompt? prompt,
        CancellationToken cancellationToken,
        bool complete = false,
        string? environmentPassword = null,
        bool useEnvironment = true)
    {
        try
        {
            return (await converters.ConvertFileAsync(fullPath, cancellationToken, complete), false);
        }
        catch (DocumentPasswordException)
        {
        }

        var name = Path.GetFileName(fullPath);
        var key = Key(fullPath);
        var wrong = false;

        foreach (var candidate in new[] { Remembered.GetValueOrDefault(key), environmentPassword ?? (useEnvironment ? FromEnvironment.Value : null) })
        {
            if (candidate is null)
            {
                continue;
            }

            if (await TryAsync(candidate) is { } text)
            {
                return (text, true);
            }

            wrong = true;
        }

        if (prompt is null)
        {
            throw new DocumentPasswordException(
                wrong
                    ? $"{name} is password-protected and {EnvironmentVariable} doesn't open it"
                    : $"{name} is password-protected: in the chat (@{name} or /convert) Maxwell asks for the password; elsewhere set {EnvironmentVariable}",
                passwordGiven: wrong);
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var typed = await prompt.AskAsync(new PasswordRequest(displayPath, attempt, wrong), cancellationToken);
            if (string.IsNullOrEmpty(typed))
            {
                throw new DocumentPasswordException($"{name} is password-protected, and no password was given", passwordGiven: false);
            }

            if (await TryAsync(typed) is { } text)
            {
                return (text, true);
            }

            wrong = true;
        }

        throw new DocumentPasswordException($"{name} is password-protected: wrong password, {MaxAttempts} tries", passwordGiven: true);

        async Task<string?> TryAsync(string password)
        {
            try
            {
                var text = await converters.ConvertFileAsync(fullPath, cancellationToken, complete, password);
                Remembered[key] = password;
                return text;
            }
            catch (DocumentPasswordException ex) when (ex.PasswordGiven)
            {
                return null;
            }
        }
    }
}
