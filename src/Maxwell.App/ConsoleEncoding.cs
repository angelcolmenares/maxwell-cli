using System.Text;

namespace Maxwell.App;

/// <summary>
/// On Windows, Maxwell's console speaks UTF-8 while it runs. A console's code page is inherited: under
/// <c>dotnet run</c> the SDK has already switched it to UTF-8 (65001), but launched directly (the installed
/// tool) it's the system's legacy one - 850 on a Spanish Windows - where ✓ becomes "V" and → or ✅ "?".
/// It matters beyond looks: a Maxwell started by a library (vision.sh) writes its answer through that code
/// page, and the parent reads it as UTF-8, so accented letters arrived garbled. The original code pages
/// are put back on exit, so the shell isn't left changed. Elsewhere the terminal's locale is already UTF-8.
/// </summary>
public static class ConsoleEncoding
{
    /// <summary>Switches to UTF-8 (without a byte-order mark) when needed; returns what puts things back, or null.</summary>
    public static Action? UseUtf8() =>
        OperatingSystem.IsWindows()
            ? UseUtf8(() => Console.OutputEncoding, e => Console.OutputEncoding = e, () => Console.InputEncoding, e => Console.InputEncoding = e)
            : null;

    /// <summary>The same, on any getters and setters (tests).</summary>
    internal static Action? UseUtf8(Func<Encoding> getOutput, Action<Encoding> setOutput, Func<Encoding> getInput, Action<Encoding> setInput)
    {
        Encoding output, input;
        try
        {
            (output, input) = (getOutput(), getInput());
        }
        catch (IOException)
        {
            return null; // no console (a service, a detached process)
        }

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var restore = new List<Action>();
        foreach (var (current, set) in new[] { (output, setOutput), (input, setInput) })
        {
            if (current.CodePage == Encoding.UTF8.CodePage)
            {
                continue;
            }

            try
            {
                set(utf8);
                restore.Add(() => set(current));
            }
            catch (IOException)
            {
                // A console that refuses: carry on as it is.
            }
        }

        return restore.Count == 0
            ? null
            : () =>
            {
                foreach (var undo in restore)
                {
                    try
                    {
                        undo();
                    }
                    catch (IOException)
                    {
                    }
                }
            };
    }
}
