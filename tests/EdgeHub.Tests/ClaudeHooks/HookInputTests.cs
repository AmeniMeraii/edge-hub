using System.Text.Json;
using EdgeHub.ClaudeHooks;

namespace EdgeHub.Tests.ClaudeHooks;

/// <summary>Hook inputs shaped as observed in <c>docs/formats/claude-code-hooks.md</c>; every value is invented.</summary>
public sealed class HookInputTests
{
    private const string Project = @"C:\Users\demo\repo\bookshelf";

    private static readonly SensitiveRules Rules = new(SensitiveRules.Defaults);

    private static HookInput Read(object body) => HookInput.From(JsonSerializer.SerializeToElement(body));

    private static PermissionRequestInfo Permission(string tool, object toolInput) =>
        Read(new
        {
            hook_event_name = "PermissionRequest",
            session_id = "0f1e2d3c",
            transcript_path = @"C:\Users\demo\.claude\projects\C--Users-demo-repo-bookshelf\0f1e2d3c.jsonl",
            cwd = Project,
            permission_mode = "default",
            tool_name = tool,
            tool_input = toolInput,
        }).ToPermission("DEMO-101", Rules);

    [Fact]
    public void Reads_the_fields_common_to_every_hook()
    {
        HookInput input = Read(new
        {
            hook_event_name = "Notification",
            session_id = "0f1e2d3c",
            transcript_path = @"C:\t\0f1e2d3c.jsonl",
            cwd = Project,
            notification_type = "idle_prompt",
            message = "Claude is waiting for your input",
        });

        Assert.Equal(("0f1e2d3c", @"C:\t\0f1e2d3c.jsonl", Project, "idle_prompt"), (input.SessionId, input.TranscriptPath, input.Cwd, input.NotificationType));
    }

    [Fact]
    public void Reads_which_hook_it_is()
    {
        Assert.Equal("PostToolUse", Read(new { hook_event_name = "PostToolUse", session_id = "0f1e2d3c" }).EventName);
        Assert.Null(Read(new { hook_event_name = 7 }).EventName);
    }

    [Fact]
    public void A_command_is_known_again_by_its_tool_and_its_text_once_it_has_run()
    {
        // PermissionRequest has no tool_use_id: the request and the PostToolUse of the same call share the tool and its input.
        HookInput asked = Read(new
        {
            hook_event_name = "PermissionRequest",
            session_id = "0f1e2d3c",
            cwd = Project,
            tool_name = "PowerShell",
            tool_input = new { command = "git push origin main", description = "Push the branch" },
            permission_suggestions = new object[] { new { type = "setMode", mode = "acceptEdits", destination = "session" } },
        });
        HookInput ran = Read(new
        {
            hook_event_name = "PostToolUse",
            session_id = "0f1e2d3c",
            cwd = Project,
            tool_name = "PowerShell",
            tool_input = new { command = "git push origin main", description = "Push the branch" },
            tool_response = new { stdout = "Everything up-to-date", stderr = "", interrupted = false },
            tool_use_id = "toolu_demo",
            duration_ms = 812,
        });

        // SHA-256 of « PowerShell », a line feed and the command: the text itself is not kept.
        const string Push = "cd1b28a0d3fe594c68261e77d6ec43837bdc80acaae62bee041ab4a9e3e9f194";
        Assert.Equal(Push, asked.Call);
        Assert.Equal(Push, ran.Call);
        Assert.Equal(Push, asked.ToPermission("DEMO-101", Rules).Call);
        Assert.NotEqual(Push, Read(new { tool_name = "Bash", tool_input = new { command = "git push origin main" } }).Call);
        Assert.NotEqual(Push, Read(new { tool_name = "PowerShell", tool_input = new { command = "git push origin main " } }).Call);
    }

    [Fact]
    public void A_file_is_known_again_by_its_path_never_by_its_content()
    {
        HookInput asked = Read(new { tool_name = "Write", cwd = Project, tool_input = new { file_path = Project + @"\notes.md", content = "# Notes" } });

        // SHA-256 of the tool, a line feed and the path.
        Assert.Equal("6da2dff902295c03fac97d297ffb3f249300117e5192a0c9e3b892a9f476d985", asked.Call);
        Assert.Equal("6dfa78e80c1024d9274e6c905ac0d0814523666956d60a40aaf5695ccf9cce66", Read(new { tool_name = "NotebookEdit", tool_input = new { notebook_path = @"C:\t\draft.ipynb", new_source = "x = 1" } }).Call);
    }

    [Fact]
    public void Another_tool_is_known_again_by_its_whole_input()
    {
        HookInput asked = Read(new { tool_name = "WebFetch", tool_input = new { url = "https://example.com", prompt = "Summarize" } });

        // SHA-256 of the tool, a line feed and the input as it was sent.
        Assert.Equal("5fa9a474645fbd3e2af6c8dfbe41c61226b7eb7859040b76fdd3dce49e6c0353", asked.Call);
    }

    [Fact]
    public void What_names_a_call_stays_small_however_long_its_command()
    {
        // Kept with each waiting request: a command of megabytes must not be kept twice.
        HookInput asked = Read(new { tool_name = "PowerShell", tool_input = new { command = "echo " + new string('a', 3_000_000) } });

        Assert.Equal(64, asked.Call?.Length);
    }

