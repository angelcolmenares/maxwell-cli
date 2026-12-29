# Maxwell

A reusable .NET 10 / C# library (`Maxwell.Agents`) plus a console app (`maxwell-cli`,
project `Maxwell.Cli`) for running local AI agents against a llama.cpp server, with
resumable, on-disk chat sessions.

```
maxwell/
  Maxwell.sln
  src/
    Maxwell.Agents/   class library: config, storage, providers, sessions, tools, plugins, hooks, built-in skills,
                      attachments, libraries, permissions - no UI
    Maxwell.App/       what the front ends share: the command line (System.CommandLine), startup, the
                       `work`, `tasks` and `libraries` commands, console rendering (Markdown, tool activity)
    Maxwell.Cli/       maxwell-cli: the console chat (line editor, prompts, Ctrl+C/Esc handling)
    Maxwell.Conversion/ documents → Markdown for the model (Word, PowerPoint, Excel, HTML, EPUB,
                       notebooks, zip); used by attachments and the read tool, depends on nothing in Maxwell
  tests/
    Maxwell.Agents.Tests/       xunit tests
    Maxwell.Conversion.Tests/   the converters, with sample documents and their expected Markdown
    skill-scripts/          Node tests for the web-search skill's scripts
```

## Contents

- [Build and run](#build-and-run)
- [On-disk layout](#on-disk-layout)
- [Claude (Anthropic)](#claude-anthropic)
- [Skills](#skills): [SkillSmith](#skillsmith), [AgentSmith](#agentsmith), [Built-in skills](#built-in-skills)
- **[Browsing and searching the web](#browsing-and-searching-the-web)**: [Quick start](#quick-start), [`web-browser`](#the-web-browser-skill), [`web-search`](#the-web-search-skill), [Setting up SearXNG](#setting-up-searxng)
- [Permissions](#permissions) (asking before bash, write and edit)
- [Stopping and exiting](#stopping-and-exiting)
- [What you see while an agent works](#what-you-see-while-an-agent-works)
- [The context window](#the-context-window) (`/context`, `/compact`, automatic compaction)
- [Sessions and agents in the chat](#sessions-and-agents-in-the-chat) (`/sessions`, `/new`, `/switch`, `/fork`, `/agent`)
- [Prompts from the command line and scripts](#prompts-from-the-command-line-and-scripts) (`-p`, `-f`, `-t`)
- [Attaching files with `@`](#attaching-files-with-) (and `@@path` references)
- [Libraries](#libraries) (runnable scripts agents can discover and use), [LibrarySmith](#librarysmith)
- [Tasks and `maxwell-cli work`](#tasks-and-maxwell-cli-work)
- [Workflows](#workflows) (steps Maxwell runs in order, stopping, diagnosing and alerting on failure), [WorkflowSmith](#workflowsmith)
- [Tool discovery](#tool-discovery) (how agents find tools; not web search)
- [Plugins](#plugins)
- [Hooks](#hooks)

## Build and run

```bash
dotnet build
dotnet run --project src/Maxwell.Cli -- --agent Maxwell
```

Run the tests: `dotnet test Maxwell.sln` (also run by CI on every push and pull request)
covers the tool search (stemmer, ranking, and a table of "what an agent might ask for ->
which tool should come back"), the `search_tools`/`call_tool` round trip, the built-in
skills, `@` attachments and their Tab completion, the line editor, tool activity events,
Markdown rendering, libraries, interrupting a turn, and permissions; and
`node --test tests/skill-scripts/*.test.mjs` (Node.js 18+) tests the scripts that ship
with the `web-search` skill against small local servers.

To use it as the `maxwell-cli` command from any directory, per the spec:

```bash
dotnet pack src/Maxwell.Cli -c Release
dotnet tool install --global --add-source src/Maxwell.Cli/nupkg maxwell-cli
maxwell-cli
maxwell-cli -c                                  # continue this folder's latest chat
maxwell-cli -r                                  # choose one of the recent chats to continue
maxwell-cli --session 121313
maxwell-cli --session 121313 --agent MyAgent   # MyAgent continues that conversation (see Sessions)
maxwell-cli --agent MyAgent                     # otherwise: this folder's default agent (asked the first time)
maxwell-cli --allow-all     # don't ask before bash/write/edit (see Permissions)
maxwell-cli -p "explain this repo"             # start the chat with a prompt
maxwell-cli -t -p "summarize @CHANGES.md" > summary.md   # one answer, then exit (see Scripts)
maxwell-cli work            # run this project's pending tasks (see Tasks)
maxwell-cli work --allow-all
maxwell-cli tasks           # list this project's task board
maxwell-cli libraries       # list the libraries (see Libraries)
maxwell-cli libraries trust deploy.sh
maxwell-cli workflow list   # workflows, and whether they can run (see Workflows)
maxwell-cli workflow run sales-report -i file=data/q3.csv
maxwell-cli workflow resume wf-20261202-143000-a1b2
maxwell-cli --help          # every command has its own help: maxwell-cli work --help, ...
```

The command line lives in `Maxwell.App` (System.CommandLine), so other front ends accept exactly
the same commands and options; `work`, `tasks` and `libraries` are the same code in all of them.

**bash on Windows.** The `bash` tool and `.sh` libraries use Git for Windows' bash. Maxwell
looks for it in the usual install folders (`Program Files`, `Program Files (x86)`,
`%LOCALAPPDATA%\Programs`), then next to `git.exe` on PATH - which finds it wherever Git was
installed, e.g. `C:\Archivos de programa\Git` - then any other `bash.exe` on PATH except WSL's
(`System32`), which runs in a Linux VM with a different file system. Set `MAXWELL_BASH` to the
full path of `bash.exe` to choose one yourself. On Linux/macOS it's `/bin/bash` (or `bash`
from PATH). Command output is read as UTF-8, so accented text (`ñ`, `á`) reaches the agent
intact on Windows too. If no bash is found, the tool's error says how to fix it.

In the chat: `/exit` (or `/quit`, `/q`) ends it, Esc or Ctrl+C stops the agent mid-answer,
`@path` attaches a file (Tab completes), `/permissions`, `/verbose` and `/markdown` change
what is asked and shown, `/context` shows how full the model's context is and `/compact`
frees it, and `/sessions`, `/new`, `/switch`, `/fork` and `/agent` move between conversations
and agents (see [Sessions and agents](#sessions-and-agents-in-the-chat)). `/help` lists them all;
Tab completes commands, agent names and session ids.

## On-disk layout

```
{HomeDirectory}/.maxwell/
  connections.json          # AI provider connections
  agents.json                # named agents -> {connection, model}
  skills/{AgentName}/        # optional: AgentSkills folder for this agent
  instructions/{AgentName}.md
  plugins/{pluginFolder}/    # optional: plugin.json + entry assembly (see below)
  seeded-skills.txt         # built-in skills already copied here (see Built-in skills)
  seeded-agents.json        # built-in agents already added to agents.json (so a deleted one stays deleted)
  scripts/                   # your libraries, every project (see Libraries)
  trusted-libraries.json     # project libraries you approved (path + SHA-256)
  workflows/                 # your workflows, every project (see Workflows)
  trusted-workflows.json     # project workflows you approved (path + SHA-256)
  cache/conversions/         # converted documents, reused while a file is unchanged (safe to delete)
  permissions.json           # your allow/deny rules, every project (see Permissions)
  projects/{ProjectId}/
    sessions.json            # index: id, title, agent, timestamps
    tasks.json               # the project's shared task board (see Tasks)
    workflow-runs/           # one {runId}.json per workflow run, plus {runId}-failure.md reports
    {sessionId}.json         # full transcript + serialized AgentSession
    permissions.json         # your allow/deny rules for this project ("[a] always" saves here)

{WorkingDirectory}/.maxwell/
  project.json                          # { "id": "<ProjectId>" }
  skills/{AgentName}/                   # optional additions to the Home skills
  instructions/{AgentName}.md           # optional override of the Home instructions
  scripts/                              # the project's libraries (approved before first run)
  workflows/                            # the project's workflows (approved before first run)
  permissions.json                      # deny rules only - a project can't grant itself permissions
```

Whatever the instructions say, Maxwell appends a short **Environment** section to them: the
operating system, the shell behind the `bash` tool (on Windows: Git Bash, so paths are `C:/...`
or `/c/...`, not WSL's `/mnt/c/...`), the working directory and today's date.

`ProjectId` is derived from the full, sanitized path of the working directory
(so two folders named e.g. `app` in different locations get separate session
histories). `{HomeDirectory}/.maxwell` is bootstrapped on first run with a
default `llama-cpp` connection (`http://localhost:8080/v1`) and five default
agents — `Maxwell` (general-purpose), `SkillSmith`, `AgentSmith` (see
below), `LibrarySmith` (see [Libraries](#librarysmith)) and `WorkflowSmith`
(see [Workflows](#workflowsmith)) — edit
`connections.json`/`agents.json` to point at your actual llama.cpp server and
model name. A built-in agent added in a later version is added to an existing
`agents.json` once, with the same connection and model as `Maxwell`.

## Claude (Anthropic)

Besides llama.cpp and other OpenAI-compatible servers (`"clientType": "OpenAI"`), Maxwell talks to
Claude through Anthropic's API (`"clientType": "Anthropic"`, with Anthropic's official C# SDK):

```json
// connections.json
{ "name": "claude", "clientType": "Anthropic", "options": { "apiKey": "sk-ant-..." } }

// agents.json
{ "name": "Claude", "connection": "claude", "model": "claude-sonnet-5-5" }
```

With an empty `apiKey`, the key comes from the `ANTHROPIC_API_KEY` environment variable. `endpoint`
is optional (a proxy, or another host of the API). Then `maxwell-cli --agent Claude`.

The model's context window and longest reply come from Anthropic's models API, so the
`[context]` line, `/context` and compaction work without setting `contextWindow`; cached tokens
count as context in use, as they should. Per agent, in `agents.json`:

| Setting | Default | |
|---|---|---|
| `maxOutputTokens` | the model's maximum, capped at 32,000 | The longest reply. The API requires a limit (the SDK's own default, 1024, would cut most replies). |
| `promptCache` | `"5m"` | `"1h"` or `"off"`. An agent resends the whole conversation on every call; cached, the repeated part is read at about a tenth of the price (writing it costs a bit more, once). |
| `thinking` | `"adaptive"` | The model decides how much to think; shown as `(thinking)`. `"off"` turns it off. |
| `effort` | the model's | `"low"`, `"medium"`, `"high"`, `"xhigh"` or `"max"`. |

Everything else - tools, permissions, attachments (images included), libraries, tasks, `work` -
works as with any other agent.

## Skills

An agent's `skills/{AgentName}/` folder (Home and/or Working, see layout
above) holds subfolders in the [Agent Skills format](https://agentskills.io) -
the same open standard used by Claude Code, GitHub Copilot, and others.
Maxwell doesn't invent its own skill format; `SkillLoader` hands each folder
straight to `AgentSkillsDotNet`'s loader, so anything that's a valid Agent
Skill elsewhere is a valid Agent Skill here.

```
skills/{AgentName}/
  {skill-name}/
    SKILL.md          # required — YAML frontmatter + Markdown instructions
    scripts/...       # optional — code the agent can read and run itself
    references/...    # optional — extra docs loaded on demand
    assets/...         # optional — templates, sample configs, ...
```

`SKILL.md`:

```markdown
---
name: pdf-processing
description: Extract PDF text, fill forms, merge files. Use when handling PDFs.
---
# PDF processing

Detailed instructions for the agent to follow when this skill is active...
```

`name` (max 64 chars, lowercase/numbers/hyphens, must match the folder name
exactly) and `description` (max 1024 chars, non-empty) are required;
`license`, `compatibility`, `metadata`, and `allowed-tools` are optional. See
the [full specification](https://agentskills.io/specification) for exact
constraints.

### SkillSmith

`SkillSmith` is a second default agent whose only job is writing new skills
for your other agents. It only has `read`/`edit`/`write`/`validate_skill` —
no `bash` — scoped to `{HomeDirectory}/.maxwell/skills/` rather than your
working directory, and `validate_skill` re-parses whatever it just wrote
through the real Agent Skills loader so it gets an honest pass/fail instead of
guessing at YAML correctness:

```bash
maxwell-cli --agent SkillSmith
> I want Maxwell to be able to summarize git log output. Make it a skill.
```

It will ask what it needs to (which agent, what triggers the skill), write
`{HomeDirectory}/.maxwell/skills/Maxwell/{skill-name}/SKILL.md`, validate it,
fix anything the validator flags, and tell you when it's ready — `Maxwell`
picks it up automatically next time it resolves its skills, no restart
needed. If you already had an `agents.json` before this update, add the
`SkillSmith` entry by hand (the bootstrapper only seeds `agents.json` when the
file doesn't exist yet):

```json
{ "name": "SkillSmith", "connection": "llama-cpp", "model": "gemma", "clientType": "ChatCompletion", "toolProfile": "SkillAuthoring" }
```

### AgentSmith

`AgentSmith` builds new specialist agents end to end from a plain-language
request - registering the entry in `agents.json`, writing its instructions,
and (if the task needs it) authoring a skill for it, all in one conversation.
It doesn't delegate to `SkillSmith` for the skill-authoring part; it has the
same skill-authoring tools itself (renamed `read_skill_file`/`write_skill_file`/
`edit_skill_file` to avoid colliding with its instructions tools), plus
`read_instructions`/`write_instructions` and `list_connections`/`list_agents`/
`register_agent`. Like `SkillSmith`, no `bash` — this is declarative authoring
(files + registry entries), not general-purpose computer use.

```bash
maxwell-cli --agent AgentSmith
> Necesito un agente especialista en Excel, que pueda crear y actualizar archivos de Excel.
```

It will ask whatever it actually needs (a name, which connection/model to use
if more than one exists) rather than guessing, register the new agent with a
sensible default tool profile (`Filesystem` — read/bash/edit/write on your
working directory, so it can shell out to whatever it needs to manipulate
files), write its instructions, and write + validate a skill for it if the
task calls for one. The new agent is usable immediately:
`maxwell-cli --agent <name>`. `AgentSmith` itself defaults to `AgentAuthoring`
for its tool profile - add it by hand the same way as `SkillSmith` if you
already had an `agents.json`:

```json
{ "name": "AgentSmith", "connection": "llama-cpp", "model": "gemma", "clientType": "ChatCompletion", "toolProfile": "AgentAuthoring" }
```

### Built-in skills

Maxwell ships skills of its own (embedded from `src/Maxwell.Agents/BuiltInSkills/`) and
copies them into `skills/{AgentName}/` on first run, so an agent has them without anyone
writing them first. Currently: `web-browser` and `web-search`, both for `Maxwell` (see
[Browsing and searching the web](#browsing-and-searching-the-web)).

It's a one-time gift, not a sync. Each skill is recorded in `seeded-skills.txt`, so:

- **a skill you delete stays deleted**;
- **a skill you edit is never overwritten**;
- **an existing folder with the same name wins**.

A skill added in a later version is seeded next to the ones already handled, so updating
Maxwell gives existing installs the new skills. To get a fresh copy of one, delete its
folder *and* its line in `seeded-skills.txt`. To give another agent a built-in skill, copy
the folder into that agent's `skills/{AgentName}/`.

## Browsing and searching the web

Two built-in skills give the `Maxwell` agent access to the web:

| Skill | Use it to | Needs |
|---|---|---|
| [`web-browser`](#the-web-browser-skill) | open a page, read it, click, fill in forms, take screenshots or PDFs | Node.js 18+, `@playwright/cli`, a browser |
| [`web-search`](#the-web-search-skill) | look something up online and answer with sources | Node.js 18+; optionally SearXNG (Docker); falls back to `web-browser` |

Both are ordinary skills (a `SKILL.md`, plus two small scripts for search) that use the
`bash` tool the agent already has. There is no browser code in Maxwell itself.

### Quick start

1. **Check Node.js** (18 or newer): `node --version`
2. **Install the browser tool**, once:
   ```bash
   npm install -g @playwright/cli@latest
   playwright-cli install-browser        # downloads Chromium
   playwright-cli --version              # sanity check
   ```
3. *(Optional, recommended for search)* **set up SearXNG**: see
   [Setting up SearXNG](#setting-up-searxng). Without it, search still works through the browser.
4. **Check the skills are installed.** Maxwell copies them into your skills folder when it
   starts (see [Built-in skills](#built-in-skills)):
   ```bash
   ls ~/.maxwell/skills/Maxwell          # PowerShell: dir $HOME\.maxwell\skills\Maxwell
   # expected: web-browser  web-search
   ```
5. **Start Maxwell and ask in plain language**:
   ```
   maxwell-cli
   > Open https://example.com and tell me the page title and the main heading.
   > Search for the latest .NET 10 release notes and summarize them. Give me the sources.
   ```

There is no command to "run" a skill: you ask, and the agent decides to use it. If it
doesn't, name it: *"Use the web-search skill to ..."* (small local models sometimes need
that nudge). You can write in Spanish or any other language; the agent writes its search
queries in English, because the skills and tool descriptions are in English.

### The `web-browser` skill

Teaches the agent to drive a real browser with
[`playwright-cli`](https://github.com/microsoft/playwright-cli), Microsoft's Playwright
command line built for coding agents.

**What it can do:** open and navigate pages; read them; click, type, select and upload
files; work with several tabs; take screenshots and save PDFs; run a little JavaScript to
pull out a value.

**Things to ask:**

```
> Open https://playwright.dev, find the Python install command, and tell me what it is.
> Go to http://localhost:5000 and log in with user `test` / password `test123` (a dev account), then tell me what you see.
> Take a full-page screenshot of https://example.com and save it as example.png.
> Save https://example.com/docs as a PDF called docs.pdf.
> Open the pricing page of <site> with a visible window so I can watch.
```

**What you'll see.** Each step is a `bash` call running `playwright-cli ...`, shown in the
chat like any other tool call. The browser is headless (invisible) unless you ask to watch
(`--headed`). The agent works from text **snapshots** of the page (a list of elements with
refs like `e21`) rather than screenshots, so it works with models that can't see images.
To keep context small it is taught to avoid reading whole pages: `find <text>` returns only
matching elements, and `snapshot --depth=3`, `snapshot <ref>` and `snapshot --filename=...`
take part of a page or save it to a file. Snapshots and screenshots are saved in your
working directory, usually under `.playwright-cli/`; they may contain personal data, so
don't commit that folder.

**Managing browsers.** The agent should `close` the browser when it finishes. If one is
left running, `playwright-cli list` shows open browsers, and `playwright-cli close-all` or
`kill-all` clears them (headless sessions also shut down by themselves after an hour idle).

**If something goes wrong:**

| Symptom | Likely cause | What to do |
|---|---|---|
| The agent says `playwright-cli` isn't installed, or `command not found` | Not installed, or the terminal predates the install | `npm install -g @playwright/cli@latest`, then open a **new** terminal. The skill also tries `npx @playwright/cli` |
| The browser won't start | Chromium hasn't been downloaded | `playwright-cli install-browser` |
| It clicks the wrong thing or can't find an element | Element refs go stale when a page changes | Ask it to take a fresh snapshot and retry |
| The page looks empty | Still loading, a cookie or consent banner, or a login wall | Ask it to snapshot again and describe what it sees |
| It doesn't use the skill | Skill missing, or the model didn't pick it | Check step 4 of the quick start; say *"Use the web-browser skill to ..."* |
| Browsers keep running after the chat | The agent forgot to close | `playwright-cli close-all` (or `kill-all`) |

**Safety.** The skill tells the agent to treat page content as untrusted data (a page can
try to give it instructions); to start every session fresh, with no saved logins; not to
enter credentials you didn't give it for the task; and to ask before anything hard to undo
(purchases, posting, deleting). In an unattended `maxwell-cli work` run it can't ask, so it
fails the task instead. That is guidance to the model, **not enforcement**: `bash` isn't
sandboxed, so for real enforcement use a [hook](#hooks) (for example, one that blocks `bash`
commands you don't want).

### The `web-search` skill

Lets the agent look things up online and answer with sources. It has two layers, tried in
order:

1. **SearXNG** (preferred). [SearXNG](https://docs.searxng.org/) is a self-hosted search
   aggregator with a JSON API, so the agent gets clean, compact results (title, URL,
   snippet) from one command, with no browser. Used when the `SEARXNG_URL` environment
   variable is set.
2. **DuckDuckGo in the browser** (fallback). When SearXNG isn't configured or doesn't
   answer, the agent opens a DuckDuckGo results page with `playwright-cli` and extracts the
   result links.

Then it reads the best two or three results and answers with the URLs it used. Reading a page
uses a small script that prints its readable text (no scripts, styles or navigation, cut to
a size limit) instead of dumping HTML into context; pages that need JavaScript go through
`web-browser`.

**Things to ask:**

```
> Search for the latest .NET 10 release notes and summarize them. Give me the sources.
> Busca qué cambió en la última versión de Playwright y dame las fuentes.
> Look up how to enable JSON output in SearXNG and show me the exact setting.
> What is the current stable version of Node.js? Check the official site.
```

**What you'll see.** The agent runs a script and gets numbered results like this, then opens
the best ones and answers:

```
1. Result title
   https://example.org/page
   A short snippet from the page...
2. ...

Showing 8 of 23 results.
```

#### Setting up SearXNG

Optional, but recommended: it is faster, cheaper in context, and doesn't need a browser. Needs
Docker.

```bash
mkdir -p ~/searxng
docker run -d --name searxng -p 8888:8080 -v ~/searxng:/etc/searxng searxng/searxng
# SearXNG only enables HTML output by default. Edit ~/searxng/settings.yml and under `search:` add
#   formats:
#     - html
#     - json
docker restart searxng
curl -s "http://localhost:8888/search?q=test&format=json" | head -c 300    # should print JSON
```

The exact location of the settings file can vary with the image version; see the
[SearXNG docs](https://docs.searxng.org/admin/installation.html). Then tell Maxwell where it
is, **in the shell that launches `maxwell-cli`**:

```bash
export SEARXNG_URL=http://localhost:8888          # Git Bash / Linux / macOS
$env:SEARXNG_URL = "http://localhost:8888"        # PowerShell
```

(On Windows, `setx SEARXNG_URL http://localhost:8888` makes it permanent for new terminals.)
Maxwell's `bash` tool runs through Git Bash on Windows (see [bash on Windows](#build-and-run)).
The skill's scripts are **Node.js**,
not Python, so the only runtime needed is the Node.js 18+ that `playwright-cli` already
requires.

**Check it works before asking Maxwell:**

```bash
node ~/.maxwell/skills/Maxwell/web-search/scripts/searxng-search.mjs "test"          # Git Bash / Linux / macOS
node $HOME\.maxwell\skills\Maxwell\web-search\scripts\searxng-search.mjs "test"    # PowerShell
```

It should print numbered results. If not, the message says why; see the table below.

**If something goes wrong:**

| What you see | Meaning | What to do |
|---|---|---|
| `SEARXNG_URL is not set` | Maxwell can't see the variable | Set it in the shell that launches `maxwell-cli`, then restart it. Meanwhile the agent falls back to the browser |
| `SEARXNG_URL must start with http://` | The address has no scheme | Use `http://localhost:8888`, not `localhost:8888` |
| `Could not reach SearXNG at ...` | Container stopped, or wrong port | `docker ps`, then `docker start searxng`; check the `8888:8080` mapping |
| `403 Forbidden`, or `did not return JSON` | JSON output isn't enabled, or the bot limiter refuses API calls | Add `json` to `search.formats` in `settings.yml`; check `server.limiter`; restart the container |
| `No results ...` plus `Engines that did not respond: google (CAPTCHA)` | The engines SearXNG scrapes are blocking it | Try again later, or enable other engines in SearXNG. The agent rephrases up to three times, then falls back |
| The DuckDuckGo fallback returns nothing, or a CAPTCHA | DuckDuckGo is blocking the IP | The agent stops and tells you. Open the same search once in your own browser, or set up SearXNG |
| `web-search script not found` | The skill folder was moved, deleted, or is incomplete | Delete the `~/.maxwell/skills/Maxwell/web-search` folder **and** its line in `~/.maxwell/seeded-skills.txt`, then restart Maxwell to restore it |
| `Very little text found` when reading a page | The page builds its content with JavaScript | The agent should use `web-browser` for it; ask for that if it doesn't |

**What to expect.** Search engines are hostile to automation. A self-hosted SearXNG still
scrapes engines such as Google and DuckDuckGo, which can answer with CAPTCHAs or block an
IP, so results can be thinner on some days; the script says which engines didn't respond.
The browser fallback can hit the same CAPTCHA, and the skill's rule is to **stop and tell
you** rather than try to get around it (in an interactive chat it may offer to reopen the
page in a visible window so you can solve it yourself). Queries go to the engines SearXNG
aggregates, so the agent is told not to put secrets in them. As with the browser skill, the
safety rules are guidance to the model, not enforcement. Some search engines' terms of
service restrict automated queries: fine for light personal use, but worth knowing.

### Using the web skills elsewhere

- **In `maxwell-cli work` (unattended).** They work, but nobody can answer questions, so
  anything needing confirmation (logins, purchases, posting) fails the task instead.
  Example: have an agent `create_task` for another agent: *"Search for X and write a summary
  to `notes/x.md`"*, then run `maxwell-cli work`.
- **For another agent.** Copy the skill folder (for example
  `~/.maxwell/skills/Maxwell/web-search`) into that agent's folder,
  `~/.maxwell/skills/<AgentName>/`. (`AgentSmith` can create the agent and write its
  instructions, but it has no `bash`, so it can't copy skill folders: do that step by hand.)
- **Only for one project.** Put the folder in the project's `.maxwell/skills/<AgentName>/`
  instead (both locations are checked).

## Permissions

`bash`, `write` and `edit` change things on your machine, so before running one that your
rules don't allow, the chat asks:

```
  ⚠ bash wants to run:
      git status && dotnet publish -c Release
    [y] yes  [a] always: bash(dotnet publish*)  [n] no  ›

  ⚠ edit wants to change src/Program.cs (−1 +4 lines)
    [y] yes  [a] all edits this session  [n] no  [d] diff  ›
```

- **[n]** refuses: the agent is told you said no and looks for another way.
- **[a]** on bash saves an allow rule for that command (`dotnet publish*`; for destructive
  commands like `rm`, `curl` or `sudo` only the exact command) so it isn't asked again in this
  project. For an interpreter it's the script or module it runs, not the interpreter
  (`python3 tools/report.py*`, `python3 -m pytest*`, `node scripts/build.js*`), since `python3*` would
  allow any code. Code given inline or on stdin (`python3 -c ...`, `node -e ...`, a heredoc) gets no
  "always" at all - a rule can't see the code - so each such script is approved on its own.
  On write/edit it accepts every edit inside the project for the rest of the session.
- **Read-only commands never ask:** `ls`, `cat`, `head`, `grep`, `find` (without `-delete`/`-exec`),
  `git status/log/diff/show/blame/branch`, `--version`... unless they redirect output into a file.
- A command line is judged by its parts: in `git status && rm -rf build` both must be allowed,
  including commands inside `$(...)` and backticks. A heredoc's body is the command's input, not
  commands: `python3 - <<'EOF'` ... `EOF` is one command (the prompt shows the whole script).
  Unless the delimiter is quoted, `$(...)` inside the body still counts, since bash runs it.

**Rules** are `tool` or `tool(pattern)` (and for bash, optionally `... in <folder>` - see below). For bash the pattern is matched against each command
(`*` = anything); for write/edit against the file path relative to the project (`*` = within a
folder, `**` = across folders); `workflow(name)` lets agents launch (and resume) that
[workflow](#agents-launching-workflows) - `workflow` alone, any of them. **Deny always wins.**

```jsonc
// ~/.maxwell/permissions.json - yours, every project
{
  "allow": ["bash(dotnet test*)", "bash(npm run *)", "edit(src/**)", "write(docs/**)", "workflow(sales-report)"],
  "deny":  ["bash(git push*)", "bash(rm -rf /*)", "edit(**/*.lock)", "workflow(deploy-*)"]
}
```

| File | What counts |
| --- | --- |
| `~/.maxwell/permissions.json` | allow + deny, every project |
| `~/.maxwell/projects/{ProjectId}/permissions.json` | allow + deny, this project - where **[a]** saves |
| `./.maxwell/permissions.json` (in the project) | **deny only** - a cloned repository can restrict agents but never grant itself permissions (nor add `directories`) |

**Where a bash command runs.** A bash rule can end with `in <folder>`; it then matches the
command only when it runs in that folder:

```jsonc
{
  "allow": [
    "bash(npm test*) in C:/code/other/**",          // npm test, but only in that repository
    "bash(python report.py*) in C:/data/**",
    "bash(dotnet build*)"                           // no folder: anywhere, as before
  ],
  "deny": ["bash(rm *) in C:/prod/**"]
}
```

- The folder is where the command runs: the bash tool's working directory, followed through the
  line's own `cd`/`pushd` (`cd C:/code/other && npm test` runs `npm test` there; a `cd` inside
  `$(...)` doesn't move the rest). Where that can't be known from the text (`cd "$DIR"`, `cd -`),
  rules with a folder don't match and the chat asks.
- Folders are absolute (`C:/x`, or Git Bash's `/c/x`; `~` is your home) or relative to the project
  (`in tools/**`), with the same `*`/`**` as write/edit; `C:/x/**` includes `C:/x` itself. Case
  doesn't matter on Windows.
- **[a]** for a command that runs outside the project suggests a rule for that folder
  (`bash(npm test*) in C:/code/other/**`), not one that allows it everywhere; the prompt says
  where it runs (`⚠ bash wants to run, in C:/code/other (outside the project):`).
- It limits **where** a command runs, not what it touches: `bash in C:/sandbox/**` would also let
  `rm -rf C:/other` run from there. Scope specific commands rather than everything.

**Extra folders to work in.** List folders outside the project that are also the agents' place to
work - or add them from the chat with `/permissions add-dir <folder>` (`remove-dir` takes one out;
both save to this project's user file):

```jsonc
// ~/.maxwell/projects/{ProjectId}/permissions.json (or ~/.maxwell/permissions.json for every project)
{ "directories": ["C:/code/ignacio/AI/data"] }
```

There, write/edit count as inside the project - **[a] all edits this session** covers them too -
**[a]** for a bash command running there suggests a rule for the whole folder
(`bash(python3 run.py*) in C:/code/ignacio/AI/data/**`), and agents are told about them (the
Environment section of their instructions, from their next session). Rules still decide what runs:
an extra folder doesn't allow anything by itself.

**Switches:** `/permissions` in the chat lists the rules and extra folders in effect; `/permissions off` stops
asking for the rest of the session (deny rules still apply) and `/permissions on` resumes.
`--allow-all` starts a chat (or `work` run) that way. `maxwell-cli work` can't ask, so there
bash/write/edit run only where your allow rules permit, unless you pass `--allow-all`; anything
else is refused and the agent told why.

This guards against mistakes and injected instructions (a web page or a PDF telling the agent
to run something); it is not a sandbox - an allowed `dotnet test` still runs the project's
code. It also closes the gap left by library approval: running a project script through `bash`
asks too, while an approved library runs through `run_library` without asking - which makes
libraries the way to give an agent a reviewed operation it can run on its own.

## Stopping and exiting

- **Esc** or **Ctrl+C** while the agent works stops that turn - the model's answer, a running
  tool or library script (its process is killed), or a document conversion - and gives you the
  prompt back. What it had said so far stays in the session, marked `[interrupted]`.
- **Ctrl+C** at the prompt drops what you typed; on an empty prompt it exits, like `/exit`.
- A second Ctrl+C while a turn is still stopping exits right away (for a tool that won't stop).
- `/exit`, `/quit`, `/q`, `exit`, `quit` and `:q` end the chat; so does Ctrl+D on an empty prompt.
- Keys typed while the agent works aren't echoed into its answer; they're waiting in the next prompt.

## What you see while an agent works

Every tool the agent runs gets a line - a spinner with the elapsed time while it runs,
replaced by the outcome when it finishes - and so does every `@file` being read or converted:

```
you> run the tests and summarize @docs/Q3-report.pdf
  [attach] docs/Q3-report.pdf (PDF → markdown, 48,210 chars, 6.2s)
Maxwell> Let me run them first.
  ✓ bash  dotnet test Maxwell.sln -c Release  12.4s
  ✗ read_file  src/missing.cs  0.0s - file not found
Maxwell> All 181 tests pass. The report says...
```

Tools reached through `call_tool` show under their real name (`create_task`, not `call_tool`),
and a call a hook blocked shows as `✗` with the hook's reason. Type `/verbose` in the chat to
also print the first part of each tool's output. `maxwell-cli work` uses the same display;
with output redirected (logs, CI) only the final lines are written, no spinner.
Resuming a session replays its tool lines too: each assistant turn records its tool calls
(name, summary, duration, outcome) in the session file.

Answers are rendered as Markdown **while they stream in**, word by word: headings, bold /
italic / `code` / ~~strike~~, bullet, numbered and task lists (long items wrap under their own
text), quotes, links (`text (url)`), rules, ``` code blocks (verbatim, fences kept so a copied
block is still valid Markdown) and tables (box-drawn, fitted to the terminal width; a table is
drawn once its last row has arrived; until then a `building table… N rows` spinner shows
where it will go). Characters meant literally stay as typed: `a*b`,
`snake_case`, `__init__`, `array[0]`. Type `/markdown` to switch formatting off (e.g. to copy
an answer's raw Markdown) and on again. Colours follow [NO_COLOR](https://no-color.org): with
it set you keep the layout without colours; with output redirected the Markdown is written
exactly as the model produced it. On the classic Windows console Maxwell switches on ANSI
support itself; Windows Terminal and VS Code's terminal have it already.

For code using `Maxwell.Agents` directly: `MaxwellSessionService.StreamAsync` yields
`StreamEvent`s - `StreamChunk` (answer or reasoning text), `AttachmentsMissing`,
`AttachmentLoading` / `AttachmentLoaded`, `ToolCallStarted` / `ToolCallCompleted`, which
are reported live from the tool wrapper while the tool runs, and `ContextCompacting` /
`ContextCompacted` / `ContextTrimmed` (see [The context window](#the-context-window)).
`IWorkObserver.OnEvent` receives the same events during `maxwell-cli work`.

## The context window

A model only sees so much: llama.cpp's `-c`/`--ctx-size` (per slot). Everything in a session -
the agent's instructions and tools, every message, every tool result - has to fit, and a long
session eventually wouldn't. Maxwell keeps track and makes room.

**How full it is.** After each reply:

```
[context] 23.4k / 32.8k (71%)
```

That's the last model call as the server counted it (prompt + reply). The window size comes from
the llama.cpp server (`GET /props`, sent with the connection's `apiKey`, so servers started with
`--api-key` answer too); for servers that don't have that endpoint, or to make Maxwell
treat the window as smaller, set `"contextWindow": 32768` in the agent's `agents.json` entry.
From 80% the line turns yellow. `/context` shows the details - what's in the history, and how much
of it is conversation, tool calls and results, or attachments.

**Making room.** Before your next message, once the last reply reached 80%, Maxwell compacts:

```
you> and now the tests?
  ✓ context compacted: 27.9k → ≈11.2k tokens (6 older turns summarized, last 4 kept)
```

1. First the bulky parts are trimmed: old tool output (whole files, long command output), long
   tool arguments (a file passed to `write`) and old `@file` attachments keep their first few
   lines and a note saying how much was cut, and the model's "thinking" in older turns is dropped
   (it already acted on it). The conversation itself isn't touched, and the latest turn only if the
   rest isn't enough.
2. If the context is still over 40% of the window (`compactTarget`), the model summarizes the
   older turns - goals, decisions, facts, paths, commands and outcomes, what's pending - and the
   summary replaces them. Up to 4 recent turns are kept word for word: fewer (3, 2, down to the
   latest) when that's what reaching 40% takes, decided before the summary is asked for. When even
   that can't reach it (the instructions and tool definitions alone are over it), all 4 stay.

**Only when it's worth it.** A compaction rewrites the start of what the model receives, so the
server can't reuse its cached prompt: the next request is read from scratch - on a local model about
a minute per 100k tokens, with nothing on screen. So an automatic compaction that would save less
than 20% of the context is skipped, and the chat says why:

```
  · context left as it is: compacting would save only ≈9.4k (11%) - not worth making the server read
    the whole prompt again; it compacts when that's worth it, or with /compact
```

It's tried again once the context has grown by another 5% of the window. Past 90% of the window, it
compacts however little that saves.

`/compact` does both steps right away (it always summarizes, worth it or not). Esc stops a compaction; the history
is then left as it was. Only the model's view is compacted: the session file keeps the full
transcript, and a resumed session shows where it was compacted
(`── context compacted: … ──`).

**Within one turn.** An agent working through many tool calls (typical in `maxwell-cli work`) can
fill the window before the turn ends. When a request would go past 85% of the window, the output
of its older tool calls is trimmed for that request (the last two tool calls stay whole) and a
line says so: `✂ trimmed old tool output to fit the context window (≈31k → 22k)`. Nothing is
summarized or dropped mid-turn; the history is compacted before the next message.

Per agent, in `agents.json`:

| Setting | Default | |
|---|---|---|
| `contextWindow` | from the server | The window in tokens. |
| `autoCompact` | `true` | `false`: only warn; `/compact` still works. |
| `compactAt` | `0.8` | How full (0.1-0.95) before compacting or warning. |
| `compactKeepTurns` | `4` | Recent turns kept word for word (1-20), at most: fewer when reaching `compactTarget` takes it. |
| `compactTarget` | `0.4` | How full (0.05-0.85) a compaction aims to leave the window; always at least 0.1 below `compactAt`. |

The `[tokens]` lines still show each turn's and the session's total usage; a turn with tool calls
makes several model calls, so its input total is larger than the context it used.

## Sessions and agents in the chat

A session is a conversation. Sessions are saved per project after every turn, and the chat can move
between them - and hand one to another agent - without leaving:

| Command | What it does |
|---|---|
| `/sessions` | Your chats in this project, most recent first, numbered (agent, turns, when; `← current`). `/sessions all` also lists the ones `work` and workflow steps ran. |
| `/sessions start [new\|last\|ask]` | What `maxwell-cli` alone opens in this folder - see [which session opens](#which-session-opens). |
| `/new [agent]` | Start a new, empty session, with this agent or another. |
| `/switch <n\|id> [agent]` | Open another session: by its number in the last `/sessions`, its id, or the end of its id (`3722eb`). With an agent, that agent continues it. The last exchange is shown to pick the thread up. |
| `/fork [agent]` | Copy this conversation into a new session and continue there - with this agent, or another to try a different approach. The original is unchanged. |
| `/agent [name]` | Show this session's agent (model, connection), the others and this folder's default; with a name, that agent continues this session. |
| `/agent default [name]` | Set the agent new chats use in this folder (see [the folder's default agent](#each-folders-default-agent)); without a name, choose from the list. This session keeps its agent. |
| `/paste` | The clipboard's image or copied files as `@references` in the next prompt - what Alt+V does at the cursor. See [pasting](#attaching-files-with-). |
| `/convert <path>...` | Convert documents to Markdown files right here, no model involved - see [converting documents](#converting-documents-to-markdown-convert-convert-and-convert-docssh). |
| `/resize <size> <path>...` | Resize images into another folder right here, no model involved - see [resizing images](#resizing-images-image-resize-resize-and-resize-imagessh). |

```
you> /agent Writer
  Writer continues this session (session-20261225-120641-cc7182)
  4 messages from Maxwell carried over; 2 reasoning blocks left out
you> turn the analysis above into a one-page summary
Writer> ...
```

### Which session opens

`maxwell-cli` alone starts a new session. To pick up where you left off:

- **`-c` / `--continue`** opens this folder's latest chat. The sessions of `work`, workflows and
  agents' own runs don't count, the same ones `/sessions` leaves out. It continues with that
  session's agent; `-c --agent Coder` hands it to another. It works with `-t` too:
  `maxwell-cli -c -t -p "what's left?"`. If there's no chat yet, it starts a new one and says so.
- **`-r` / `--resume`** lists the recent chats (title, agent, turns, when) to choose one. Enter
  takes the latest and Esc starts a new session:

  ```
    Recent chats in this folder:
       1. arreglar el buscador de cuerpos celestes      Coder      12 turns  10 min ago
       2. convertir los PDF de contratos                Maxwell     3 turns  yesterday
    [1-2, Enter = 1, Esc = new session] ›
  ```

- **`/sessions start new|last|ask`**, in the chat, sets what `maxwell-cli` alone opens in this
  folder: a new chat (the default), the latest (like `-c`), or the list (like `-r`). It's saved
  with the folder's default agent in `~/.maxwell/projects/{ProjectId}/settings.json`. A flag always
  wins (`--session`, `-c`, `-r`, or `--new` for a new session), and `-t` follows only flags, so a
  script never lands in an old conversation by surprise. Only one of `--session`, `-c`, `-r` and
  `--new` can be given, and `-r` can't go with `-t`.

The folder's default agent (below) is asked about only when a new session starts.

### Each folder's default agent

The first time you open the chat in a folder without `--agent`, and you have more than one agent,
Maxwell asks which one to use there from now on:

```
  This folder has no default agent yet. Which one should Maxwell use here?
    1. Maxwell          qwen4-35b-a3b-ultra · strata
    2. ImageAssistant   swift-1.5 · strata
    3. Coder            qwen3-coder · lemonade
  [1-3, Enter = 1, Esc = not now] › 3
  ✓ Coder is this folder's default agent (/agent default changes it)
```

- **Which agent a session gets:** `--agent`, else the agent of the session you resume
  (`--session`), else the folder's default, else `Maxwell`.
- **The list:** Maxwell comes first, so Enter keeps it, then your agents in `agents.json`'s order.
  The agents for making things (`AgentSmith`, `SkillSmith`, `LibrarySmith`, `WorkflowSmith`)
  aren't listed; they still work with `--agent` or `/agent`.
- **When it's asked:** only in the interactive chat. `-t`, `work`, workflows and a Maxwell started
  by an agent never ask: they use the folder's default when there is one, and `Maxwell` otherwise.
  Esc uses `Maxwell` this time and asks again next time.
- **Changing it:** `/agent default Coder` in the chat, or `/agent default` to choose from the list
  again. It affects new chats; `/agent Coder` is what switches the session you're in.
- **Where it's kept:** `~/.maxwell/projects/{ProjectId}/settings.json`, in your home and not in
  the project folder. It names one of *your* agents, which a colleague who clones the repository
  doesn't have. If it names an agent no longer in `agents.json`, `Maxwell` is used and a line on
  stderr says so.

**Handing a session to another agent** (`/agent`, `/switch <id> <agent>`, and
`maxwell-cli --session <id> --agent <name>`) keeps the session's id: the conversation continues,
and the new agent answers with its own instructions, tools, model and connection. Its history is
the conversation so far - what you and the agents said, the tool calls and their results - with
two things left out because only the old model can use them: its reasoning ("thinking"; Claude's
is signed and other models can't take it), and, for an agent with `supportsImages: false`, images
(a note says where one was). A short note at the end tells the new agent it's taking over from the
previous one. If its model's context window is smaller, automatic compaction makes room on the
next turn. The transcript marks the handoff (`── Maxwell → Writer ──` when you resume it) and
labels each answer with the agent that gave it.

`/fork` does the same into a new session id (`fork of …` in `/sessions`); forking with the same
agent copies the conversation as it is.

## Prompts from the command line and scripts

`--prompt`/`-p` and `--file`/`-f` give the first prompt on the command line; `--single-turn`/`-t`
answers it and exits - for scripts, CI, git hooks or other tools.

```bash
maxwell-cli -p "explain this repo"                         # the chat starts with it, then goes on
maxwell-cli -f request.md                                  # same, the prompt read from a file
maxwell-cli -t -p "summarize @CHANGES.md" > summary.md     # one answer into a file
git diff | maxwell-cli -t -p "review this diff"            # piped input is added to the prompt
maxwell-cli -t -f - < request.md                           # -f - reads the prompt from stdin
maxwell-cli -s session-20261225-120641-cc7182 -t -p "now step 2" --agent Writer
```

- **The prompt** is `-p`'s text, then `-f`'s file (both can be given), and - with `-t` - whatever is
  piped in, separated by blank lines. `@file` references work as in the chat. Without `-t`, stdin
  stays the keyboard and the chat continues after the first answer.
- **Output.** In a terminal, `-t` looks like one chat turn. When stdout is redirected (a file, a
  pipe), it gets **only the answer**, as plain text; the tool lines, token counts and session id go
  to stderr - so `> summary.md` is just the answer.
- **Permissions.** With a keyboard (stdin is a terminal), bash/write/edit ask as in the chat. With
  input piped in, nobody can answer, so - as in `maxwell-cli work` - they run only where your
  rules allow (or with `--allow-all`), and the agent is told why anything else was refused.
- **The session** is saved like any other: `[session] <id>` on stderr; continue it with
  `--session <id>`, interactively or with another `-t`. `--agent` and `--allow-all` work as usual.
- **Exit codes:** `0` answered, `1` the turn failed (a model or connection error), `2` bad
  arguments (`-t` with no prompt, a `--file` that can't be read), `130` canceled with Ctrl+C.
- If a CI runner leaves stdin open without sending anything, add `< /dev/null` so `-t` doesn't
  wait for piped input.

**An agent can start Maxwell too** - e.g. a library that hands an image to an agent with a vision
model, like the built-in [`vision.sh`](#the-visionsh-library). Every process Maxwell starts
(bash, libraries, workflow steps) gets `MAXWELL_DEPTH` (1 for a top-level Maxwell's children),
`MAXWELL_PARENT_SESSION` (the session whose agent started it) and `MAXWELL_CLI` (how to start
this same Maxwell: the `maxwell-cli` executable - also the one in `bin/` under `dotnet run` - or,
when there's none, `maxwell-cli.dll`, to run with `dotnet`). A Maxwell started that
way files its sessions as task sessions - out of `/sessions`, listed by `/sessions all` as
`started by an agent of <session>` - and may not start Maxwell again: one level of delegation, so
an agent that delegates to an agent that delegates can't loop. Deeper, chat, `work` and
`workflow run`/`resume` exit with code 2 and say why; listing commands still work.

## Attaching files with `@`

Reference any file or folder in a prompt with `@path` and Maxwell attaches it to that
message - the same convention as Claude Code or Gemini CLI:

```
you> what's wrong in this screenshot? @screenshots/error.png
  [attach] screenshots/error.png (image, 182.4 KB)
you> summarize @docs/Q3-report.pdf and compare it with @"notes/meeting notes.docx"
  [attach] docs/Q3-report.pdf (PDF → markdown, 48,210 chars)
  [attach] notes/meeting notes.docx (DOCX → markdown, 3,904 chars)
you> refactor @src/Program.cs
```

**Tab completes paths** after `@`, like a shell: `@sr` + Tab → `@src/`, Tab again lists
what's inside; when several names match, the first Tab fills in the common part, the next
one lists them, and further Tabs cycle through them (Shift+Tab goes back). Directories end
in `/` so you can keep going; a completed file gets a trailing space; names with spaces
switch to the `@"..."` form on their own. Hidden entries (`.git`, `.maxwell`, ...) only
show once you type the leading dot. Matching is smart-case: names that start with exactly
what you typed win (`@Read` offers `Readme.md`, not `README.md`), and only if nothing
matches exactly does it ignore case (`@readme` → `README.md`).

**`@@path` - a path, not the contents.** When the agent should *act on* files rather than read
them - send them, zip them, move them - reference them with `@@`:

```
you> send every image in @@/home/ignacio/greatest-ever-project/ to ignacio@mail.com
  [path] /home/ignacio/greatest-ever-project/ (folder - the agent gets the path, not the contents)
you> convert @@data/raw.csv to Excel and save it as @@out/report.xlsx
  [path] /home/ignacio/project/data/raw.csv (file - the agent gets the path, not the contents)
  [path] /home/ignacio/project/out/report.xlsx (doesn't exist yet - the agent gets the path, not the contents)
```

Nothing is read or attached; the model gets each `@@path` as an absolute path (relative ones
resolve against the working directory, `~` to your home; quoted when it has spaces) and uses its
tools, skills or [libraries](#libraries) on it. A path that doesn't exist yet is fine - it may be
an output. The transcript keeps what you typed. Tab completes after `@@` exactly as after `@`, and
`@@` works in task descriptions and workflow tasks too. (An e-mail address like `ignacio@mail.com`
is never a reference: `@`/`@@` must start a word.)

**Bare paths complete too.** A word that is unmistakably a path - `/home/...`, `~/...`, `./...`,
`../...`, `C:\...`, `C:/...`, `\\server\...` - completes with Tab without any prefix, and is
sent as typed (no attachment, no rewriting); names with spaces switch to `"..."`. A first word
starting with `/` is a [chat command](#sessions-and-agents-in-the-chat) when one matches
(`/se` → `/sessions`), a path otherwise.

**Pasting images and files: Alt+V** (or `/paste`). A terminal pastes only text - a screenshot in
the clipboard never reaches the program - so Maxwell reads the clipboard itself:

```
you> ¿qué error muestra esta captura?    ← Alt+V
  [paste] image saved to .maxwell/clipboard/paste-20261227-152301.png (1920x1080, 245.3 KB)
you> ¿qué error muestra esta captura? @.maxwell/clipboard/paste-20261227-152301.png █
```

- **An image** (a screenshot, an image copied from a browser) is saved to
  `.maxwell/clipboard/` in the working directory, and its `@reference` goes where the cursor is.
  From there on it's an ordinary `@` attachment: edit around it, and the agent's
  [`maxImagePixels`](#attaching-files-with-) applies. That folder gets a `.gitignore` of `*`, so pastes
  never end up in a commit.
- **Files copied in a file manager** (Ctrl+C in Explorer, Finder, Nautilus) are referenced where
  they are, not copied: `@docs/a.pdf @"C:/Users/me/My photos/b.jpg"`.
- **Text** is the terminal's job (Ctrl+V, Ctrl+Shift+V or right-click); Alt+V says so.
- **`/paste`** does the same and puts the references at the start of the next prompt - for
  terminals that keep Alt+V for themselves. macOS Terminal types `√` unless "Use Option as Meta
  key" is on.
- **How Maxwell reads the clipboard:** Windows PowerShell on Windows (always there); `osascript`
  on macOS; on Linux `wl-paste` (Wayland, package wl-clipboard) or `xclip` (X11), and the
  message says which to install. Maxwell reads the clipboard of the machine it runs on, so over
  SSH it's not the one you're typing on, and a server without a graphical session has none.
- **Old pastes:** an image you sent is in its session already; the file is only needed to attach it
  again. When the chat starts and some pastes are older than 7 days, Maxwell asks:
  `🧹 3 pasted files are older than 7 days in .maxwell/clipboard (4.1 MB). Delete them? [y/N]`.
  If you answer no, it asks again a week later. Other files in the folder are never touched.

The prompt line also supports history (Up/Down), Left/Right, Home/End (or Ctrl+A/E),
Ctrl+Left/Right to jump words, Ctrl+W or Ctrl+Backspace to delete a word, Ctrl+U/Ctrl+K to
delete to the start/end of the line, Esc to clear it, and Ctrl+D on an empty line to exit.
When input is piped (or the terminal isn't a real console, e.g. plain mintty) Maxwell falls
back to a plain line read, without completion.

Paths are relative to the working directory (absolute and `~/...` work too); quote paths
with spaces as `@"..."`. An `@token` only counts if the file exists, so `@Maxwell`, e-mail
addresses and decorators are left alone, and trailing punctuation (`@main.cs,`) is ignored.
Paths that look like files but don't exist get a warning and are sent as plain text.

What happens depends on the file:

| File | How it reaches the model |
| --- | --- |
| `.png .jpg .jpeg .gif .webp .bmp` | Sent **natively** as an image part (`image_url` data URI on llama.cpp's `/v1/chat/completions`) |
| `.pdf .docx .pptx .xlsx .xls .xlsb .html .epub .ipynb .zip` | Converted to Markdown **by Maxwell itself**, then inlined (see below) |
| `.msg`, audio | Converted by an external tool, if one is installed (see below), then inlined |
| Any text file (code, `.md`, `.json`, `.csv`, ...) | Inlined as-is (UTF-8, falling back to Latin-1) |
| A directory | A file listing (skipping `.git`, `bin`, `obj`, `node_modules`, ...) |
| Unknown binary | The external tool is tried; otherwise it's skipped with a warning |

Inlined text is wrapped in `<attachment path="..." media-type="...">...</attachment>` and
cut at 100,000 characters (the model is told to use its `read` tool for the rest - which works for
the documents Maxwell converts itself too: `read` on a `.pdf`, `.docx` or `.xlsx` returns its Markdown,
complete, and pages through it like any file). Conversions are kept in `~/.maxwell/cache/conversions`
(by file content, up to 256 MB, least recently used out first), so attaching a document again or
paging through it with `read` doesn't convert it again; an edited file is converted afresh.
Anything that can't be attached is reported both to you (`[attach] ...: skipped - reason`)
and to the model, so it doesn't pretend to have read it. Expansion happens after the
`OnUserPromptAsync` hooks run, and works the same in `maxwell-cli work` task descriptions.

**Requirements**

- **Images**: the model must be multimodal *and* llama.cpp must have its projector loaded,
  e.g. `llama-server -m gemma-3-12b-it.gguf --mmproj mmproj-gemma-3-12b-it.gguf`, or
  `llama-server -hf ggml-org/gemma-3-12b-it-GGUF` (downloads the mmproj automatically).
  For a text-only agent set `"supportsImages": false` in its `agents.json` entry and
  `@images` are skipped with a warning instead of the request failing.
- **Big images**: some servers crash or crawl on them - Loom's `loom-serve` (e.g. through Lemonade)
  falls over above about 1.2 megapixels, and a 1400x900 screenshot is enough. Set
  `"maxImagePixels": 1000000` on that agent and bigger images are shrunk to that many pixels
  before they're sent, keeping their proportions: `[attach] shot.png (image, 2.1 MB, reduced
  1400x900 → 1247x801 with Pillow (1.1 MB))`. A phone photo is turned upright first (its EXIF orientation),
  EXIF data is dropped, and JPEG (at quality 90), PNG and WebP keep their format; GIF and BMP
  become PNG. The file on disk isn't touched. Without the setting, images go as they are. Applies
  to every `@image` - in chat, `-t`, `work` tasks and `vision.sh`.

  Maxwell ships no image library: it shrinks with what's installed - **Python with
  [Pillow](https://pypi.org/project/pillow/)** (`pip install Pillow`) first, then
  **[ImageMagick](https://imagemagick.org)** (`magick`, or ImageMagick 6's `convert` outside
  Windows). It looks for `python3`/`python` (`python`, `py -3`, `python3` on Windows); set
  `MAXWELL_PYTHON` or `MAXWELL_MAGICK` to use a specific one. Python runs isolated (`-I`), and both
  tools are told the image's real format, read from its first bytes, never left to guess. Images
  within the limit don't need either. A big one when neither is installed is skipped, saying
  what's missing:

  ```
  [attach] photo.jpg: skipped - it's 4032x3024, over this agent's 1,000,000 pixels (agents.json
  "maxImagePixels"), and Maxwell can't shrink it: Pillow isn't installed for python (python -m pip
  install Pillow); no ImageMagick found (tried magick). Install Pillow (pip install Pillow) or ImageMagick ...
  ```
- **Documents**: nothing to install for PDF, Word, PowerPoint, Excel, HTML, EPUB, notebooks and zip.
  For Outlook `.msg`, audio, and scanned PDFs (which need OCR), install an external converter - either
  [markitdown](https://github.com/microsoft/markitdown) (`pip install 'markitdown[all]'`) or the
  .NET [markitdown-dotnet](https://github.com/elbruno/ElBruno.MarkItDotNet)
  (`dotnet tool install -g ElBruno.MarkItDotNet.Cli`). Maxwell tries `markitdown`, then
  `markitdown-dotnet`; set `MAXWELL_MARKITDOWN` to use a specific one (a venv, `uvx markitdown`, ...).

**The built-in converters** (no Python, nothing to install):

| Format | What you get |
| --- | --- |
| `.pdf` | Each page as `<!-- Page N -->` with its text in reading order (multi-column layouts included, as LaTeX and word processors write them), paragraphs separated, headings recognised by their larger font, words hyphenated across lines joined, ligatures (ﬁ) as plain letters, `•` bullets as list items. Tables come out as lines of text. A scanned page (only an image) or one whose fonts carry no character mapping (other tools print `(cid:12)` there) is noted instead of passing on garbage; if no page has readable text, the external converter is tried |
| Word `.docx` | Headings (from styles, also localized or custom ones based on a heading), bullet and numbered lists (nested), **bold** / *italic*, links, tables, image descriptions, footnotes and endnotes |
| PowerPoint `.pptx` | Each slide as `<!-- Slide number: N -->`, its title as a heading, text (indented levels as bullets), tables, picture descriptions and speaker notes |
| Excel `.xlsx .xlsm .xlsb .xls` | A `## Sheet` table per sheet, first row as header; cells as their last computed value (10 significant digits), dates as ISO dates. For `.xlsx`/`.xlsm`, a summary of the formulas, one line per filled range: `` `B2:B731  =$B$1*A2/100/365` ``. A sheet over 50 rows attaches as its first 30 and last 10 rows plus its size, so one big sheet can't fill the context; `read` on the file gets every row |
| `.html .htm .xhtml` | GitHub-flavoured Markdown; scripts, styles and base64 images dropped; the page's charset is respected |
| `.epub` | Title and authors, then each chapter in reading order |
| `.ipynb` | Markdown cells, code cells in fenced blocks, and their text output (shortened when long) |
| `.zip` | A `## File: path` section per file, each converted (a `.docx` inside becomes Markdown); up to 100 files and 50 MB, so a zip bomb can't hurt |

The `[attach]` line says which converter ran: `(DOCX → markdown, 309 chars)` for a built-in one,
`(MSG → markdown via markitdown, ...)` for an external one. When a built-in converter can't read a
file (damaged, or an unusual variant), the external tool gets a try before the file is skipped.

**Password-protected PDFs.** A PDF with only a permissions password (it opens, but copying or
printing is restricted) is read normally. One with an open password needs it:

```
you> summarize @contrato.pdf
  🔒 contrato.pdf is password-protected.
    Password (Enter to skip): ••••••
  [attach] contrato.pdf (PDF → markdown, 12,480 chars)
```

- **In the chat** Maxwell asks, with the input hidden. A wrong password asks again, up to 3
  tries; Enter or Esc skips the file. A password that worked is kept in memory for that file while
  Maxwell runs, so attaching it again - or the agent's `read` on it - doesn't ask again.
- **Where nothing can ask** (`-t`, `work`, workflows, a Maxwell started by an agent), set
  `MAXWELL_PDF_PASSWORD`. It's tried first in the chat too. Maxwell reads it at startup and removes
  it from its environment, so the processes it starts - an agent's `bash`, a nested Maxwell - don't
  inherit it. Without it, the file is skipped and the model is told why.
- **The password itself** goes only to the PDF reader: never to the model, and never into the
  session, the command history or the conversion cache. The `read` tool has no password parameter,
  because one would pass through the model. The decrypted **text**, though, is an attachment like
  any other: it's sent to the model and saved in the session file (below), so it's no longer protected
  there. It is never kept in the conversion cache.

The transcript in `{sessionId}.json` records which files were attached to each turn; the
image bytes and converted text themselves are part of the serialized session, so a resumed
session still "sees" them (and big attachments make that file correspondingly bigger).

## Libraries

A library is a single script an agent can discover, read instructions for, and run - like a
skill, but one runnable file. Put them in:

- `~/.maxwell/scripts/` - yours, available in every project;
- `./.maxwell/scripts/` - the project's (a script here replaces a home one with the same name).

Supported: `.sh`/`.bash` (bash), `.py` (`python3`, `python` on Windows), `.js`/`.mjs`/`.cjs`
(node), `.ps1` (pwsh) and `.cs` (`dotnet run file.cs`, .NET 10 file-based apps). The library's
name is its file name.

The frontmatter and instructions are a comment block at the top of the script, so the file
still runs as-is: after an optional shebang (and `#:` directives in C#), a `---` comment line,
`key: value` lines, another `---`, then the instructions - the comment lines that follow.

```bash
#!/usr/bin/env bash
# ---
# description: Show the current date and time in one or more time zones.
# timeout: 30
# ---
# Pass IANA time zone names as arguments, e.g. America/Bogota Europe/Madrid.
# With no arguments it prints the local time.
for zone in "${@:-}"; do TZ="$zone" date; done
```

```csharp
#:package Humanizer@2.14.1
// ---
// description: >
//   Call the billing API and print the open invoices.
// ---
// Needs BILLING_TOKEN in the environment. Prints one invoice per line.
Console.WriteLine("...");
```

| Key | |
| --- | --- |
| `description` | Required. What it does and when to use it - the agent sees this in its catalog. `>` / `\|` continue it over indented lines, as in YAML. |
| `interpreter` | Optional. Runs it with another command line, e.g. `uv run`, `bun`, `python3.12`; the script path and arguments are appended. |
| `timeout` | Optional. Seconds before it is killed (default 120, max 600). |
| anything else | Kept and shown by `get_library` (e.g. `author:`, `version:`). |

Agents with the default tool profile get the catalog (name + description of each library, up to
100) in their instructions, plus three tools: **`list_libraries(query?)`** lists them all (with
scope, and the scripts that failed to load and why), filtered by words if given;
**`get_library(name)`** returns the instructions; and
**`run_library(name, arguments, input?, timeoutSeconds?)`** runs it in the project's working
directory and returns its exit code, stdout and stderr. Arguments are passed as a list (no shell
quoting); `input` goes to stdin; the script gets `MAXWELL_WORKING_DIR`, `MAXWELL_LIBRARY_DIR` and
`MAXWELL_LIBRARY_NAME` in its environment. `"libraries": false` in an agent's `agents.json`
entry turns them off for that agent. The catalog in the instructions is read when a session
starts; the tools read the folders again, so a library added meanwhile is found too.

**Trust.** Home libraries are yours and run directly. A project library may have come with a
repository someone else wrote, so the first time an agent runs it the chat asks:

```
  ⚠ Run project library deploy.sh for the first time?
    Deploys the static site to the staging bucket.
    runs: bash /repo/.maxwell/scripts/deploy.sh --dry-run
    [y] yes, trust this version   [n] no   [v] view the script  ›
```

"y" approves that exact version (path + SHA-256, stored in `~/.maxwell/trusted-libraries.json`,
never in the project); if the script changes, you're asked again. `maxwell-cli work` can't ask,
so it refuses unapproved project libraries and the agent is told how to get them approved:

```bash
maxwell-cli libraries                  # list them: home/project, approved or not, and broken files
maxwell-cli libraries trust deploy.sh  # approve the current version
```

On Windows, `.sh` libraries run with Git for Windows' bash, found the same way as for the
`bash` tool (see [Build and run](#build-and-run)).

**Progress.** While `run_library` runs, the chat shows only its name and elapsed time, unless the
library reports what it's doing. A stderr line that starts with `::progress::` is shown at once
under the running call, and left out of the report the model gets. `::progress-success::` and
`::progress-failure::` show it in green or red. Maxwell sets `MAXWELL_PROGRESS=1` for the library
when the lines will be shown, so a script can stay quiet in a plain terminal:

```bash
progress() { [ "${MAXWELL_PROGRESS:-}" = 1 ] && echo "::progress$1:: $2" >&2; return 0; }
progress "" "downloading 3 reports"
progress "-success" "1/3 enero.pdf (2s)"
```

```
    │ asking ImageAssistant about 3 images, one at a time
    │ 1/3 fotos/a.jpg (4s): 2 cats: one on the sofa, one at the window.
    │ 2/3 fotos/b.jpg: Service request failed. Status: 500
  ⠼ run_library  vision.sh  9s
```

The built-in libraries all report this way: `vision.sh` one line per image, with the start of its
answer; `resize-images.sh` and `convert-docs.sh` one line per file.

### The `vision.sh` library

Maxwell ships a few libraries in `~/.maxwell/scripts/`: `vision.sh`, and
[`resize-images.sh`](#resizing-images-image-resize-resize-and-resize-imagessh) and
[`convert-docs.sh`](#converting-documents-to-markdown-convert-convert-and-convert-docssh) below.
They're copied the first time Maxwell runs, and **updated by newer versions of Maxwell as long as
you haven't changed them**: `~/.maxwell/seeded-libraries.txt` records the hash of the version
Maxwell wrote. Once you edit one, it's yours and is never overwritten. One you delete isn't put
back. To go back to Maxwell's version, delete the file and its line in `seeded-libraries.txt`.

`vision.sh` lets an agent that can't see images - or shouldn't spend its
context on them - ask an agent that can:

```bash
vision.sh "How many cats are in the image?" photos/a.jpg photos/b.jpg
vision.sh "How many cats are there?" ~/photos/                  # a folder: the images directly in it
vision.sh --together "Which of these photos is the sharpest?" a.jpg b.jpg c.jpg
vision.sh --ref ignacio.jpg "Does the person in the reference image appear in this photo?" party/
```

The calling agent writes the question; each image goes to the vision agent with
`maxwell-cli --agent ImageAssistant -t` (the same Maxwell, through `MAXWELL_CLI`) and comes back
as a `### <file>` section with its answer. Images are asked about **one at a time** by default -
more reliable for per-image questions, and one failure doesn't stop the rest; `--together` sends
them all in one request, for questions that compare them. `--ref FILE` (repeatable) adds a
reference image to every request, labelled as what or who to look for.

- **The vision agent:** `ImageAssistant` by default, `--agent NAME` or `MAXWELL_VISION_AGENT` for
  another. Maxwell doesn't create it: add an agent with a vision-capable model to `agents.json`,
  e.g. `{"name":"ImageAssistant","connection":"llama-cpp","model":"gemma-3-vision"}`. If its
  server can't take big images, add `"maxImagePixels": 1000000` (see
  [Requirements](#attaching-files-with-)).
- **Exit codes:** `0` every image answered; `1` some failed (their sections say why); `2` a usage
  error, or the agent can't run at all (e.g. started from a nested Maxwell). The same error twice
  in a row (no such agent, the model's server down) stops it.
- **Limits:** a library runs for up to 10 minutes, so with more than about 15 images the agent
  should call it in batches. Each image's request is a task session, linked to the calling
  session (see [nested runs](#prompts-from-the-command-line-and-scripts)).
- **"Is X in the photo?"** The model only knows X from the reference image, and general vision
  models aren't face recognition systems: treat the answers as a filter, not proof. Some models
  (Claude, for one) won't identify people by their faces at all.

### Resizing images: `image resize`, `/resize` and `resize-images.sh`

Resizing a folder of photos doesn't need a model - and the model never needs to see them. Maxwell
does it itself, three ways with the same options and the same output:

```bash
maxwell-cli image resize --max-side 1600 fotos                  # → fotos-resized/, next to fotos
maxwell-cli image resize --width 800 --format webp -o web/ -r galeria/
maxwell-cli image resize --max-pixels 1000000 -q 80 -o out/ a.png b.jpg
```

- **`maxwell-cli image resize`** from a terminal or a script;
- **`/resize ...`** in the chat - right away, without a turn: no model, no tokens. `/resize --help`
  lists the options; Tab completes them and the paths;
- **`resize-images.sh`**, a library Maxwell installs in `~/.maxwell/scripts/` like `vision.sh`, so an
  agent finds it in its catalog ("make web versions of the photos in fotos/") and runs it without
  asking. It gets back only the lines below, never the pixels.

```
fotos/playa.jpg  3024x4032 → 1200x1600  (3.2 MB → 412 KB)
fotos/logo.png  800x600  (copied: already fits)
fotos/vieja.bmp  2000x2000 → 1600x1600  (11.4 MB → 310 KB, BMP → PNG)
fotos/falsa.jpg  skipped: not a PNG, JPEG, GIF, WebP or BMP image
3 resized, 1 copied, 1 skipped, 0 failed → fotos-resized/ (1 other file ignored) - with Pillow
```

- **Size**, one of: `--max-side N` (the longer side; the usual one), `--max-pixels N` (in all, like
  `maxImagePixels`), `--width N` or `--height N` (as displayed - a phone photo's EXIF rotation counts).
  Proportions are kept, images are never enlarged, and one that already fits is copied as it is, so
  the new folder is complete.
- **Format**: kept by default (a GIF or BMP that needs resizing becomes PNG); `--format jpg|png|webp`
  converts every image, transparency over white for JPEG. `-q` sets JPEG/WebP quality (default 90).
- **Folders**: the images directly in them; `-r` all below, with the subfolders repeated in the output.
  Other files are ignored (counted in the summary); a file named like an image that isn't one is
  reported.
- **The originals are never touched**: `--out` (default `<folder>-resized`, next to a single folder;
  required otherwise) can't be a source folder, an existing file is skipped unless `--overwrite`,
  and a source image is never replaced even then. Resized images are turned upright and lose their
  metadata (GPS, camera) except the color profile; copied ones are byte-for-byte the originals.
- **Tools**: the same as for [`maxImagePixels`](#attaching-files-with-) - Python with Pillow, else
  ImageMagick. Without either, nothing is written and the message says what to install. Images are
  processed up to 4 at a time.
- **Exit codes**: `0` no image failed, `1` some did (their lines say why), `2` a usage error or no
  tool, `130` canceled.

### Converting documents to Markdown: `convert`, `/convert` and `convert-docs.sh`

The converters that read `@` attachments can also write Markdown files - once, so agents can `grep`
a folder of PDFs and `read` them without converting again:

```bash
maxwell-cli convert docs                      # → docs-md/, next to docs
maxwell-cli convert docs/informe.pdf          # → docs/informe.pdf.md, next to it
maxwell-cli convert -r -o knowledge/ contracts/ manuals/
```

Like [image resizing](#resizing-images-image-resize-resize-and-resize-imagessh), three ways with
the same options: `maxwell-cli convert`; `/convert` in the chat, with no model and no tokens; and
`convert-docs.sh`, a library in `~/.maxwell/scripts/` that agents find in their catalog.

```
docs/deck.pptx  → docs-md/deck.pptx.md  (3 slides, 273 chars, 0.2s)
docs/informe.pdf  → docs-md/informe.pdf.md  (12 pages, 48,210 chars, 1.2s)
docs/contrato.pdf  up to date
docs/escaneado.pdf  failed: no page has readable text ...
2 converted, 1 up to date, 0 skipped, 1 failed → docs-md/ (3 other files ignored)
```

- **Formats:** every one `@` converts (PDF, Word, PowerPoint, Excel, HTML, EPUB, notebooks, zip),
  and `.msg`, audio and scanned PDFs with markitdown installed. Plain text, Markdown and images
  aren't converted, and are counted as ignored.
- **In full:** a sheet becomes every one of its rows. An attachment shows only the first and last
  rows, so that one sheet can't fill the context.
- **Names:** `informe.pdf` becomes `informe.pdf.md`. Keeping the original extension means two
  documents never produce the same file, and you can still see what each `.md` came from.
- **Where:** `<folder>-md`, next to a single folder; next to each document when only files are
  given; or `--out`. `-r` includes subfolders and repeats them in the output.
- **Only what changed:** a `.md` newer than its document is `up to date` and left alone, so
  running it again converts only the documents that changed since. `--overwrite` converts
  everything. A `.md` is replaced when its document changes, so edit a copy, not the generated file.
- **Password-protected PDFs:** `/convert` asks for the password, as `@` does.
  `maxwell-cli convert` uses `MAXWELL_PDF_PASSWORD`. In `convert-docs.sh` such a PDF fails, because
  agents' processes don't get the password, and the line says to use `/convert`. A PDF opened with
  its password is marked on its line and in the summary, since its `.md` isn't protected. Its
  text still never goes into the conversion cache.
- **The documents are never touched.** The output folder can't be a source folder. Up to 4
  documents are converted at a time (one at a time in the chat, so a password prompt doesn't get
  mixed with the output).
- **Exit codes:** `0` none failed; `1` some did (their lines say why); `2` a usage error; `130`
  canceled.

### LibrarySmith

`LibrarySmith` is a built-in agent that writes libraries for you: describe what you need, and it
writes the script with its frontmatter and instructions, validates it, and tests it.

```bash
maxwell-cli --agent LibrarySmith
```

```
you> a library that converts an amount between currencies with today's rates
  ⚠ write wants to create /home/me/.maxwell/scripts/convert-currency.py (38 lines)
    [y] yes  [n] no  [d] content  › y
  ✓ write_library  fileName=convert-currency.py ...
  ⚠ bash wants to run:
      python3 /home/me/.maxwell/scripts/convert-currency.py 100 USD COP
    [y] yes  [n] no  › y
  ✓ test_library  fileName=convert-currency.py, arguments=["100","USD","COP"]  1.2s
```

Its tools (profile `LibraryAuthoring`, no `bash`): `list_libraries`, `get_library`,
`read_library`, `write_library`, `edit_library`, `validate_library` and `test_library`. Libraries
go to `~/.maxwell/scripts` (yours, the default) or the project's `.maxwell/scripts` when you ask
for that.

Home libraries run from any agent without asking, so nothing LibrarySmith writes there should be a
surprise: **every write and edit shows you the script or the change and needs a yes** (`[d]` shows
it; there's no "always"), and **every test run asks too**, with the exact command, since it runs
code the model just wrote. A project library you approved when it was written is trusted for its
first run. Without a user to ask (`maxwell-cli work`), LibrarySmith refuses to write or run
anything unless the session was started with `--allow-all`.

`validate_library` checks a library the way Maxwell loads it - frontmatter, description - plus what
makes it usable: a description that says when to use it, instructions with its arguments, and an
interpreter that's installed. A write or edit whose result wouldn't load is refused before you're
asked.

## Tasks and `maxwell-cli work`

Agents can hand work to each other through a per-project task board
(`tasks.json`). Every agent can reach five tools for it, whatever its tool
profile: `create_task`, `list_tasks`, `claim_task`, `complete_task`,
`fail_task`. They're not loaded up front - agents find them through
[tool discovery](#tool-discovery) (`search_tools("assign work to another
agent")`, then `call_tool`). The exceptions are loaded directly because the
prompt tells the agent to use them: `complete_task`/`fail_task` during
`maxwell-cli work`, and `claim_task`/`complete_task`/`fail_task` when an agent
is opened with tasks waiting in its queue.

```
you> (to an orchestrator agent) Split the Q3 report into data cleanup and charts.
orchestrator> search_tools("assign work to another agent")
orchestrator> call_tool("create_task", {assignedAgent: "ExcelExpert", description: "Clean sales_q3.xlsx: ..."}) -> task-1a2b3c
              call_tool("create_task", {assignedAgent: "ChartMaker", description: "Build charts from the cleaned data: ..."}) -> task-4d5e6f

$ maxwell-cli work
▶ task-1a2b3c → ExcelExpert: Clean sales_q3.xlsx: ...
...
✔ task-1a2b3c done
▶ task-4d5e6f → ChartMaker: Build charts ...
✔ task-4d5e6f done

Finished: 2 done, 0 failed.
```

**It's asynchronous on purpose.** `create_task` only records the task - Maxwell
is one process per invocation, so nothing is listening to be "signaled". The
assigned agent picks the work up either way:

- `maxwell-cli work` runs every pending task unattended, oldest first, each in
  a **fresh session** for its assigned agent (so a task description must be
  self-contained - the tool descriptions tell agents this). The agent is told
  no human is available, and must end by calling `complete_task` or
  `fail_task`. If it forgets, it gets one nudge; if it still doesn't, the task
  is marked `Failed` (with its last reply as context) rather than assumed done.
  Tasks run one at a time, and tasks that workers create during the run are
  picked up in the same run. `--agent <name>` limits it to one agent's tasks;
  `--max-tasks <n>` (default 20) caps the run so two agents can't create tasks
  for each other forever. Exits `1` if any task failed. Ctrl+C stops cleanly
  and puts the running task back to pending. Nobody is there to answer
  questions, so `bash`/`write`/`edit` run only where your
  [permission rules](#permissions) allow them (or with `--allow-all`), and
  project [libraries](#libraries) only once approved (`maxwell-cli libraries
  trust <name>`); anything else is refused and the agent is told why.
- **Files in task descriptions.** `create_task` tells agents to write absolute
  paths, with `@` in front of the files the assignee must read and without it
  for the files the task writes:
  *"Describe `@C:\data\ciudad.jpeg` and save the description to `C:\data\ciudad.md`"*.
  `work` expands `@` references like a chat prompt does, so the image (or PDF,
  spreadsheet, ...) is attached when the task starts - which matters for
  images, since `read` only shows text and documents. Folders are named
  without `@`; the assignee lists them itself.
- Or just open the assigned agent interactively: its open tasks are listed in
  its instructions at session start, so it can tell you about them and work
  through them with you.

The creator checks on its delegated work later with
`list_tasks(scope: "created_by_me")`, which includes each task's result.
`maxwell-cli tasks` shows the whole board, including the session id that
worked each task (resume it with `maxwell-cli --session <id>` to see exactly
what the agent did).

A task left `InProgress` by a crashed run isn't retried automatically - edit
its `status` back to `pending` in `tasks.json` to re-run it.

## Workflows

A workflow is a list of steps that **Maxwell** runs in order - not a model - so a step can't be
skipped, repeated or reported done when it failed. Steps are agents (with their skills), libraries,
or shell commands. When one fails the run stops, an agent can diagnose why, a report is written, an
alert is sent, and once you've fixed the cause, `workflow resume` continues from the failed step.

```yaml
# .maxwell/workflows/sales-report.yaml   (or ~/.maxwell/workflows/ for every project)
description: Clean the quarter's sales, chart them, write the report
inputs:
  file: { description: The quarter's sales CSV }   # no default: required (-i file=...)
  out: { default: out/report.md }
permissions: ["write(out/**)", "write(charts/**)"]  # allow rules for this workflow's agent steps
steps:
  - id: clean
    library: clean-sales.py                         # a library: success = exit code 0
    args: ["{{inputs.file}}", "data/sales.csv"]
  - id: charts
    agent: ChartMaker                               # an agent: success = complete_task
    task: Chart @data/sales.csv into charts/. Cleaning said - {{steps.clean.result}}
    retries: 1
  - id: report
    agent: Writer
    task: |
      Write the report to {{inputs.out}} using the charts in charts/.
      Charts: {{steps.charts.result}}
  - id: check
    run: test -s {{inputs.out}}                     # a bash command: success = exit code 0
    timeout_seconds: 30
on_failure:
  diagnose: Supervisor                              # optional: an agent that investigates
  notify:                                           # optional: how the alert is sent
    library: notify-teams.ps1
    args: ["{{failure.step}}", "{{failure.report}}"]
```

```
$ maxwell-cli workflow run sales-report -i file=data/q3.csv
▶ [1/4] clean → library clean-sales.py
  │ kept 812 data rows -> data/sales.csv
✔ clean (0.4s)
▶ [2/4] charts → agent ChartMaker
  ...
✘ charts (14.2s): charts/ isn't writable
🔎 Supervisor is diagnosing the failure (read-only)…
📣 sending the alert: library notify-teams.ps1
✘ sales-report failed at step charts (run wf-20261202-143000-a1b2)
Diagnosis:
  Cause: ...
report: ~/.maxwell/projects/<id>/workflow-runs/wf-20261202-143000-a1b2-failure.md
Fix the cause, then continue with: maxwell-cli workflow resume wf-20261202-143000-a1b2
```

**Steps.** Each step has an `id` and exactly one of:

- `agent:` + `task:` - the agent does the task the way `maxwell-cli work` runs one: a fresh session,
  unattended, ending with `complete_task` (the step's result) or `fail_task`. It's a real task on the
  board (`maxwell-cli tasks` shows it, created by `workflow <name> (<run id>)`), started at once, so
  `work` never picks it up. Files the agent must read go with `@` in the task, as in any task.
- `library:` + `args:` - a [library](#libraries), each argument one argv entry. Its output is its result.
- `run:` - a bash command (Git Bash on Windows) in the working directory. Its output is its result.

Optional: `outcomes:`, `when:` and `skill:` (see Branches below), `retries:` (0-5 extra attempts) and, for libraries and commands, `timeout_seconds:`
(default: the library's, or 600 for commands; at most 3600). Steps also get `MAXWELL_WORKFLOW`,
`MAXWELL_RUN_ID` and `MAXWELL_STEP` in their environment.

**Branches.** A step can end with a decision, and later steps can depend on it - e.g. an
application is analyzed, and depending on the risk found Maxwell phones, e-mails, or issues the
policy:

```yaml
steps:
  - id: analyze
    agent: Analyst
    skill: risk-rules                      # one of Analyst's skills, loaded into the task
    task: Analyze @{{inputs.application}} and grade the applicant's accident risk.
    outcomes:                              # what it can decide (a list, or a map with criteria)
      high: a serious accident in the last five years, or a high-risk activity
      medium: one risk factor, no serious history
      low: nothing relevant
  - id: call
    when: analyze is high                  # only for these outcomes; otherwise skipped
    library: schedule-call.py
    args: ["{{inputs.phone}}"]
  - id: mail
    when: analyze is medium
    agent: Writer
    task: Write and send the applicant an e-mail explaining - {{steps.analyze.result}}
  - id: policy
    when: analyze is low
    library: issue-policy.py
    args: ["{{inputs.application}}"]
  - id: log                                # no when: always runs
    run: echo "{{inputs.application}} -> {{steps.analyze.outcome}}" >> decisions.log
```

- `outcomes:` on an **agent** step: the agent is shown the choices (with their criteria) and must
  give one with `complete_task` - anything else is refused and it's asked again. On a **library**
  or **run** step, the last line of the output is the decision (a script that computes a score can
  decide deterministically). Case doesn't matter; one word each.
- `when: <step> is <outcome>` - also `is a, b` and `is not c` - runs the step only for those
  outcomes; otherwise it's **skipped** (`⤼ call skipped (analyze = medium)`), and its result and
  outcome read as empty. A step depending on a skipped step is skipped too.
- `{{steps.<id>.outcome}}` is the decision itself; `{{steps.<id>.result}}` is still the agent's
  explanation (or the command's output).
- Checked before step 1: `when` names an earlier step that declares `outcomes`, with values from its
  list (so a typo like `is hihg` stops the run before it starts). `workflow list` also notes an
  outcome no step handles.
- `workflow show`, the failure report and `run_workflow`'s result show each decision and why each
  skipped step was skipped. `resume` keeps the branch taken; `--from <decider>` decides again and
  takes whichever branch the new decision picks.

**Skills.** `skill:` on an agent step names one of that agent's [skills](#skills)
(`skills/<Agent>/<skill>/SKILL.md`, in `~/.maxwell` or the project). Its SKILL.md is added to the
task, so the agent applies it without having to decide to load it, and a missing skill is reported
before step 1. Reusable know-how - criteria, rules, house style - belongs in a skill rather than in
every task.

**Passing data.** Files are the main channel between steps. Texts can also use `{{inputs.<name>}}`,
`{{steps.<id>.result}}` (an earlier step's result), `{{run.id}}` and `{{workflow.name}}`. A
reference that doesn't resolve is an error, never an empty string. In `run:` commands values are
passed as shell variables, not pasted into the command, so a file name or an agent's result with
quotes, spaces or `$(...)` in it is data and can't change the command.

**Quoting in `run:`.** Quote a reference or don't - both are right. Maxwell writes each value to
fit where it sits, so it always arrives as exactly one word, never split at spaces or expanded as a
glob: `test -s {{inputs.out}}`, `test -s "{{inputs.out}}"`, `echo "report: {{inputs.out}}"`,
`'{{inputs.out}}'` and a heredoc body (`cat <<EOF`) all get the value as written. The one place it
can't work is a heredoc with a quoted delimiter (`<<'EOF'`), where bash expands nothing;
`workflow list` reports that. In YAML, a value with `: ` in it, or one that starts with `{{`, needs
quotes - or write it as a block (`run: |` and the command on the next lines).

**Checked before step 1:** agents exist in `agents.json`, libraries exist (and project ones are
approved), every `{{...}}` refers to something available at that point, permission rules parse,
no `run:` reference sits in a quoted heredoc, and required inputs were given. `maxwell-cli workflow list` shows
the same problems.

**When a step fails** (after its retries) the run stops, and:

1. `on_failure.diagnose` (optional) - that agent gets a task with the failed step, its error, the
   agent's session if it was an agent step, the inputs and the steps before it, and is told to
   investigate without changing, fixing or re-running anything. It runs with your own permission
   rules only - not the workflow's `permissions:`, and not `--allow-all`. Its `complete_task` result
   is the diagnosis.
2. A report, `<run-id>-failure.md` next to the run file: the step, error, inputs, every step's
   status, the diagnosis, and the resume command. The console shows the same.
3. `on_failure.notify` (optional) - a library (`args:`) or a command (`run:`) that sends the alert
   wherever you want it (Teams, Slack, e-mail, a ticket). It can use `{{failure.step}}`,
   `{{failure.error}}`, `{{failure.diagnosis}}`, `{{failure.report}}` (the report's path), the
   inputs and `{{run.id}}`, and gets `MAXWELL_FAILED_STEP` and `MAXWELL_FAILURE_REPORT` in its
   environment. Whether it worked is recorded in the run (`alert: sent`).

The command exits 1.

**Resuming.** `maxwell-cli workflow resume <run-id>` continues with the workflow file as it is now (you
may have fixed it): steps that succeeded keep their results and aren't run again; the failed step and
everything after it run. `--from <step>` starts earlier (that step and all after it run again - e.g.
when the fix was in the data an earlier step read), and `-i name=value` replaces an input. Ctrl+C
during a run stops it cleanly (the step goes back to pending) and it resumes the same way.

**Approval.** Workflows in `~/.maxwell/workflows/` are yours and run directly. A project's
(`./.maxwell/workflows/`) runs only once you've approved that exact version: `workflow run` shows its
steps, permissions and alert and asks, or approve it ahead with `maxwell-cli workflow trust <name>`;
if the file changes, you're asked again. Approving a workflow approves its `run:` commands and its
`permissions:`; libraries are still approved one by one (`maxwell-cli libraries trust`). During a
run nobody can be asked, so agent steps' `bash`/`write`/`edit` run where your rules or the
workflow's `permissions:` allow them (or with `--allow-all`); anything else is refused and the agent
is told why.

**Commands.** `maxwell-cli workflow list` · `trust <name>` · `run <name> [-i name=value]... [--allow-all]`
· `resume <run-id> [--from <step>] [-i ...] [--allow-all]` · `runs` (newest first) · `show <run-id>`
(each step's status, result or error, and agent sessions - open one with `maxwell-cli --session <id>`).

### Agents launching workflows

Agents with the default tool profile can find three tools through `search_tools`:
`list_workflows` (names, inputs, whether each can run), `run_workflow(name, inputs)` and
`resume_workflow(runId, fromStep?)`. So "run the sales report for q3.csv" in a chat - or a task
for an agent in `maxwell-cli work` - can start a workflow:

```
you> run the sales report with data/q3.csv
  ⚠ run_workflow wants to run the workflow sales-report
      file = data/q3.csv
    (its steps run unattended: only what your rules and the workflow's permissions allow)
    [y] yes  [a] always: workflow(sales-report)  [n] no  › y
    │ ▶ [1/4] clean → library clean-sales.py
    │ ✔ clean (0.4s)
    │ ▶ [2/4] charts → agent ChartMaker
    ...
  ✓ run_workflow  sales-report  1m 12s
```

- **Permission.** Launching is governed like `bash`: the chat asks, **[a]** saves
  `workflow(<name>)`, and `work` needs that rule (or `--allow-all`). Deny rules
  (`workflow(deploy-*)`) always win.
- **Approval stays yours.** An agent can only start workflows you approved; for one that isn't
  (or changed), it's told to ask you to run `maxwell-cli workflow trust <name>`.
- **Unattended, wherever it starts.** The steps run exactly as with `maxwell-cli workflow run`:
  nothing asks in the middle of a run, also in a chat.
- **One level.** A workflow's agent step can't start another workflow; make it a step instead.
- **The result** lists each step's outcome; after a failure, the error, the diagnosis, the report
  and the run id - which the agent (or you, with `maxwell-cli workflow resume`) uses once the cause
  is fixed. Esc stops the run cleanly and it stays resumable.

### WorkflowSmith

`WorkflowSmith` is a built-in agent that writes workflows for you: describe the process, and it
designs the steps from your agents and libraries, writes the YAML, validates it and previews what
each step will get.

```bash
maxwell-cli --agent WorkflowSmith
```

```
you> a workflow that counts a file's lines and has Redactor summarize them in out/summary.md
  ⚠ write wants to create .maxwell/workflows/line-count.yaml (13 lines)
    [y] yes  [n] no  [d] content  › y
  ✓ write_workflow  line-count  5.8s
  ✓ validate_workflow  line-count  0.0s
  ✓ preview_workflow  line-count  0.0s
WorkflowSmith> line-count is ready: maxwell-cli workflow run line-count -i file=...
```

Its tools (profile `WorkflowAuthoring`, no `bash`, nothing that runs a workflow):

- what there is to build with: `list_workflows`, `list_agents` (with the first line of each agent's
  instructions), `list_libraries`, `get_library`;
- authoring: `read_workflow`, `write_workflow`, `edit_workflow`;
- checking: `validate_workflow` (the same checks as before step 1, plus whether this version is
  approved) and `preview_workflow` (each step's task, arguments or command with example inputs;
  earlier results show as `<result of id>`).

Workflows go to the project's `.maxwell/workflows` (the default - they usually name the project's
files) or `~/.maxwell/workflows` when you ask. A workflow runs commands and agents unattended, so
**every write and edit shows you the file or the change and needs a yes** (`[d]` shows it; no
"always"). A project workflow you approved that way is approved to run - you saw exactly that file -
until it changes. A file that doesn't parse is refused before you're asked; a missing agent or
library is reported after writing, so WorkflowSmith can name what LibrarySmith or AgentSmith should
make next. Without a user to ask (`maxwell-cli work`), it refuses to write unless the session was
started with `--allow-all`.

## Tool discovery

Every tool an agent has loaded costs context on every request, and small local
models get worse at picking the right one as the list grows. So an agent
starts with only its **core** tools - for an ordinary agent, `read`, `bash`,
`edit`, `write` (plus whatever its skills provide) - and reaches everything
else through two meta-tools:

- `search_tools(query)` - describe what you need in a few words; returns the
  matching tools' descriptions, parameters, and a ready-to-copy example call.
  If nothing matches it lists the available tool names instead.
- `call_tool(name, arguments)` - runs a tool found that way, with an object of
  parameter values. Errors come back with the tool's expected parameters so the
  model can retry.

The agent's instructions get a short "Additional tools (on demand)" section
naming what's available (names only - schemas stay out of context until
searched), since a model won't search for a capability it doesn't know exists.
The search result stays in the conversation, so later turns call the tool
without searching again.

What's in the catalog: the task board tools and any tool a plugin registers
through `IPluginToolRegistry`. A tool's profile tools (e.g.
`SkillAuthoring`'s `validate_skill`) are core, not catalog: they're the point of
that agent. Hooks still see the real tool name and arguments for catalog tools
(`bash`, `create_task`, ...), not just `call_tool`.

### How tool search works

Matching is pluggable (`IToolSearchStrategy`); the default,
`LexicalToolSearchStrategy`, is keyword search with no model or network, so it's
instant and testable:

1. The query and each tool's text are split into words, lowercased, stripped of
   stopwords, and reduced to **Porter stems** - "delegating", "delegates" and
   "delegated" all match each other.
2. Each query word is weighted by how **distinctive** it is across the catalog
   (IDF): "task" is in every tool of a task board and says little; a word found in
   one tool says a lot.
3. A tool scores per matching word: **name** (x4), a single-word **keyword** (x3),
   **description** (x1).
4. **Decisive evidence** adds more: a query that is exactly a tool's name (returns
   just that tool); a multi-word keyword whose words are all in the query ("hand
   off"); or a **literal phrase** the query contains as written (below).
5. How many results come back depends on how sure the evidence is. With decisive
   evidence, only hits scoring at least **40%** of the best are kept, so one clear
   match isn't padded ("assign work to another agent" returns `create_task`
   alone). With only loose word overlap the query is **ambiguous**, so the bar
   drops to **25%** and plausible runners-up come back too: the agent reads each
   description and picks, and a wrong top-1 costs little when the right tool is also
   in the list.

**Hints.** A tool can declare two kinds of extra search signals
(`ToolSearchHints`), which is how the task board tools find each other's synonyms:

- `Keywords` - words that mean the tool ("delegate", "dispatch"). Stemmed, so
  inflections match.
- `Phrases` - **literal** phrases, matched as written: no stemming, no stopword
  removal, word order kept (case and punctuation ignored). They exist because
  stemming erases exactly what separates some requests: "tasks I created" (list
  them) and "create a task" (make one) are the same words to a stemmer. With
  `list_tasks` declaring the phrase "tasks i created" and `create_task` declaring
  "create a task", each query finds its tool.

A plugin declares hints when it registers a tool:

```csharp
public void ConfigureTools(IPluginToolRegistry tools) =>
    tools.Register(myTool, new ToolSearchHints
    {
        Keywords = ["hand off", "dispatch", "enqueue"],
        Phrases = ["jobs i created"],
    });
// or, for keywords only: tools.Register(myTool, ["hand off", "dispatch"]);
```

A tool's **name, description, and hints** are what get searched, so write them for
that: say what the tool is *for*, in the words someone would use to ask.

**Language.** Tool names, descriptions, and hints are English, and so are the
stemmer and stopwords, so agents are told (in the instructions section and in
`search_tools`' own description) to **write the query in English even when the
user writes in another language**. A query in another language mostly finds
nothing; the "no match" reply lists the available tool names and repeats the
English instruction. A multilingual embedding strategy would remove this
constraint.

**Limits.** It matches words, not meaning, and has no typo tolerance: a synonym
nobody listed (as a keyword or in a description) won't match. That's what hints are
for, and what an embedding-based strategy would address: implement
`IToolSearchStrategy` and pass it to `MaxwellSessionService`'s constructor. If a
strategy throws (say, its embedding server is down), search falls back to the
lexical one instead of leaving the agent with no way to find tools. The tests
(`LexicalToolSearchStrategyTests`) are a table of "what an agent might ask -> which
tool should come back" over the real task board tools; the same table is the fair
way to compare any other strategy.

### Why a proxy

Why a `call_tool` proxy instead of adding found tools to the live tool list:
the list is fixed when the agent is created, and changing it mid-run depends
on framework internals; the proxy works with any provider and model. The cost
is that the model passes arguments as a nested object instead of using native
function calling for that tool. If that's less reliable than loading everything
for a capable hosted model, turn discovery off per agent:

```json
{ "name": "Maxwell", "connection": "openai", "model": "gpt-5", "toolDiscovery": false }
```

## Plugins

Drop a folder under `{HomeDirectory}/.maxwell/plugins/` containing a
`plugin.json` and a compiled entry assembly:

```json
{
  "id": "maxwell-gemini",
  "version": "0.1.0",
  "entryAssembly": "Maxwell.Plugin.Gemini.dll"
}
```

The assembly should reference `Maxwell.Agents` and contain a public type
implementing `Maxwell.Agents.Plugins.IMaxwellPlugin`, with a public
parameterless constructor:

```csharp
public sealed class GeminiPlugin : IMaxwellPlugin
{
    public string Id => "maxwell-gemini";

    public void ConfigureProviders(IPluginProviderRegistry providers) =>
        providers.Register("Gemini", new GeminiAgentProvider());

    public void ConfigureTools(IPluginToolRegistry tools) { } // no extra tools
}
```

Each plugin loads into its own collectible `AssemblyLoadContext`, so its
private dependencies can't clash with Maxwell's or with another plugin's.
Registered providers become usable by setting `clientType` in
`connections.json` to whatever string the provider was registered under (e.g.
`"Gemini"`); registered tools are available to every agent through
[tool discovery](#tool-discovery) (`search_tools`/`call_tool`), alongside the
built-in read/bash/edit/write tools and each agent's own skills. A plugin
that fails to load (bad manifest, missing assembly, exception in its
`Configure*` methods) is skipped rather than stopping Maxwell from starting.

## Hooks

A plugin can also observe or intervene at specific points of a chat turn by
implementing `Maxwell.Agents.Hooks.IChatHook` and registering it in
`ConfigureHooks`:

```csharp
public sealed class AuditLogPlugin : IMaxwellPlugin
{
    public string Id => "maxwell-audit-log";

    public void ConfigureHooks(IPluginHookRegistry hooks) => hooks.Register(new AuditLogHook());
}

public sealed class AuditLogHook : IChatHook
{
    public Task OnBeforeToolCallAsync(ToolCallContext context, CancellationToken cancellationToken)
    {
        if (context.ToolName == "bash" && context.Arguments.TryGetValue("command", out var cmd)
            && cmd?.ToString()?.Contains("rm -rf") == true)
        {
            context.Block("bash commands containing 'rm -rf' are not allowed by policy.");
        }

        return Task.CompletedTask;
    }

    public Task OnTurnCompletedAsync(TurnCompletedContext context, CancellationToken cancellationToken)
    {
        Console.Error.WriteLine($"[{context.Session.SessionId}] {context.Usage?.TotalTokenCount} tokens");
        return Task.CompletedTask;
    }
}
```

Every method on `IChatHook` has a no-op default, so a hook only implements the
stage(s) it needs. The stages, in the order they fire for one user turn:

| Stage | When | Can it change the outcome? |
|---|---|---|
| `OnUserPromptAsync` | Before the message is sent to the model | Yes — rewrite `context.Prompt` |
| `OnBeforeToolCallAsync` | Immediately before a tool executes | Yes — mutate `context.Arguments`, or call `context.Block(reason)` to prevent execution |
| `OnAfterToolCallAsync` | Immediately after a tool executes (or throws) | Yes — set `context.Result` to redact/transform what the model sees, or recover from an exception |
| `OnResponseChunkAsync` | For each piece of streamed reply/reasoning text | No — observation only |
| `OnTurnCompletedAsync` | Once the full turn is assembled, before it's persisted | No — observation only |

`OnBeforeToolCallAsync`/`OnAfterToolCallAsync` are the only stages that can
actually stop a tool from running: they wrap the tool's real invocation
directly, whereas by the time a tool call is visible anywhere else it has
already executed. Multiple hooks run in registration order; for blocking, the
first hook to call `Block` wins.

Hooks run **before** the [permission](#permissions) check: a hook can block a call (the user
is never asked) or rewrite its arguments, and the permission rules then judge the call as
rewritten - the arguments that would actually run. A call the user refuses still reaches
`OnAfterToolCallAsync`, with the "Tool call blocked: ..." message as its result.

