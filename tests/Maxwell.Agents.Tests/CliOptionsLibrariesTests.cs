using Maxwell.Cli;

namespace Maxwell.Agents.Tests;

public sealed class CliOptionsLibrariesTests
{
    [Fact]
    public void Parses_libraries_and_libraries_trust()
    {
        var list = CliOptions.Parse(["libraries"]);
        Assert.Equal(CliCommand.Libraries, list.Command);
        Assert.Null(list.TrustLibrary);

        var trust = CliOptions.Parse(["libraries", "trust", "deploy.sh"]);
        Assert.Equal(CliCommand.Libraries, trust.Command);
        Assert.Equal("deploy.sh", trust.TrustLibrary);
    }

    [Theory]
    [InlineData("libraries", "trust")]
    [InlineData("libraries", "--agent", "Maxwell")]
    public void Rejects_incomplete_or_unrelated_arguments(params string[] args) =>
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(args));
}
