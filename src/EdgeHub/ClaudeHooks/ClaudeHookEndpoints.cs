using System.Text.Json;
using System.Text.Json.Serialization;
using EdgeHub.ClaudeSessions;
using EdgeHub.Security;
using EdgeHub.Streaming;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace EdgeHub.ClaudeHooks;

/// <summary>
/// The routes Claude Code's hooks call (PLAN 4.7), and the tablet's answers. A hook is taken from the PC only, with its
/// own token. An answer comes from the screen with the tablet's cookie, and Allow and Refuse never from the PC. Whatever
/// goes wrong, Claude Code gets no decision and asks on the PC as usual: the service never decides on its own.
/// </summary>
public static partial class ClaudeHookEndpoints
{
    public const string RefusedMessage = "Refusé depuis la tablette";

    /// <summary>A Write request carries the whole file: 4 MB is plenty, and beyond it Claude Code simply asks on the PC.</summary>
    private const long MaxHookBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions AnswerJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A request waits no longer once no screen of another device has been connected for this long (the tablet asleep):
    /// long enough for a screen to come back from a short switch.
    /// </summary>
    public static readonly TimeSpan NoScreenGrace = TimeSpan.FromSeconds(10);

    /// <summary>Tools whose « allow » would mean something else than a permission (approve a plan, skip a question): always on the PC.</summary>
    private static readonly HashSet<string> PcOnlyTools = new(StringComparer.OrdinalIgnoreCase) { "ExitPlanMode", "AskUserQuestion" };

    public static IEndpointRouteBuilder MapClaudeHooks(this IEndpointRouteBuilder app)
    {
        var limit = new RequestSizeLimitAttribute(MaxHookBytes);
        app.MapPost("/hooks/claude/permission", PermissionAsync).WithMetadata(limit);
        app.MapPost("/hooks/claude/notification", NotificationAsync).WithMetadata(limit);
        app.MapPost("/hooks/claude/stop", StopAsync).WithMetadata(limit);
        app.MapPost("/hooks/claude/tool", ToolAsync).WithMetadata(limit);
        app.MapGet("/api/claude/pending", ([FromServices] ClaudeDesk desk) => desk.Snapshot());
        app.MapPost("/api/claude/pending/{id}/{answer}", Answer);
        return app;
    }

    /// <summary>« No decision »: an empty 200, after which Claude Code asks on the PC.</summary>
    private static IResult NoDecision => TypedResults.Ok();

