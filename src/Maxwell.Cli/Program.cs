using Maxwell.App;
using Maxwell.Cli;

// Command line, startup, and the work/tasks/libraries commands are shared with maxwell-tui (Maxwell.App);
// this program only brings the console chat.
return await MaxwellHost.RunAsync(
    args,
    toolName: "maxwell-cli",
    description: "Maxwell: local AI agents on a llama.cpp server, with resumable on-disk chat sessions.",
    chat: (service, session, paths, start, _) => start.SingleTurn
        ? ChatConsole.RunSingleTurnAsync(service, session, start.Prompt!)
        : ChatConsole.RunAsync(service, session, paths.WorkingRoot, start.Prompt));
