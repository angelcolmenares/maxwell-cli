namespace Maxwell.Agents;

/// <summary>
/// Maxwell started by one of its own agents - a library or a bash command running
/// <c>maxwell-cli --agent ImageAssistant -t -p "describe @photo.jpg"</c>, say. Every process Maxwell
/// starts (bash, libraries, workflow steps) inherits two variables:
/// <list type="bullet">
///   <item><c>MAXWELL_DEPTH</c>: how many Maxwells up the chain (1 for a child of a top-level one);</item>
///   <item><c>MAXWELL_PARENT_SESSION</c>: the session whose agent started it;</item>
///   <item><c>MAXWELL_CLI</c>: how to start this same Maxwell (see <see cref="CliVariable"/>).</item>
/// </list>
/// A nested Maxwell files its sessions as task sessions (out of <c>/sessions</c>, like `work`'s), linked
/// to the parent session; and only <see cref="MaxNestedDepth"/> level is allowed, so an agent that
/// delegates to another agent that delegates again can't loop forever.
/// </summary>
public sealed record NestedRun(int Depth, string? ParentSessionId)
{
    public const string DepthVariable = "MAXWELL_DEPTH";
    public const string ParentSessionVariable = "MAXWELL_PARENT_SESSION";

    /// <summary>
    /// How a child starts this same Maxwell: the maxwell-cli executable, or its <c>.dll</c> (run it with
    /// <c>dotnet</c>) when there's no executable - e.g. under <c>dotnet run</c> it's the one in bin/.
    /// Unset when this process isn't maxwell-cli and none sits next to it.
    /// </summary>
    public const string CliVariable = "MAXWELL_CLI";

    private const string CliName = "maxwell-cli";

    /// <summary>A top-level Maxwell may start Maxwells; those may not start more.</summary>
    public const int MaxNestedDepth = 1;

    public static readonly NestedRun TopLevel = new(0, null);

    /// <summary>This process's place in the chain, as its parent left it in the environment (read once, at startup).</summary>
    public static NestedRun Current { get; } = FromEnvironment(Environment.GetEnvironmentVariable);

    public bool IsNested => Depth > 0;

    internal static NestedRun FromEnvironment(Func<string, string?> variable)
    {
        var depth = int.TryParse(variable(DepthVariable), out var parsed) && parsed > 0 ? parsed : 0;
        var parent = variable(ParentSessionVariable) is { Length: > 0 } id ? id : null;
        return depth == 0 ? TopLevel : new NestedRun(depth, parent);
    }

    /// <summary>Why this Maxwell won't run agents (null: it may) - nested deeper than <see cref="MaxNestedDepth"/>.</summary>
    public string? Refusal() => Depth > MaxNestedDepth
        ? $"this Maxwell was started by an agent of a Maxwell that was itself started by an agent ({DepthVariable}={Depth}); " +
          $"agents may start Maxwell only {MaxNestedDepth} level deep, so a delegation can't loop. Do the work in the calling agent instead."
        : null;

    /// <summary>Sets what the processes this Maxwell starts will inherit: one level deeper.</summary>
    public void PrepareChildren()
    {
        Environment.SetEnvironmentVariable(DepthVariable, (Depth + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (ResolveCli(Environment.ProcessPath, AppContext.BaseDirectory, File.Exists) is { } cli)
        {
            Environment.SetEnvironmentVariable(CliVariable, cli);
        }
    }

    /// <summary>
    /// What <see cref="CliVariable"/> holds: this process when it is maxwell-cli's executable (installed tool,
    /// published app, bin/ under <c>dotnet run</c>); otherwise the maxwell-cli executable or <c>.dll</c> in
    /// <paramref name="baseDirectory"/> (e.g. started as <c>dotnet maxwell-cli.dll</c>); otherwise null.
    /// </summary>
    internal static string? ResolveCli(string? processPath, string baseDirectory, Func<string, bool> fileExists)
    {
        if (processPath is not null && string.Equals(Path.GetFileNameWithoutExtension(processPath), CliName, StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        var executable = Path.Combine(baseDirectory, OperatingSystem.IsWindows() ? CliName + ".exe" : CliName);
        var dll = Path.Combine(baseDirectory, CliName + ".dll");
        return fileExists(executable) ? executable : fileExists(dll) ? dll : null;
    }

    /// <summary>The session whose tools run next - what a Maxwell they start reports as its parent.</summary>
    public static void SetActiveSession(string sessionId) => Environment.SetEnvironmentVariable(ParentSessionVariable, sessionId);
}
