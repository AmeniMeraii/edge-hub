# Claude Code hooks (optional)

`settings.example.json` holds the `hooks` block that sends Claude Code's permission requests, its notifications and the end of each call of a tool to Edge Hub, so that requests can be answered from the tablet.

It only matters once the tablet reaches the service (`Server:ListenOnNetwork` and a firewall rule, see below and `appsettings.example.json`). Until a screen is open on another device, every request gets no decision at once and Claude Code asks on the PC as usual.

## Install

1. Make the hooks' token, in your own terminal: `dotnet run --project src/EdgeHub -- --new-hook-token` (or `EdgeHub.exe --new-hook-token`). It prints the token and the hash to keep on the PC.
2. Keep the hash as the command says (`ClaudeCode:HookTokenHash`, in user secrets or `appsettings.Local.json`), then restart Edge Hub: the hooks' settings are only read when it starts.
3. Merge the `hooks` block into your existing `%USERPROFILE%\.claude\settings.json`, with the token in place of `<hook token from --new-hook-token>` in every `Authorization` header (five). Do not replace the file. If Edge Hub listens on another port than 5080 (`Server:Port`), change every address too. Claude Code picks the hooks up in the sessions already open.

If Edge Hub is stopped, if no screen is open and visible on another device than the PC, or if nobody answers on the tablet in time, Claude Code asks on the PC as usual (terminal or VS Code): the service never decides on its own.

## Two tokens

The hooks' token sits in a file every agent on the PC can read, so it only lets a caller on the PC post to `/hooks/claude/*`. Answering a request needs the tablet's own token. Otherwise an agent could approve its own request:

- the PC keeps only a hash of the tablet's token. The token itself is shown once, by `--new-token` and outside Claude Code, and then lives only in the tablet's cookie: never in a config file, a log or a Claude Code session;
- Allow and Refuse are refused when they come from one of the PC's own addresses, or from a network of its virtual adapters (WSL, Hyper-V, Docker): the tablet is never the PC. The address is the connection's own: a proxy header (`X-Forwarded-For`) is never read, even with `ASPNETCORE_FORWARDEDHEADERS_ENABLED`. « Répondre sur le PC » is accepted from anywhere: it only hands the question back;
- `ClaudeCode:TabletAddresses` can name the tablet's address (a fixed address set on the router): then only it may Allow or Refuse, and only its screen makes a request wait;
- the service refuses to start when the two hashes are the same, and a hook coming from another device is answered 404;
- the tokens, the rules and the tablet's addresses are read once, when the service starts, and the screen's files are served from the service's own assembly: a settings file or a page changed while it runs, by an agent say, changes nothing until it is built and started again. A request that would change the service's own folder is sensitive.

**Open the tablet's page by the PC's IPv4 address** (`http://192.168.x.y:5080/?k=…`), not by a network name that may lead to a link-local IPv6 address (`fe80::…`): the firewall rule for the local subnet and `ClaudeCode:TabletAddresses` speak of IPv4 addresses.

**Firewall.** Open the port for the home network only. A rule for the « Private » profile also opens it to every other network in that profile, such as a VPN like Tailscale, whose devices would all count as « another device »: limit the rule to the local subnet, or set `ClaudeCode:TabletAddresses`.

**Set `ClaudeCode:TabletAddresses` when you can.** A screen opened on the PC with `?k=` leaves the tablet's token in that browser, where a program of the PC could read it and answer through another device of the network; a virtual machine bridged to the home network has an address of its own. With the tablet's address set, neither can decide. One limit: a Hyper-V external switch (or WSL in bridged mode) puts the PC's home network adapter among the virtual ones, so that the whole home network counts as the PC and the tablet cannot decide at all.

## What Edge Hub receives and keeps

Every hook sends the session id, the path of its transcript and the working folder. A permission request also sends the tool input (for `Write`, the whole file content; for a shell command, the full command), and `Stop` sends the last assistant message. `PostToolUse` and `PostToolUseFailure` send, after every call of a tool, its input and its output. Of these, Edge Hub reads the hook's name, the session id, the tool's name and its command, file path or input, to know a waiting request again, and only while one waits: the output is never read, shown, forwarded or logged. The observed format is in [`docs/formats/claude-code-hooks.md`](../../../docs/formats/claude-code-hooks.md).

