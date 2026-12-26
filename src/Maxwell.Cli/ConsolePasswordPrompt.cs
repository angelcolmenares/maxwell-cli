using Maxwell.Agents.Attachments;
using Maxwell.App.Rendering;

namespace Maxwell.Cli;

/// <summary>
/// Asks for the password of a protected PDF attached with @, in the chat. The input is hidden (• per
/// character) and goes to the PDF reader only - not to the model, the session or the command history:
///
/// <code>
///   🔒 report.pdf is password-protected.
///     Password (Enter to skip): ••••••
///   ✗ That password doesn't open it.
///     Password (Enter to skip, try 2 of 3): ••••••••
/// </code>
/// </summary>
internal sealed class ConsolePasswordPrompt(StreamRenderer renderer) : IPasswordPrompt
{
    public Task<string?> AskAsync(PasswordRequest request, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
        {
            return Task.FromResult<string?>(null);
        }

        // Pause the "converting report.pdf" spinner, and keep the turn's key watcher off the keyboard.
        return Task.FromResult(renderer.Interrupt(() =>
        {
            lock (ConsoleInput.Gate)
            {
                return Ask(request);
            }
        }));
    }

    private static string? Ask(PasswordRequest request)
    {
        if (request.Attempt == 1)
        {
            StreamRenderer.WriteLine($"  🔒 {request.DisplayPath} is password-protected.", ConsoleColor.Yellow);
        }

        if (request.WrongPassword)
        {
            StreamRenderer.WriteLine(
                request.Attempt == 1 ? $"  ✗ {DocumentPasswords.EnvironmentVariable} doesn't open it." : "  ✗ That password doesn't open it.",
                ConsoleColor.Yellow);
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write(request.Attempt == 1
            ? "    Password (Enter to skip): "
            : $"    Password (Enter to skip, try {request.Attempt} of {DocumentPasswords.MaxAttempts}): ");
        Console.ResetColor();

        var password = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    Console.WriteLine();
                    return password.ToString();
                case ConsoleKey.Escape:
                    Console.WriteLine();
                    return null;
                case ConsoleKey.Backspace:
                    if (password.Length > 0)
                    {
                        password.Length--;
                        Console.Write("\b \b");
                    }

                    break;
                default:
                    if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.U)
                    {
                        Console.Write(new string('\b', password.Length) + new string(' ', password.Length) + new string('\b', password.Length));
                        password.Clear();
                    }
                    else if (!char.IsControl(key.KeyChar))
                    {
                        password.Append(key.KeyChar);
                        Console.Write('•');
                    }

                    break;
            }
        }
    }
}
