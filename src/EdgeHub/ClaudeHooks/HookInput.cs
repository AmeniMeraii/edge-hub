using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace EdgeHub.ClaudeHooks;

/// <summary>
/// The few fields Edge Hub reads from a hook's input (<c>docs/formats/claude-code-hooks.md</c>). Any shape is taken:
/// a field of the wrong type is simply missing. Nothing else is read, <c>last_assistant_message</c> least of all.
/// </summary>
public sealed record HookInput(
    string? SessionId,
    string? TranscriptPath,
    string? Cwd,
    string? ToolName,
    JsonElement? ToolInput,
    string? NotificationType,
    string? EventName = null)
{
    public const string TooLong = "trop long pour être lu en entier sur la tablette";
    public const string Unreadable = "demande sans contenu lisible";

    /// <summary>Beyond this, another tool's input is cut on the card, so the tablet may not allow it.</summary>
    public const int MaxSummaryLength = 2000;

    /// <summary>Beyond this, a command is cut on the card, so the tablet may not allow it.</summary>
    public const int MaxCommandLength = 8000;

    /// <summary>Beyond this, the description is cut: written by the model, it never pushes the command out of sight.</summary>
    public const int MaxDescriptionLength = 300;

    /// <summary>
    /// What the hook asks to run or says it ran: a hash of the tool with its command, its file's path, or its whole
    /// input. <c>PermissionRequest</c> carries no <c>tool_use_id</c>, so this is how a request is known again when
    /// <c>PostToolUse</c> says its call ran. A hash, so that a waiting request keeps no second copy of a long input.
    /// Never shown.
    /// </summary>
    public string? Call
    {
        get
        {
            if (ToolName is null || ToolInput is not { } input)
            {
                return null;
            }

            string what = SensitiveRules.Text(input, "command") ?? SensitiveRules.Text(input, "file_path") ?? SensitiveRules.Text(input, "notebook_path") ?? input.GetRawText();
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ToolName}\n{what}")));
        }
    }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static HookInput From(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new HookInput(null, null, null, null, null, null, null);
        }

        return new HookInput(
            SensitiveRules.Text(root, "session_id"),
            SensitiveRules.Text(root, "transcript_path"),
            SensitiveRules.Text(root, "cwd"),
            SensitiveRules.Text(root, "tool_name"),
            root.TryGetProperty("tool_input", out JsonElement input) && input.ValueKind == JsonValueKind.Object ? input : null,
            SensitiveRules.Text(root, "notification_type"),
            SensitiveRules.Text(root, "hook_event_name"));
    }

    /// <summary>The card of a <c>PermissionRequest</c>: the command, or the file's path (never its content), or the whole input.</summary>
    public PermissionRequestInfo ToPermission(string session, SensitiveRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        string tool = ToolName ?? "?";
        string? folder = ProjectPaths.FolderName(Cwd);

        // A command too long to show whole cannot be allowed anyway: it is not judged, so that no input, however long,
        // keeps the rules busy.
        string? command = SensitiveRules.Text(ToolInput, "command");
        Sensitivity sensitivity = command is { Length: > MaxCommandLength } ? new Sensitivity(true, null) : rules.Check(ToolName, ToolInput, Cwd);

        if (command is not null)
        {
            string? description = SensitiveRules.Text(ToolInput, "description");
            if (description is not null && SensitiveRules.HasHiddenCharacters(description))
            {
                sensitivity = With(sensitivity, SensitiveRules.Hidden);
            }

            if (description is { Length: > MaxDescriptionLength })
            {
                description = description[..MaxDescriptionLength] + "…";
            }

            return command.Length <= MaxCommandLength
                ? Card(PermissionKind.Command, command, description, sensitivity)
                : Card(PermissionKind.Command, command[..MaxCommandLength] + "…", description, With(sensitivity, TooLong));
        }

        if ((SensitiveRules.Text(ToolInput, "file_path") ?? SensitiveRules.Text(ToolInput, "notebook_path")) is { } file)
        {
            return Card(PermissionKind.File, Shown(file), null, sensitivity);
        }

        if (ToolInput is not { } input)
        {
            return Card(PermissionKind.Other, "?", null, With(sensitivity, Unreadable));
        }

        string whole = JsonSerializer.Serialize(input, Compact);
        return whole.Length <= MaxSummaryLength
            ? Card(PermissionKind.Other, whole, null, sensitivity)
            : Card(PermissionKind.Other, whole[..MaxSummaryLength] + "…", null, With(sensitivity, TooLong));

        PermissionRequestInfo Card(PermissionKind kind, string summary, string? description, Sensitivity checks) =>
            new(session, tool, kind, summary, description, folder, checks.IsSensitive, checks.Reason, SessionId, Call);
    }

    /// <summary>A file of the project by its path in the project; any other by its full path.</summary>
    private string Shown(string file)
    {
        if (Cwd is null || ProjectPaths.Full(file, Cwd) is not { } full)
        {
            return file;
        }

        return ProjectPaths.IsInside(full, Cwd) ? Path.GetRelativePath(Path.GetFullPath(Cwd), full) : full;
    }

    /// <summary>One more reason. « hors de la liste » gives way to it: the card shows that one only alone.</summary>
    private static Sensitivity With(Sensitivity sensitivity, string reason) =>
        new(true, sensitivity.Reason is null || sensitivity.Reason.StartsWith(SensitiveRules.NotListed, StringComparison.Ordinal) ? reason : $"{sensitivity.Reason}, {reason}");
}