- Permission cards show the command in full (up to 8000 characters; beyond, the card is cut and sensitive), the description Claude Code gives it (cut at 300 characters; with invisible characters, the request is sensitive), the working folder's name and the session's name (its `/rename`, else its title, else its folder). For a file, they show its path, never its content; for another tool, its whole input, up to 2000 characters. At most 10 requests wait at once; beyond, Claude Code asks on the PC, the tablet says « a besoin de toi » and the service's log « trop de demandes en attente ».
- `ExitPlanMode` and `AskUserQuestion` never make a card: approving a plan or answering a question is not a permission, they stay on the PC.
- Notices: `Stop` (the end of each turn) and the notification `agent_completed` become « a fini »; the notifications `idle_prompt`, `agent_needs_input`, `elicitation_dialog` and `permission_prompt` become « a besoin de toi », except a `permission_prompt` for a request already waiting on the tablet. A request left without an answer in time also becomes « a besoin de toi ». Other notification types are ignored. Notices are kept in memory for an hour, 20 at most. The last assistant message is never read, shown, forwarded or logged.
- Each decision taken on the tablet (allowed, refused, handed back to the PC) adds one line to `%LOCALAPPDATA%\EdgeHub\decisions.log` (`ClaudeCode:DecisionsFolder`): time, decision, session, folder, tool and command, file path or the other tool's input; a decision Claude Code no longer waited for says so. Nothing else of a request is written on disk, and the service's log only names the tool and the outcome.

## Sensitive requests

The tablet cannot allow a request whose card is red: it only offers to refuse or to answer on the PC.

**The tablet only allows the commands of its list.** A shell can always disguise a command (piped into an interpreter, code in hexadecimal, git configured through the environment), so the tablet does not try to tell every dangerous command: it knows the ordinary ones, each with the options that run nothing else. Anything else is red, and the card says « À répondre sur le PC » with the command it does not know (cut at 40 characters). Every command of a chain (`&&`, `||`, `;`, `|`, line breaks) must be in the list. The default list:

