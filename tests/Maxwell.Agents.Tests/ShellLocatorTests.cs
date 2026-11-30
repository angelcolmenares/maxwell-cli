using Maxwell.Agents.Tools;

namespace Maxwell.Agents.Tests;

public sealed class ShellLocatorTests
{
    private static readonly string?[] StandardRoots = [@"C:\Program Files", @"C:\Program Files (x86)", @"C:\Users\ana\AppData\Local\Programs"];

    [Fact]
    public void Maxwell_bash_wins_everywhere()
    {
        Assert.Equal(@"D:\tools\bash.exe", Find(@"""D:\tools\bash.exe""", null, windows: true));
        Assert.Equal("/opt/bash", Find("/opt/bash", null, windows: false));
    }

    [Fact]
    public void Finds_git_for_windows_in_program_files()
    {
        Assert.Equal(
            @"C:\Program Files\Git\bin\bash.exe",
            Find(null, @"C:\Windows\System32", windows: true, @"C:\Program Files\Git\bin\bash.exe"));
    }

    [Fact]
    public void Finds_a_per_user_install()
    {
        Assert.Equal(
            @"C:\Users\ana\AppData\Local\Programs\Git\bin\bash.exe",
            Find(null, null, windows: true, @"C:\Users\ana\AppData\Local\Programs\Git\bin\bash.exe"));
    }

    [Theory]
    [InlineData(@"C:\Archivos de programa\Git\cmd")]          // Git's installer puts …\Git\cmd on PATH
    [InlineData(@"C:\Archivos de programa\Git\bin")]
    [InlineData(@"C:\Archivos de programa\Git\mingw64\bin")]
    public void Finds_a_custom_install_through_git_on_path(string gitFolder)
    {
        Assert.Equal(
            @"C:\Archivos de programa\Git\bin\bash.exe",
            Find(null, $@"C:\Windows\System32;{gitFolder};C:\tools", windows: true,
                gitFolder + @"\git.exe",
                @"C:\Archivos de programa\Git\bin\bash.exe",
                @"C:\Windows\System32\bash.exe"));
    }

    [Fact]
    public void Ignores_wsl_bash_on_path()
    {
        Assert.Equal("bash", Find(null, @"C:\Windows\System32;C:\Users\ana\AppData\Local\Microsoft\WindowsApps", windows: true,
            @"C:\Windows\System32\bash.exe",
            @"C:\Users\ana\AppData\Local\Microsoft\WindowsApps\bash.exe"));

        Assert.Equal(@"C:\msys64\usr\bin\bash.exe", Find(null, @"C:\Windows\System32;C:\msys64\usr\bin", windows: true,
            @"C:\Windows\System32\bash.exe",
            @"C:\msys64\usr\bin\bash.exe"));
    }

    [Fact]
    public void On_linux_and_macos_uses_bin_bash_or_path()
    {
        Assert.Equal("/bin/bash", Find(null, "/usr/bin", windows: false, "/bin/bash"));
        Assert.Equal("bash", Find(null, "/run/current-system/sw/bin", windows: false)); // NixOS: no /bin/bash
    }

    private static string Find(string? configured, string? path, bool windows, params string[] existingFiles) =>
        ShellLocator.FindBash(configured, path, windows, existingFiles.Contains, StandardRoots);
}
