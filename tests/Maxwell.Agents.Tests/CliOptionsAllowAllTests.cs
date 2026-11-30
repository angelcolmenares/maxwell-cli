using Maxwell.Cli;

namespace Maxwell.Agents.Tests;

public sealed class CliOptionsAllowAllTests
{
    [Fact]
    public void Allow_all_applies_to_chat_and_work()
    {
        Assert.True(CliOptions.Parse(["--allow-all"]).AllowAll);
        Assert.True(CliOptions.Parse(["work", "--allow-all"]).AllowAll);
        Assert.False(CliOptions.Parse([]).AllowAll);
    }

    [Fact]
    public void Allow_all_is_rejected_where_it_means_nothing() =>
        Assert.Throws<ArgumentException>(() => CliOptions.Parse(["tasks", "--allow-all"]));
}
