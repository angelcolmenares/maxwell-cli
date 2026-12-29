namespace Maxwell.App.Commands;

/// <summary>Reads a choice from a numbered list: digits, Enter (alone: the first), Esc (none), Backspace.</summary>
public static class NumberedChoice
{
    /// <returns>The chosen index (0-based), or null for Esc.</returns>
    public static int? Read(int count, string escape, Func<ConsoleKeyInfo> readKey, Action<string> write)
    {
        var typed = string.Empty;
        write($"  [1-{count}, Enter = 1, Esc = {escape}] › ");
        while (true)
        {
            var key = readKey();
            switch (key.Key)
            {
                case ConsoleKey.Escape:
                    write("\n");
                    return null;

                case ConsoleKey.Enter:
                    var choice = typed.Length == 0 ? 1 : int.Parse(typed, System.Globalization.CultureInfo.InvariantCulture);
                    if (choice >= 1 && choice <= count)
                    {
                        write("\n");
                        return choice - 1;
                    }

                    // Out of range: start over.
                    write(new string('\b', typed.Length) + new string(' ', typed.Length) + new string('\b', typed.Length));
                    typed = string.Empty;
                    break;

                case ConsoleKey.Backspace when typed.Length > 0:
                    typed = typed[..^1];
                    write("\b \b");
                    break;

                default:
                    if (char.IsAsciiDigit(key.KeyChar) && typed.Length < 3)
                    {
                        typed += key.KeyChar;
                        write(key.KeyChar.ToString());
                    }

                    break;
            }
        }
    }
}
