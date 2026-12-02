using System.ComponentModel;
using System.Reflection;
using Maxwell.Agents.Tools;
using Xunit;

namespace Maxwell.Agents.Tests;

public sealed class EnvironmentSectionTests
{
    private static readonly DateTime Wednesday = new(2026, 12, 2, 12, 0, 0);

    [Fact]
    public void Windows_SaysGitBashAndHowPathsLook()
    {
        var text = EnvironmentSection.Build(
            isWindows: true, "Microsoft Windows 10.0.26100", @"C:\Program Files\Git\bin\bash.exe", @"C:\code\project", Wednesday);

        Assert.StartsWith("## Environment", text);
        Assert.Contains("- Operating system: Windows (Microsoft Windows 10.0.26100)", text);
        Assert.Contains(@"Git Bash (C:\Program Files\Git\bin\bash.exe), not WSL", text);
        Assert.Contains("there is no /mnt/c", text);
        Assert.Contains(@"- Working directory: C:\code\project", text);
        Assert.EndsWith("- Today: 2026-12-02 (Wednesday)", text);
    }

    [Fact]
    public void Linux_NamesTheShell()
    {
        var text = EnvironmentSection.Build(isWindows: false, "Ubuntu 24.04.1 LTS", "/bin/bash", "/home/me/project", Wednesday);

        Assert.Contains("- Operating system: Ubuntu 24.04.1 LTS", text);
        Assert.Contains("- The bash tool runs /bin/bash.", text);
        Assert.DoesNotContain("Git Bash", text);
    }

    [Fact]
    public void AgentsWithoutBash_GetNoShellLine()
    {
        var text = EnvironmentSection.Build(isWindows: true, "Microsoft Windows 10.0.26100", bash: null, @"C:\code", Wednesday);

        Assert.DoesNotContain("bash", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheDayName_IsEnglish_WhateverTheCulture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("es-CO");
            var text = EnvironmentSection.Build(isWindows: false, "Linux", "/bin/bash", "/w", Wednesday);
            Assert.EndsWith("(Wednesday)", text);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void CreateTask_TellsTheModelToPutAtOnInputsOnly()
    {
        var method = typeof(TaskBoardTool).GetMethod(nameof(TaskBoardTool.CreateTask))!;
        var tool = method.GetCustomAttribute<DescriptionAttribute>()!.Description;
        var description = method.GetParameters().Single(p => p.Name == "description").GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("Put @ in front of each existing file the assignee must read", tool);
        Assert.Contains("Do NOT put @ in front of files the task creates or overwrites", tool);
        Assert.Contains("@absolute-path", description);
    }
}
