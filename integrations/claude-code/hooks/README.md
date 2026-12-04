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
- Allow and Refuse are refused when they come from one of the PC's own addresses, or from a network of its virtual adapters (WSL, Hyper-V, Docker): the tablet is never the PC. « Répondre sur le PC » is accepted from anywhere: it only hands the question back;
- `ClaudeCode:TabletAddresses` can name the tablet's address (a fixed address set on the router): then only it may Allow or Refuse, and only its screen makes a request wait;
- the service refuses to start when the two hashes are the same, and a hook coming from another device is answered 404;
- the tokens, the rules and the tablet's addresses are read once, when the service starts, and the screen's files are served from the service's own assembly: a settings file or a page changed while it runs, by an agent say, changes nothing until it is built and started again. A request that would change the service's own folder is sensitive.

**Firewall.** Open the port for the home network only. A rule for the « Private » profile also opens it to every other network in that profile, such as a VPN like Tailscale, whose devices would all count as « another device »: limit the rule to the local subnet, or set `ClaudeCode:TabletAddresses`.

## What Edge Hub receives and keeps

Every hook sends the session id, the path of its transcript and the working folder. A permission request also sends the tool input (for `Write`, the whole file content; for a shell command, the full command), and `Stop` sends the last assistant message. The observed format is in [`docs/formats/claude-code-hooks.md`](../../../docs/formats/claude-code-hooks.md).

- Permission cards show the command in full (up to 8000 characters; beyond, the card is cut and sensitive), the working folder's name and the session's name (its `/rename`, else its title, else its folder). For a file, they show its path, never its content; for another tool, its whole input, up to 2000 characters. At most 10 requests wait at once; beyond, Claude Code asks on the PC.
- `ExitPlanMode` and `AskUserQuestion` never make a card: approving a plan or answering a question is not a permission, they stay on the PC.
- Notices: `Stop` (the end of each turn) and the notification `agent_completed` become « a fini »; the notifications `idle_prompt`, `agent_needs_input`, `elicitation_dialog` and `permission_prompt` become « a besoin de toi », except a `permission_prompt` for a request already waiting on the tablet. A request left without an answer in time also becomes « a besoin de toi ». Other notification types are ignored. Notices are kept in memory for an hour, 20 at most. The last assistant message is never read, shown, forwarded or logged.
- Each decision taken on the tablet (allowed, refused, handed back to the PC) adds one line to `%LOCALAPPDATA%\EdgeHub\decisions.log` (`ClaudeCode:DecisionsFolder`): time, decision, session, folder, tool and command, file path or the other tool's input; a decision Claude Code no longer waited for says so. Nothing else of a request is written on disk, and the service's log only names the tool and the outcome.

## Sensitive requests

The tablet cannot allow a request whose card is red: it only offers to refuse or to answer on the PC. A command is sensitive when, once its quotes are removed, its line continuations joined and its dashes made plain, it matches a rule of `ClaudeCode:SensitiveCommands`. The default rules: `git push --force` (and `-f`, `--force-with-lease`, `+branch`), `git push --mirror`, `--delete` or `:branch`, `git reset --hard`, `git clean -f`, and recursive deletes (`rm -r`, `Remove-Item -Recurse`, `del /s`, `rmdir /s`, `Get-ChildItem -Recurse | Remove-Item`, `robocopy /MIR`, `find -delete`). Git's abbreviations (`--ha`) count. A list in the settings replaces these rules.

Whatever the list, a request is also sensitive when it:

- touches a `.git`, `.claude`, `.vscode` or `.husky` folder (also through a short name such as `GIT~1`), or the Edge Hub service's own folder;
- reaches outside the working folder: an absolute path elsewhere, `..` going up, `~`, `cd` elsewhere, a variable such as `%USERPROFILE%`, `$env:APPDATA` or `$PROFILE`;
- comes from a session whose folder is a drive's root, your profile or one of its parents, or a `.git` folder;
- touches the registry, runs an encoded command (`-EncodedCommand`) or a text as code (`Invoke-Expression`), holds invisible characters, or runs outside Claude Code's sandbox (`dangerouslyDisableSandbox`).

In doubt (a path it cannot read, an input too long to show whole), a request is sensitive. A few ordinary commands come out sensitive too, such as a search for a text that looks like a path (`rg "/api/x"`): the card is then red, and the request is allowed on the PC.

## Timeouts

A request waits for the tablet `ClaudeCode:PermissionTimeoutSeconds` (60 seconds by default). The permission hook's own `timeout` is 75 seconds: keep it above that setting if you change it. If Claude Code stops waiting first (the question answered on the PC), or the service stops, the card leaves the tablet and Claude Code gets no decision.
