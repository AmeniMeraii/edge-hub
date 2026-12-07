# Claude Code hooks: observed requests

Edge Hub receives five Claude Code hooks over HTTP (`integrations/claude-code/hooks/`): `PermissionRequest`, `Notification` and `Stop`, and, to know that a question was answered Yes on the PC, `PostToolUse` and `PostToolUseFailure`. This page records what the [hooks documentation](https://code.claude.com/docs/en/hooks) says and what was **observed on real requests**, captured to design phase 4c and then deleted: Claude Code 2.1 in November 2026 (two sessions, one in `auto` permission mode and one in `default`), and Claude Code 2.1.337 in December 2026 (one session in a terminal, in `default` mode, with questions answered on the PC).

All examples on this page are invented.

## Transport

- Claude Code POSTs the hook's input as JSON (`Content-Type: application/json`). The headers seen were `Accept`, `Accept-Encoding`, `Connection`, `Content-Length`, `Content-Type`, `Host`, `User-Agent`, plus the `Authorization` header set in the hook's configuration.
- A **2xx answer with an empty body means « no decision »**: Claude Code goes on as without the hook, and asks as usual. So do a non-2xx answer, a refused connection and a timeout (non-blocking errors). Edge Hub therefore never needs to answer to let Claude Code ask on the PC.
- A 2xx answer with a JSON body is read as the hook's output (below).
- Hook settings are picked up by a running session; a hook configured in `.claude/settings.local.json` only applies to sessions of that project.

## Fields common to every hook

| Field | Example | Used by Edge Hub |
|---|---|---|
| `hook_event_name` | `PermissionRequest`, `Notification`, `Stop`, `PostToolUse` | which hook it is |
| `session_id` | `0f1e2d3c-…` | ties the request to a session, for its name |
| `transcript_path` | path of the session's `.jsonl` | to find the session's name; never shown |
| `cwd` | `C:\Users\demo\repo\bookshelf` | the folder shown on the card (`Notification` has it too) |
| `prompt_id`, `scratchpad_dir`, `effort` (`{"level": "high"}`) | | no |
| `permission_mode` | `default`, `auto`, `acceptEdits`… | no (absent from `Notification`) |

## PermissionRequest

Sent when Claude Code needs a permission decision, that is when it would show a permission question. A session in `auto` mode, or a command already allowed by the user's rules, sends none: read-only commands such as `whoami` or an allowed `dotnet --list-sdks` went through without a request, while writing a file or `mkdir` sent one.

```json
{
  "hook_event_name": "PermissionRequest",
  "session_id": "0f1e2d3c-…",
  "cwd": "C:\\Users\\demo\\repo\\bookshelf",
  "permission_mode": "default",
  "tool_name": "PowerShell",
  "tool_input": { "command": "mkdir exports", "description": "Create the exports folder" },
  "permission_suggestions": [
    { "type": "addDirectories", "directories": ["C:\\Users\\demo\\repo\\bookshelf"], "destination": "session" },
    { "type": "setMode", "mode": "acceptEdits", "destination": "session" }
  ]
}
```

- **Shell commands**: `tool_name` is `PowerShell` on this PC (`Bash` elsewhere), `tool_input` has `command` and `description` (written by the model).
- **Files**: `tool_name` `Write` had `tool_input` `file_path` and `content` (the whole file). `Edit` and the others were not observed; the reader must take any tool.
- `permission_suggestions` are the « always allow » choices Claude Code would offer. Edge Hub does not use them: the tablet answers for this request only.
- A `Notification` of type `permission_prompt` followed **6 seconds** after each request, while the hook was still waiting.

**Answering.** From the documentation:

```json
{ "hookSpecificOutput": { "hookEventName": "PermissionRequest", "decision": { "behavior": "allow" } } }
{ "hookSpecificOutput": { "hookEventName": "PermissionRequest", "decision": { "behavior": "deny", "message": "Refusé depuis la tablette" } } }
```

The user's `deny` rules still win over a hook that allows. `updatedInput` and `updatedPermissions` exist but are never sent by Edge Hub.

**While the hook waits**, the VS Code extension showed a waiting message (November 2026). In a terminal (December 2026), the usual question is shown at the same time, and the first answer decides. A **No** or Escape in the terminal ends the hook's request at once (seen three times): the card leaves the tablet. A **Yes** does **not**: Claude Code runs the command and leaves the request open until the service answers (seen four times, a request still open 57 seconds after its command had run). The service cannot learn a Yes from the request itself: it learns it from `PostToolUse`, below.

## What a session sends around a question

Observed in a terminal, in `default` mode, one command per prompt:

| On the PC | Hooks, in order |
|---|---|
| A command that needs no permission | `UserPromptSubmit`, `PreToolUse`, `PostToolUse`, `PostToolBatch`, `Stop` |
| A question answered Yes | `UserPromptSubmit`, `PreToolUse`, `PermissionRequest` (about 50 ms later), `PostToolUse` once the command **ends**, `PostToolBatch`, `Stop` |
| A question answered No, or left with Escape | `UserPromptSubmit`, `PreToolUse`, `PermissionRequest`, whose request Claude Code ends at the answer, then **no hook**: no `PermissionDenied`, no `PostToolUseFailure`, no `Stop`. The next one is the next prompt's `UserPromptSubmit` |
| `/exit` | `SessionEnd`, without a `UserPromptSubmit` |

- `PreToolUse` and `PostToolUse` carry a `tool_use_id`; `PermissionRequest` does not. The three carry the same `tool_name` and the same `tool_input`, which is how Edge Hub knows a request again when its call has run.
- `PostToolUse` came when the command ended, 20 seconds after `PreToolUse` for a command of 20 seconds: no hook is sent when a question is answered, nor when the command starts.
- A `Notification` of type `permission_prompt` came 6 seconds after a question still unanswered, not after one answered sooner.
- A `SubagentStop` with the session's own `session_id`, an `agent_id` and an empty `agent_type` followed some `Stop` by two seconds. Edge Hub receives neither it, nor `PreToolUse`, `PostToolBatch`, `UserPromptSubmit` (which carries the prompt) and `SessionEnd` (`reason`: `prompt_input_exit`).

## PostToolUse, PostToolUseFailure

```json
{
  "hook_event_name": "PostToolUse",
  "session_id": "0f1e2d3c-…",
  "cwd": "C:\\Users\\demo\\repo\\bookshelf",
  "permission_mode": "default",
  "tool_name": "PowerShell",
  "tool_input": { "command": "mkdir exports", "description": "Create the exports folder" },
  "tool_response": { "stdout": "…", "stderr": "", "interrupted": false, "isImage": false },
  "tool_use_id": "toolu_…",
  "duration_ms": 812
}
```

Sent after every call of a tool, allowed by a rule, on the PC or on the tablet. `PostToolUseFailure` was not observed; the documentation gives it `error` and `is_interrupt` in place of `tool_response`. Edge Hub reads `hook_event_name`, `session_id`, `tool_name` and, in `tool_input`, the command, the file path or the whole input; never `tool_response`, and nothing at all while no request waits. Its answer is always empty (a JSON answer could add context to the session): a 2xx, or 413 for a body larger than 4 MB read while a request waits.

## Notification

```json
{ "hook_event_name": "Notification", "session_id": "0f1e2d3c-…", "cwd": "C:\\Users\\demo\\repo\\bookshelf",
  "notification_type": "idle_prompt", "message": "Claude is waiting for your input" }
```

Observed types: `idle_prompt` (« Claude is waiting for your input », a minute after a turn ends) and `permission_prompt` (« Claude needs your permission »). The documentation lists more (`agent_needs_input`, `agent_completed`, `elicitation_dialog`…). No `title` was sent. The answer is ignored.

## Stop

Sent at the end of each turn, but not after a turn cut short by a No or Escape to a question. Besides the common fields: `stop_hook_active` (`false`), `background_tasks` (a list), `session_crons` (a list), and `last_assistant_message`, the text of Claude's last answer.

- Edge Hub never reads, shows, keeps or logs `last_assistant_message`.
- A `Stop` hook can keep Claude going (`{"decision": "block", …}`): Edge Hub always answers an empty 2xx.

## Privacy

A permission request carries the full command, or the full content of a file being written, and the session's paths; `PostToolUse` carries the output of every call as well, which Edge Hub never reads. Edge Hub shows the tablet the command, the file path (never its content), the whole input of any other tool (an MCP server's, say; cut at 2000 characters, and then sensitive), the folder's name and the session's name, keeps nothing of them on disk except its log of the decisions taken from the tablet (`decisions.log`), and its own log only names the tool and the outcome, never the command.