    [Fact]
    public void A_hook_without_a_tool_or_without_an_input_names_no_call()
    {
        Assert.Null(Read(new { session_id = "0f1e2d3c" }).Call);
        Assert.Null(Read(new { tool_name = "PowerShell" }).Call);
        Assert.Null(Read(new { tool_input = new { command = "mkdir exports" } }).Call);
    }

    [Fact]
    public void Takes_any_shape_without_failing()
    {
        HookInput input = HookInput.From(JsonSerializer.SerializeToElement(new object[] { 1, "two" }));
        Assert.Null(input.SessionId);

        input = Read(new { session_id = 12, cwd = new { path = Project }, tool_input = "mkdir x" });
        Assert.Equal((null, null, null), (input.SessionId, input.Cwd, (JsonElement?)input.ToolInput));
    }

    [Fact]
    public void A_shell_command_shows_the_command_and_its_description()
    {
        PermissionRequestInfo request = Permission("PowerShell", new { command = "git push origin main", description = "Push the branch" });

        Assert.Equal(
            ("DEMO-101", "PowerShell", PermissionKind.Command, "git push origin main", "Push the branch", "bookshelf", false, (string?)null, "0f1e2d3c"),
            (request.Session, request.Tool, request.Kind, request.Summary, request.Description, request.Folder, request.Sensitive, request.Reason, request.SessionId));
    }

    [Fact]
    public void A_long_description_is_cut_and_the_command_stays_whole()
    {
        PermissionRequestInfo request = Permission("PowerShell", new { command = "git status", description = new string('d', 1000) });

        Assert.Equal(new string('d', HookInput.MaxDescriptionLength) + "…", request.Description);
        Assert.Equal(("git status", false), (request.Summary, request.Sensitive));
    }

    [Fact]
    public void Another_reason_replaces_the_one_of_the_tablets_list()
    {
        // The card names the command off the list only when nothing else says why: it would read the reason as a command.
        string description = "Seed" + (char)0x200B + " the books";
        Assert.Equal(SensitiveRules.Hidden, Permission("Bash", new { command = "node tools/seed-books.js", description }).Reason);
        Assert.Equal(HookInput.TooLong, Permission("mcp__demo__create_issue", new { body = new string('x', 3000) }).Reason);
    }

    [Fact]
    public void A_description_with_invisible_characters_makes_the_request_sensitive()
    {
        string description = "Push" + (char)0x202E + " the branch";

        PermissionRequestInfo request = Permission("PowerShell", new { command = "git status", description });

        Assert.Equal((true, SensitiveRules.Hidden), (request.Sensitive, request.Reason));
    }

    [Fact]
    public void A_risky_command_comes_with_its_reason()
    {
        PermissionRequestInfo request = Permission("Bash", new { command = "git push --force" });

        Assert.True(request.Sensitive);
        Assert.Equal("push forcé", request.Reason);
    }

    [Fact]
    public void A_file_shows_its_path_in_the_project_never_its_content()
    {
        PermissionRequestInfo request = Permission("Write", new { file_path = $@"{Project}\src\Export.cs", content = "class Export {}" });

        Assert.Equal((PermissionKind.File, @"src\Export.cs", (string?)null, false), (request.Kind, request.Summary, request.Description, request.Sensitive));
    }

    [Fact]
    public void A_file_outside_the_project_shows_its_full_path()
    {
        PermissionRequestInfo request = Permission("Edit", new { file_path = @"C:\Users\demo\.claude\settings.json", old_string = "a", new_string = "b" });

        Assert.Equal((PermissionKind.File, @"C:\Users\demo\.claude\settings.json", true), (request.Kind, request.Summary, request.Sensitive));
    }

    [Fact]
    public void Another_tool_shows_its_whole_input()
    {
        PermissionRequestInfo request = Permission("WebFetch", new { url = "https://example.test/doc", prompt = "Résume" });

        Assert.Equal((PermissionKind.Other, """{"url":"https://example.test/doc","prompt":"Résume"}""", true), (request.Kind, request.Summary, request.Sensitive));
        Assert.Equal($"{SensitiveRules.NotListed} : WebFetch", request.Reason);
    }

    [Fact]
    public void An_input_too_long_to_show_whole_cannot_be_allowed_from_the_tablet()
    {
        PermissionRequestInfo request = Permission("mcp__demo__save", new { text = new string('x', 3000) });

        Assert.Equal(2001, request.Summary.Length);
        Assert.EndsWith("…", request.Summary, StringComparison.Ordinal);
        Assert.True(request.Sensitive);
        Assert.EndsWith(HookInput.TooLong, request.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_command_too_long_to_show_whole_cannot_be_allowed_from_the_tablet()
    {
        // Beyond the length the card shows, the command is not judged at all: what is cut is not read either.
        PermissionRequestInfo request = Permission("PowerShell", new { command = "git push --force " + new string('x', 9000) });

        Assert.Equal(HookInput.MaxCommandLength + 1, request.Summary.Length);
        Assert.True(request.Sensitive);
        Assert.Equal(HookInput.TooLong, request.Reason);
    }

    [Fact]
    public void A_request_without_tool_or_input_still_makes_a_card()
    {
        PermissionRequestInfo request = Read(new { session_id = "s" }).ToPermission("Claude Code", Rules);

        Assert.Equal(("?", PermissionKind.Other, "?", (string?)null, true), (request.Tool, request.Kind, request.Summary, request.Folder, request.Sensitive));
    }
}
