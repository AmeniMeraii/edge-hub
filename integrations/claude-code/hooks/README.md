# Claude Code hooks (optional)

`settings.example.json` holds the `hooks` block that sends Claude Code's permission requests and notifications to Edge Hub, so they can be answered from the tablet.

It only matters once the tablet reaches the service (`Server:ListenOnNetwork` and a firewall rule, see below and `appsettings.example.json`). Until a screen is open on another device, every request gets no decision at once and Claude Code asks on the PC as usual.

## Install

1. Make the hooks' token, in your own terminal: `dotnet run --project src/EdgeHub -- --new-hook-token` (or `EdgeHub.exe --new-hook-token`). It prints the token and the hash to keep on the PC.
2. Keep the hash as the command says (`ClaudeCode:HookTokenHash`, in user secrets or `appsettings.Local.json`), then restart Edge Hub: the hooks' settings are only read when it starts.
3. Merge the `hooks` block into your existing `%USERPROFILE%\.claude\settings.json`, with the token in place of `<hook token from --new-hook-token>` in the three `Authorization` headers. Do not replace the file. If Edge Hub listens on another port than 5080 (`Server:Port`), change the three addresses too. Claude Code picks the hooks up in the sessions already open.

If Edge Hub is stopped, if no screen is open and visible on another device than the PC, or if nobody answers on the tablet in time, Claude Code asks on the PC as usual (terminal or VS Code): the service never decides on its own.

## Two tokens

The hooks' token sits in a file every agent on the PC can read, so it only lets a caller on the PC post to `/hooks/claude/*`. Answering a request needs the tablet's own token. Otherwise an agent could approve its own request:

- the PC keeps only a hash of the tablet's token. The token itself is shown once, by `--new-token` and outside Claude Code, and then lives only in the tablet's cookie: never in a config file, a log or a Claude Code session;
- Allow and Refuse are refused when they come from one of the PC's own addresses, or from a network of its virtual adapters (WSL, Hyper-V, Docker): the tablet is never the PC. The address is the connection's own: a proxy header (`X-Forwarded-For`) is never read, even with `ASPNETCORE_FORWARDEDHEADERS_ENABLED`. « Répondre sur le PC » is accepted from anywhere: it only hands the question back;
- `ClaudeCode:TabletAddresses` can name the tablet's address (a fixed address set on the router): then only it may Allow or Refuse, and only its screen makes a request wait;
- the service refuses to start when the two hashes are the same, and a hook coming from another device is answered 404;
- the tokens, the rules and the tablet's addresses are read once, when the service starts, and the screen's files are served from the service's own assembly: a settings file or a page changed while it runs, by an agent say, changes nothing until it is built and started again. A request that would change the service's own folder is sensitive.

**Firewall.** Open the port for the home network only. A rule for the « Private » profile also opens it to every other network in that profile, such as a VPN like Tailscale, whose devices would all count as « another device »: limit the rule to the local subnet, or set `ClaudeCode:TabletAddresses`.

**Set `ClaudeCode:TabletAddresses` when you can.** A screen opened on the PC with `?k=` leaves the tablet's token in that browser, where a program of the PC could read it and answer through another device of the network; a virtual machine bridged to the home network has an address of its own. With the tablet's address set, neither can decide. One limit: a Hyper-V external switch (or WSL in bridged mode) puts the PC's home network adapter among the virtual ones, so that the whole home network counts as the PC and the tablet cannot decide at all.

## What Edge Hub receives and keeps

Every hook sends the session id, the path of its transcript and the working folder. A permission request also sends the tool input (for `Write`, the whole file content; for a shell command, the full command), and `Stop` sends the last assistant message. The observed format is in [`docs/formats/claude-code-hooks.md`](../../../docs/formats/claude-code-hooks.md).

- Permission cards show the command in full (up to 8000 characters; beyond, the card is cut and sensitive), the description Claude Code gives it (cut at 300 characters; with invisible characters, the request is sensitive), the working folder's name and the session's name (its `/rename`, else its title, else its folder). For a file, they show its path, never its content; for another tool, its whole input, up to 2000 characters. At most 10 requests wait at once; beyond, Claude Code asks on the PC.
- `ExitPlanMode` and `AskUserQuestion` never make a card: approving a plan or answering a question is not a permission, they stay on the PC.
- Notices: `Stop` (the end of each turn) and the notification `agent_completed` become « a fini »; the notifications `idle_prompt`, `agent_needs_input`, `elicitation_dialog` and `permission_prompt` become « a besoin de toi », except a `permission_prompt` for a request already waiting on the tablet. A request left without an answer in time also becomes « a besoin de toi ». Other notification types are ignored. Notices are kept in memory for an hour, 20 at most. The last assistant message is never read, shown, forwarded or logged.
- Each decision taken on the tablet (allowed, refused, handed back to the PC) adds one line to `%LOCALAPPDATA%\EdgeHub\decisions.log` (`ClaudeCode:DecisionsFolder`): time, decision, session, folder, tool and command, file path or the other tool's input; a decision Claude Code no longer waited for says so. Nothing else of a request is written on disk, and the service's log only names the tool and the outcome.

## Sensitive requests

The tablet cannot allow a request whose card is red: it only offers to refuse or to answer on the PC.

**The tablet only allows the commands of its list.** A shell can always disguise a command (piped into an interpreter, code in hexadecimal, git configured through the environment), so the tablet does not try to tell every dangerous command: it knows the ordinary ones, and everything else is red, with « hors de la liste de la tablette » and the command's first word. Every command of a chain (`&&`, `||`, `;`, `|`, line breaks) must be in the list. The default list:

