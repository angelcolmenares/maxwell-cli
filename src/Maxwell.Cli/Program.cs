using Maxwell.Agents;
using Maxwell.Cli;
CliOptions options;
try
{
    options = CliOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

// HomeDirectory = the user's home; WorkingDirectory = wherever maxwell-cli was launched from.
var paths = new MaxwellPaths();
var service = new MaxwellSessionService(paths) { AllowAllTools = options.AllowAll };

try
{
    switch (options.Command)
    {
        case CliCommand.Work:
            return await WorkConsole.RunWorkAsync(service, options);

        case CliCommand.Tasks:
            return WorkConsole.ListTasks(service);

        case CliCommand.Libraries:
            return LibrariesConsole.Run(service, options.TrustLibrary);

        default:
            var session = await service.ResolveAsync(new SessionResolutionRequest
            {
                SessionId = options.SessionId,
                AgentName = options.AgentName,
            });

            await ChatConsole.RunAsync(service, session, paths.WorkingRoot);
            return 0;
    }
}
catch (Exception ex)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"maxwell-cli: {ex.Message}");
    Console.ResetColor();
    return 1;
}