    private static async Task<IResult> PermissionAsync(
        HttpContext context,
        [FromServices] HookSettings settings,
        [FromServices] ClaudeDesk desk,
        [FromServices] LiveStateHub hub,
        [FromServices] IClaudeSessionReader sessions,
        [FromServices] IHostApplicationLifetime lifetime,
        [FromServices] TimeProvider time,
        [FromServices] ILoggerFactory loggers)
    {
        if (Refusal(context, settings) is { } refusal)
        {
            return refusal;
        }

        (JsonDocument? body, IResult? unreadable) = await ReadAsync(context.Request).ConfigureAwait(false);
        using (body)
        {
            if (body is null)
            {
                return unreadable!;
            }

            HookInput input = HookInput.From(body.RootElement);
            ILogger logger = loggers.CreateLogger(typeof(ClaudeHookEndpoints));
            if (input.ToolName is { } tool && PcOnlyTools.Contains(tool))
            {
                LogPermission(logger, tool, "réservée au PC");
                return NoDecision;
            }

            if (hub.ScreensElsewhere == 0)
            {
                LogPermission(logger, input.ToolName ?? "?", "aucun écran connecté, question posée sur le PC");
                return NoDecision;
            }

            PermissionRequestInfo request = input.ToPermission(sessions.NameOf(input.TranscriptPath, input.Cwd), settings.Rules);

            // Claude Code stops waiting, the service stops, or no tablet is left (asleep): no decision at once.
            using var nobodyThere = new CancellationTokenSource();
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping, nobodyThere.Token);
            Verdict? verdict;
            bool full = false;
            bool onPc = false;
            using (hub.CancelWhenNoScreenElsewhere(NoScreenGrace, time, nobodyThere))
            {
                verdict = await desk.AskAsync(request, settings.Wait, waiting.Token, whenFull: () => full = true, whenAnsweredOnPc: () => onPc = true).ConfigureAwait(false);
            }

            bool gaveUp = context.RequestAborted.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested;
            if (verdict is null && !gaveUp && !onPc)
            {
                // Its time is up, the tablet left, or too many requests wait: the question goes back to the PC, and the
                // tablet says so.
                desk.Notify(NoticeKind.NeedsYou, request.Session);
            }

            LogPermission(logger, request.Tool, verdict switch
            {
                Verdict.Allow => "autorisée depuis la tablette",
                Verdict.Deny => "refusée depuis la tablette",
                Verdict.OnPc => "renvoyée au PC depuis la tablette",
                _ when onPc => "répondue sur le PC",
                _ when context.RequestAborted.IsCancellationRequested => "Claude Code n'attend plus",
                _ when gaveUp => "service arrêté, question posée sur le PC",
                _ when full => "trop de demandes en attente, question posée sur le PC",
                _ when nobodyThere.IsCancellationRequested => "plus d'écran sur un autre appareil, question posée sur le PC",
                _ => "pas de réponse à temps, question posée sur le PC",
            });

            return verdict switch
            {
                Verdict.Allow => Decision("allow"),
                Verdict.Deny => Decision("deny", RefusedMessage),
                _ => NoDecision,
            };
        }
    }

    private static async Task<IResult> NotificationAsync(
        HttpContext context,
        [FromServices] HookSettings settings,
        [FromServices] ClaudeDesk desk,
        [FromServices] IClaudeSessionReader sessions)
    {
        if (Refusal(context, settings) is { } refusal)
        {
            return refusal;
        }

        (JsonDocument? body, IResult? unreadable) = await ReadAsync(context.Request).ConfigureAwait(false);
        using (body)
        {
            if (body is null)
            {
                return unreadable!;
            }

            HookInput input = HookInput.From(body.RootElement);
            NoticeKind? kind = input.NotificationType switch
            {
                // Sent a few seconds after each request: the card already says it.
                "permission_prompt" when desk.IsAsking(input.SessionId) => null,
                "permission_prompt" or "idle_prompt" or "agent_needs_input" or "elicitation_dialog" => NoticeKind.NeedsYou,
                "agent_completed" => NoticeKind.Done,
                _ => null,
            };
            if (kind is { } notice)
            {
                desk.Notify(notice, sessions.NameOf(input.TranscriptPath, input.Cwd));
            }

            return NoDecision;
        }
    }

    /// <summary>The end of a turn. Always an empty answer: any other could keep Claude Code going.</summary>
    private static async Task<IResult> StopAsync(
        HttpContext context,
        [FromServices] HookSettings settings,
        [FromServices] ClaudeDesk desk,
        [FromServices] IClaudeSessionReader sessions)
    {
        if (Refusal(context, settings) is { } refusal)
        {
            return refusal;
        }

        (JsonDocument? body, IResult? unreadable) = await ReadAsync(context.Request).ConfigureAwait(false);
        using (body)
        {
            if (body is null)
            {
                return unreadable!;
            }

            // last_assistant_message is never read.
            HookInput input = HookInput.From(body.RootElement);
            if (input.EventName is "Stop")
            {
                // The turn is over: a question of this session answered on the PC waits no more. Not for a subagent's
                // end, which says nothing of the session's own question.
                desk.AnsweredOnPc(input.SessionId);
            }

            desk.Notify(NoticeKind.Done, sessions.NameOf(input.TranscriptPath, input.Cwd));
            return NoDecision;
        }
    }

    /// <summary>
    /// The end of a call of a tool (<c>PostToolUse</c>, <c>PostToolUseFailure</c>). In a terminal Claude Code asks on
    /// the PC while the tablet's card waits, and a Yes given there does not end the hook's request: the call that ran
    /// is what tells that its card may leave. Any other hook changes nothing, <c>PreToolUse</c> least of all: it comes
    /// before the question. Always an empty answer.
    /// </summary>
    private static async Task<IResult> ToolAsync(HttpContext context, [FromServices] HookSettings settings, [FromServices] ClaudeDesk desk)
    {
        if (Refusal(context, settings) is { } refusal)
        {
            return refusal;
        }

        // It comes after every call of every session, with the call's output: with no card to take away, nothing of
        // it is read.
        if (desk.IsIdle)
        {
            return NoDecision;
        }

        (JsonDocument? body, IResult? unreadable) = await ReadAsync(context.Request).ConfigureAwait(false);
        using (body)
        {
            if (body is null)
            {
                return unreadable!;
            }

            // tool_response is never read.
            HookInput input = HookInput.From(body.RootElement);
            if (input.EventName is "PostToolUse" or "PostToolUseFailure" && input.Call is { } call)
            {
                desk.AnsweredOnPc(input.SessionId, call);
            }

            return NoDecision;
        }
    }

    private static IResult Answer(string id, string answer, HttpContext context, [FromServices] ClaudeDesk desk, [FromServices] HookSettings settings)
    {
        Verdict? verdict = answer switch
        {
            "allow" => Verdict.Allow,
            "deny" => Verdict.Deny,
            "pc" => Verdict.OnPc,
            _ => null,
        };
        if (verdict is not { } chosen)
        {
            return TypedResults.NotFound();
        }

        // Anything running on the PC could press Allow: only another device may decide, the tablet's when it is set.
        if (chosen != Verdict.OnPc && !ThisPc.MayDecide(context.Connection, settings.Tablets))
        {
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
        }

        return desk.Answer(id, chosen) switch
        {
            AnswerResult.Done => TypedResults.NoContent(),
            AnswerResult.NotAllowed => TypedResults.Conflict(),
            _ => TypedResults.NotFound(),
        };
    }

    /// <summary>404 when the hooks are off or the call comes from another device, 401 without the hooks' token.</summary>
    private static IResult? Refusal(HttpContext context, HookSettings settings)
    {
        if (string.IsNullOrEmpty(settings.TokenHash) || !ThisPc.IsSurelyTheCaller(context.Connection))
        {
            return TypedResults.NotFound();
        }

        const string Scheme = "Bearer ";
        string header = context.Request.Headers.Authorization.ToString();
        string? presented = header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? header[Scheme.Length..].Trim() : null;
        return AccessToken.Matches(presented, settings.TokenHash) ? null : TypedResults.Unauthorized();
    }

    private static async Task<(JsonDocument? Body, IResult? Unreadable)> ReadAsync(HttpRequest request)
    {
        try
        {
            return (await JsonDocument.ParseAsync(request.Body, default, request.HttpContext.RequestAborted).ConfigureAwait(false), null);
        }
        catch (JsonException)
        {
            return (null, TypedResults.BadRequest());
        }
        catch (BadHttpRequestException e)
        {
            // Larger than allowed (413), or cut off.
            return (null, TypedResults.StatusCode(e.StatusCode));
        }
    }

    private static JsonHttpResult<HookAnswer> Decision(string behavior, string? message = null) =>
        TypedResults.Json(new HookAnswer(new HookOutput("PermissionRequest", new HookDecision(behavior, message))), AnswerJson);

    // Never the command: the log file is not the place for it.
    [LoggerMessage(Level = LogLevel.Information, Message = "Demande d'autorisation de Claude Code ({Tool}) : {Outcome}")]
    private static partial void LogPermission(ILogger logger, string tool, string outcome);

    private sealed record HookAnswer(HookOutput HookSpecificOutput);

    private sealed record HookOutput(string HookEventName, HookDecision Decision);

    private sealed record HookDecision(
        string Behavior,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);
}