- git: `status`, `diff`, `log`, `show`, `add`, `commit -m`, `push` (to a remote's name, with `-u`, `--tags`, `--follow-tags`, `--dry-run`, never forced nor deleting), `checkout -b`, `switch` and `switch -c`, `pull`, `fetch`, `stash` (but `drop` and `clear`), `restore --staged`, `branch` (and `-d`), `merge`. No option before the subcommand (`git -C`, `git -c`, `--config-env`);
- .NET, npm and GitHub: `dotnet build`, `test`, `restore`, `clean`, `run`, `format`, `pack`, `dotnet add` or `remove package`, `npm install`, `ci`, `test`, `start`, `run`, `npx tsc`, `eslint`, `prettier`, `vitest`, `jest`, `gh pr create`, `view`, `status`, `checks`, `list`;
- folders and reading: `mkdir`, `New-Item -ItemType Directory`, `cd` to a folder, `ls`, `cat`, `Get-Content`, `Get-ChildItem`, `grep`, `Select-String`, and as filters `tail`, `head`, `Select-Object -First` or `-Last`, `sort`, `wc`.

A command may end with `2>&1`, `> /dev/null` or `> file`. Claude Code's commit messages are read as a plain message, whatever they hold: a Bash heredoc whose end word is quoted (`"$(cat <<'EOF' … EOF)"`) and a PowerShell literal here-string (`@'…'@`) neither expand nor run anything. `ClaudeCode:TabletCommands` replaces the list: regular expressions, each for a whole command, case ignored (see `appsettings.example.json`).

**The list's limit.** A build, the tests, an install or `npm run` run the project's code. A file written from the tablet (its card shows the path, not the content) and then run by `npm test` or `dotnet test` runs, as it would if allowed on the PC. A script run by name (`node tools/x.js`, `.\tools\check.ps1`) is not in the list.

Other tools than Claude Code's own (an MCP server's, `WebFetch`) are never allowed from the tablet; their card still says when their input reaches outside the project.

**A listed command must also be read at a glance.** A command that holds any of `` ` `` `^` `$` `%` `(` `)` `{` `}` `[` `]` `*` `?` `<` `!`, a lone `&`, typographic quotes, or `\` outside PowerShell (an escape in Bash and cmd) is red, and the card names the signs.

A listed command is also sensitive when, its quotes removed, its line continuations joined, its dashes made plain and its commas read as spaces, it matches a rule of `ClaudeCode:SensitiveCommands`. The default rules: `git push --force` (and `-f`, `--force-with-lease`, `+branch`), `git push --mirror`, `--delete` or `:branch`, `git reset --hard`, `git clean -f`, `git checkout -- .`, `git restore` (but `--staged` alone), `git branch -D` or `-f`, `git stash drop` or `clear`, the commands that rewrite history (`reflog expire`, `gc --prune`, `update-ref -d`, `filter-branch`, `filter-repo`), and recursive deletes (`rm -r`, `Remove-Item -Recurse`, `del /s`, `rmdir /s`, `Get-ChildItem -Recurse | Remove-Item`, `robocopy /MIR`, `find -delete`, `rimraf`). Git's abbreviations (`--ha`) count. A list in the settings replaces these rules.

Whatever the list, a request is also sensitive when it:

- touches a `.git`, `.claude`, `.vscode`, `.husky` or `.githooks` folder (also through a short name such as `GIT~1`), a file that makes git or Claude Code run a program later (`.mcp.json`, `lefthook.yml`, `.pre-commit-config.yaml`), the Edge Hub service's own folder, or a file the service is built with (`Directory.Build.props`, `global.json`, `NuGet.config`… in its folder or above);
- changes git's configuration (`git config` but `--get` and `--list`, `git -c`), defines an alias (`Set-Alias`, `alias`, `doskey`), or settings kept outside the project (`setx`, `user-secrets`, `ASPNETCORE_…`, `DOTNET_…`, the service's `ClaudeCode`, `Security` and `Server` sections);
- pipes into a command that writes, moves, deletes or runs (`… | Set-Content`, `| xargs`, `| tee`): the files it touches are not on the card;
- reaches outside the working folder: an absolute path elsewhere (`C:\…`, `/c/…` and `/Users` in Git Bash, `\\server\…`, `//server/…`), `..` going up, `~`, `cd` elsewhere (each `cd` read from where the previous one led), a variable such as `%USERPROFILE%`;
- comes from a session whose folder is not a full path, is a drive's root, your profile or one of its parents, or a `.git` folder;
- touches the registry (`regedit` too), runs an encoded command (`-EncodedCommand`, `/enc`) or a text as code (`Invoke-Expression`), holds invisible characters (or blank-looking ones such as U+3164), or runs outside Claude Code's sandbox (`dangerouslyDisableSandbox`).

In doubt (a path it cannot read, an input too long to show whole), a request is sensitive. A red card is only a request answered on the PC: a clean build (`rm -rf bin obj`), `git log --format=%h`, `dotnet ef`, `curl` or a search with `*.cs` are, unless you add them to the list. A session opened in a wide folder that is not your profile (`Documents`) takes it whole as its project. An alias that git or PowerShell already knows (`git p` for `push --force`, a function of your PowerShell profile) cannot be seen from the card.

## Timeouts

A request waits for the tablet `ClaudeCode:PermissionTimeoutSeconds` (60 seconds by default). The permission hook's own `timeout` is 75 seconds: keep it above that setting if you change it. A request also stops waiting when no screen of another device has stayed connected for 10 seconds (the tablet asleep, or its page in the background): Claude Code then asks on the PC, and the tablet says « a besoin de toi » when it comes back. If Claude Code stops waiting first (the question answered on the PC), or the service stops, the card leaves the tablet and Claude Code gets no decision.
