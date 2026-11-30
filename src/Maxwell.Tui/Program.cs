using Maxwell.App;
using Maxwell.Tui;

// Same command line, startup and work/tasks/libraries commands as maxwell-cli (Maxwell.App);
// only the chat is different: full screen, with Terminal.Gui.
return await MaxwellHost.RunAsync(
    args,
    toolName: "maxwell-tui",
    description: "Maxwell (full-screen preview): local AI agents on a llama.cpp server, with resumable on-disk chat sessions.",
    chat: (service, session, _, cancellationToken) => TuiChat.RunAsync(service, session, cancellationToken));