- git: `status`, `diff`, `log`, `show`, `add`, `commit -m` or `-am` (a message is required), `push` to `origin` or `upstream`, written so (with `-u`, `--tags`, `--follow-tags`, `--dry-run` before the remote; never forced nor deleting; red when a folder of the project bears that name, which git would take for the remote), `pull` and `fetch` from them, `checkout -b`, `switch` and `switch -c` (never `-B` nor `-C`, which reset a branch), `stash` (but `drop` and `clear`), `restore --staged`, `branch` (and `-d`), `merge`, `rm` and `mv` (without `-r` or `-f`), `tag` (without `-f` or `-d`), `rev-parse`, `remote -v`. No option before the subcommand (`git -C`, `git -c`, `--config-env`);
- .NET: `dotnet build`, `test`, `restore`, `clean`, `run`, `format`, `pack` with their ordinary options only (`-c`, `-f`, `-v`, `--no-build`, `--no-restore`, `--project`, `-p:Configuration=…`, and for `test` `--filter`, `--logger console` or `trx`; what follows `--` only for `run` and `test`), never a property that runs a program (`-p:PreBuildEvent=`), a response file (`@x.rsp`), a package source, a logger or test adapter of yours, nor a `.cs`, `.proj` or `.dll` named to run (a folder that holds one is built, as a project's own); `dotnet add` or `remove package` and `reference`, `dotnet sln`, `dotnet list package`, `dotnet --version`;
- npm and GitHub: `npm install` (a package of the registry by its name, `@scope/name` and a version included; never global, from another registry, a folder, a GitHub repository or an address), `ci`, `test`, `start`, `run` (with what follows `--` going to the project's script), `uninstall`, `ls`, `outdated`; `npx tsc`, `eslint`, `prettier`, `vitest`, `jest`, `playwright test` with the options that load no module nor configuration; `gh pr create`, `view`, `status`, `checks`, `list`, `gh run` and `gh issue` `list` or `view`;
- folders, reading and showing: `mkdir`, `New-Item -ItemType Directory`, `cd` to a folder, `ls`, `cat`, `Get-Content`, `Get-ChildItem`, `Test-Path`, `grep`, `Select-String`, `echo`, and as filters `tail`, `head`, `Select-Object -First`, `-Last`, `-ExpandProperty`, `ConvertFrom-Json`, `sort`, `wc`.

A command may end with `2>&1`, `> /dev/null` or `> file`. Claude Code's message of `git commit -m`, `git stash push -m` and `gh pr create --title` or `--body` is read as a plain message: in Bash a heredoc whose end word is `'EOF'` (`"$(cat <<'EOF' … EOF)"`), whatever it holds; in PowerShell a literal here-string (`@'…'@`) that holds no `"` and does not end with `\`, which Windows PowerShell 5.1 would pass on as more arguments (it also ends a here-string at a typographic quote). Neither expands nor runs anything. Anywhere else, the same text is read as it is. For the same reason, a quoted text that ends with `\`, or a single-quoted one that holds a `"`, is not in the list's commands.

`ClaudeCode:TabletCommands` adds commands to the list: regular expressions, each for a whole command, case ignored (see `appsettings.example.json`). To keep a listed command off the tablet, give it a rule in `ClaudeCode:SensitiveCommands`.

**The list's limit.** A build, the tests, an install or `npm run` run the project's code, and a package installed by its name, or added with `dotnet add package`, runs its own. A file written from the tablet (its card shows the path, not the content) and then run by `npm test` or `dotnet test` runs, as it would if allowed on the PC. A script run by name (`node tools/x.js`, `.\tools\check.ps1`, `dotnet run x.cs`) is not in the list.

Only Claude Code's shell and file tools (`Bash`, `PowerShell`, `Write`, `Edit`, `MultiEdit`, `NotebookEdit`, `Read`, `Glob`, `Grep`) can be allowed from the tablet. Any other tool (an MCP server's, `WebFetch`, `WebSearch`) is never; its card still says when its input reaches outside the project.

**A listed command must also be read at a glance.** A command that holds any of `` ` `` `^` `$` `%` `(` `)` `{` `}` `[` `]` `*` `?` `<` `!`, a lone `&`, typographic quotes, a carriage return alone (it ends a statement in PowerShell, and shows as nothing), `@name` in PowerShell (it spreads a variable's items as arguments), or `\` outside PowerShell (an escape in Bash and cmd) is red, and the card names the signs that the tablet does not read. Past 16 changes of folder in one command, the folders are not followed and the request is red.

A listed command is also sensitive when, its quotes removed, its line continuations joined, its dashes made plain and its commas read as spaces, it matches a rule of `ClaudeCode:SensitiveCommands`. The default rules: `git push --force` (and `-f`, `--force-with-lease`, `+branch`), `git push --mirror`, `--delete` or `:branch`, `git reset --hard`, `git clean -f`, `git checkout -- .`, `git restore` (but `--staged` alone), `git branch -D` or `-f`, `git stash drop` or `clear`, the commands that rewrite history (`reflog expire`, `gc --prune`, `update-ref -d`, `filter-branch`, `filter-repo`), and recursive deletes (`rm -r`, `Remove-Item -Recurse`, `del /s`, `rmdir /s`, `Get-ChildItem -Recurse | Remove-Item`, `robocopy /MIR`, `find -delete`, `rimraf`). Git's abbreviations (`--ha`) count. A list in the settings replaces these rules.

Whatever the list, a request is also sensitive when it:

- touches a `.git`, `.claude`, `.vscode`, `.husky` or `.githooks` folder, a file that makes git or Claude Code run a program later (`.mcp.json`, `lefthook.yml`, `.pre-commit-config.yaml`), the Edge Hub service's own folder, or a file the service is built with (`Directory.Build.props`, `global.json`, `NuGet.config`… in its folder or above), by a file tool or in a command (`> .mcp.json`), and also through a short name (`GIT~1`, `DIRECT~1.PRO`);
- changes git's configuration (`git config` but `--get` and `--list`, `git -c`), defines an alias (`Set-Alias`, `alias`, `doskey`), or settings kept outside the project (`setx`, `user-secrets`, `ASPNETCORE_…`, `DOTNET_…`, the service's `ClaudeCode`, `Security` and `Server` sections);
- pipes into a command that writes, moves, deletes or runs (`… | Set-Content`, `| xargs`, `| tee`): the files it touches are not on the card;
- reaches outside the working folder: an absolute path elsewhere (`C:\…`, `/`, `/c/…` and `/Users` in Git Bash, `\\server\…`, `//server/…`), `..` going up, `~`, `cd` elsewhere (each `cd` read from where the previous one led), a variable such as `%USERPROFILE%`;
- comes from a session whose folder is not a full path, is a drive's root, your profile or one of its parents, or a `.git` folder;
- touches the registry (`regedit` too), runs an encoded command (`-EncodedCommand`, `/enc`) or a text as code (`Invoke-Expression`), holds invisible characters (or blank-looking ones such as U+3164), or runs outside Claude Code's sandbox (`dangerouslyDisableSandbox`).

In doubt (a path it cannot read, an input too long to show whole, which is then not judged at all), a request is sensitive. A red card is only a request answered on the PC. `dotnet ef` or `curl` can join the list through `ClaudeCode:TabletCommands`; a clean build (`rm -rf bin obj`) stays red by its rule, and `git log --format=%h` or a search with `*.cs` by their signs. A session opened in a wide folder that is not your profile (`Documents`) takes it whole as its project. A function of your PowerShell profile that bears a listed command's name cannot be seen from the card.

## Timeouts

A request waits for the tablet `ClaudeCode:PermissionTimeoutSeconds` (60 seconds by default). The permission hook's own `timeout` is 75 seconds: keep it above that setting if you change it. A request also stops waiting when no screen of another device has stayed connected for 10 seconds (the tablet asleep, or its page in the background): Claude Code then asks on the PC. A tablet back within 30 seconds of that shows « a besoin de toi »; later, the notice is only in the meetings page's list. While the PC is silent, a card keeps its place with its buttons off, and leaves after 15 seconds. If Claude Code stops waiting first, or the service stops, the card leaves the tablet and Claude Code gets no decision at once.

## A question answered on the PC

In a terminal, Claude Code shows its question on the PC while the card waits on the tablet: whoever answers first decides. What Claude Code does with the hook's request then depends on the answer (observed with Claude Code 2.1.337):

- a No, or Escape: Claude Code ends the request, and the card leaves the tablet at once;
- a Yes: Claude Code runs the command and leaves the request open. Edge Hub learns the answer when the command ends (`PostToolUse`; `PostToolUseFailure` for a command that failed, by the documentation): its card leaves. Claude Code names no call in a permission request, so the card is the session's oldest with the same tool and the same command, file path or input. The end of the turn (`Stop`) takes away any card the session still has.

Either way the card simply leaves: the tablet shows no notice, the service's log says « répondue sur le PC » for a Yes, and nothing goes to `decisions.log`, since the tablet decided nothing. A command allowed on the tablet ends with a `PostToolUse` too: that one is expected (for an hour at most, or until the end of the turn) and takes no other card away.

`PostToolUse` comes after every call of a tool, with its output. While no request waits and no allowed command is still running, Edge Hub answers it without reading it.

The limits, since Claude Code says nothing at the moment of a Yes:

- a long command accepted on the PC keeps its card until it ends, or until the wait is over, when the tablet says « a besoin de toi »; meanwhile the card's buttons still work, and a decision pressed on it is logged as taken on the tablet;
- a `PostToolUse` larger than 4 MB (a very long output) is refused, as any hook is: its card stays until the end of the turn, or of the wait;
- of two requests of one session for the same command, or the same file, that wait at once, the first that ends after a Yes on the PC takes the older card away, whichever it was.
