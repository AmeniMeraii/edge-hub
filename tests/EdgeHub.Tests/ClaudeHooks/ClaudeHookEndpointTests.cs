using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using EdgeHub.ClaudeHooks;
using EdgeHub.Security;
using EdgeHub.Streaming;
using EdgeHub.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EdgeHub.Tests.ClaudeHooks;

/// <summary>
/// The hooks as Claude Code calls them (<c>docs/formats/claude-code-hooks.md</c>), and the tablet's answers. The tablet
/// is another device of the home network; the hooks come from the PC. Every value is invented.
/// </summary>
public sealed class ClaudeHookEndpointTests(ClaudeHookEndpointTests.HookFactory factory) : IClassFixture<ClaudeHookEndpointTests.HookFactory>
{
    public const string HookToken = "hook-token-for-the-tests-0123456789-abcdefgh";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public class HookFactory : EdgeHubFactory
    {
        internal LogCollector Logs { get; } = new();

        protected virtual string? Tablet => null;

        protected override IReadOnlyDictionary<string, string?> ExtraSettings
        {
            get
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ClaudeCode:HookTokenHash"] = AccessToken.HashOf(HookToken),
                    ["ClaudeCode:PermissionTimeoutSeconds"] = "30",
                };
                if (Tablet is { } tablet)
                {
                    settings["ClaudeCode:TabletAddresses:0"] = tablet;
                }

                return settings;
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        }
    }

    /// <summary>A service whose clock only moves when the test says so.</summary>
    public sealed class ManualClockFactory : HookFactory
    {
        internal ManualTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(Clock));
        }
    }

    /// <summary>A service told the tablet's address (<c>ClaudeCode:TabletAddresses</c>).</summary>
    public sealed class OneTabletFactory : HookFactory
    {
        protected override string? Tablet => TestRemoteAddress.Tablet;
    }

    /// <summary>A service that trusts proxy headers, as <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED=true</c> makes it.</summary>
    public sealed class ForwardedHeadersFactory : HookFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("FORWARDEDHEADERS_ENABLED", "true");
        }
    }

    /// <summary>Another device of the network, which is not the tablet.</summary>
    private const string OtherDevice = "192.0.2.51";

    private static object Permission(string command, string folder = "bookshelf", string session = "s-permission") => new
    {
        hook_event_name = "PermissionRequest",
        session_id = session,
        transcript_path = $@"C:\Users\demo\.claude\projects\C--Users-demo-repo-{folder}\{session}.jsonl",
        cwd = $@"C:\Users\demo\repo\{folder}",
        permission_mode = "default",
        tool_name = "PowerShell",
        tool_input = new { command, description = "Invented" },
        permission_suggestions = new[] { new { type = "setMode", mode = "acceptEdits", destination = "session" } },
    };

    private static object Notification(string type, string folder, string session = "s-notification") => new
    {
        hook_event_name = "Notification",
        session_id = session,
        cwd = $@"C:\Users\demo\repo\{folder}",
        notification_type = type,
        message = "Claude is waiting for your input",
    };

    /// <summary>What a session sends after a call of a tool (<c>PostToolUse</c>), or any other hook of that session.</summary>
    private static Dictionary<string, object?> After(string? hook, string session, string? command = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["transcript_path"] = $@"C:\Users\demo\.claude\projects\C--Users-demo-repo-bookshelf\{session}.jsonl",
            ["cwd"] = @"C:\Users\demo\repo\bookshelf",
            ["permission_mode"] = "default",
        };
        if (hook is not null)
        {
            body["hook_event_name"] = hook;
        }

        if (command is not null)
        {
            body["tool_name"] = "PowerShell";
            body["tool_input"] = new { command, description = "Invented" };
            body["tool_response"] = new { stdout = "done", stderr = "", interrupted = false };
            body["tool_use_id"] = "toolu_demo";
            body["duration_ms"] = 812;
        }

        return body;
    }

    private static async Task<HttpStatusCode> ToolAsync(EdgeHubFactory server, object body, string? token = HookToken, string? from = null)
    {
        using HttpResponseMessage response = await server.CreateClient().SendAsync(Hook("/hooks/claude/tool", body, token, from), Ct);
        if (response.IsSuccessStatusCode)
        {
            // Always empty: any other answer could change what Claude Code does next.
            Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
        }

        return response.StatusCode;
    }

    private static HttpRequestMessage Hook(string path, object body, string? token = HookToken, string? from = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (from is not null)
        {
            request.Headers.Add(TestRemoteAddress.Header, from);
        }

        return request;
    }

    private static HttpRequestMessage FromTheTablet(HttpMethod method, string path, string? from = TestRemoteAddress.Tablet)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", $"{AccessTokenMiddleware.CookieName}={EdgeHubFactory.Token}");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (from is not null)
        {
            request.Headers.Add(TestRemoteAddress.Header, from);
        }

        return request;
    }

    private Task<HttpStatusCode> AnswerAsync(string id, string answer, string? from = TestRemoteAddress.Tablet) => AnswerAsync(factory, id, answer, from);

    private static async Task<HttpStatusCode> AnswerAsync(EdgeHubFactory server, string id, string answer, string? from = TestRemoteAddress.Tablet)
    {
        using HttpRequestMessage request = FromTheTablet(HttpMethod.Post, $"/api/claude/pending/{id}/{answer}", from);
        using HttpResponseMessage response = await server.CreateClient().SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static async Task<JsonElement> DeskAsync(EdgeHubFactory server)
    {
        using HttpRequestMessage request = FromTheTablet(HttpMethod.Get, "/api/claude/pending");
        using HttpResponseMessage response = await server.CreateClient().SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    /// <summary>The card of this command once it waits on the tablet.</summary>
    private static async Task<JsonElement> CardAsync(EdgeHubFactory server, string summary)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            foreach (JsonElement card in (await DeskAsync(server)).GetProperty("pending").EnumerateArray())
            {
                if (card.GetProperty("summary").GetString() == summary)
                {
                    return card;
                }
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<bool> HasCardAsync(EdgeHubFactory server, string summary) =>
        (await DeskAsync(server)).GetProperty("pending").EnumerateArray().Any(c => c.GetProperty("summary").GetString() == summary);

    private static async Task<string> EmptyAnswerAsync(Task<HttpResponseMessage> hook)
    {
        // Bounded: a hook that never answers fails the test instead of hanging it.
        using HttpResponseMessage response = await hook.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    [Fact]
    public async Task The_hooks_are_off_without_their_token_hash()
    {
        await using var server = new EdgeHubFactory();
        foreach (string path in new[] { "/hooks/claude/permission", "/hooks/claude/notification", "/hooks/claude/stop", "/hooks/claude/tool" })
        {
            using HttpResponseMessage response = await server.CreateClient().SendAsync(Hook(path, Permission("mkdir exports")), Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-the-hook-token")]
    [InlineData(EdgeHubFactory.Token)]
    public async Task A_hook_without_its_token_is_refused(string? token)
    {
        using HttpResponseMessage response = await factory.CreateClient().SendAsync(Hook("/hooks/claude/stop", new { session_id = "s" }, token), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_hook_from_another_device_is_not_found_even_with_its_token()
    {
        using HttpResponseMessage response = await factory.CreateClient().SendAsync(Hook("/hooks/claude/stop", new { session_id = "s" }, from: TestRemoteAddress.Tablet), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task An_unreadable_hook_is_a_bad_request()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/claude/permission") { Content = new StringContent("{not json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HookToken);

        using HttpResponseMessage response = await factory.CreateClient().SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_screen_on_another_device_claude_code_asks_on_the_pc_at_once()
    {
        await using var server = new HookFactory();
        await using Screen onThePc = await Screen.OpenAsync(server, from: null);

        // At once: well before the 30 seconds a card would wait.
        string body = await EmptyAnswerAsync(server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir alone")), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal("", body);
        Assert.False(await HasCardAsync(server, "mkdir alone"));
    }

    [Fact]
    public async Task The_tablet_allows_a_command_and_claude_code_goes_on()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("git push origin main")), Ct);

        JsonElement card = await CardAsync(factory, "git push origin main");
        Assert.Equal(("bookshelf", "bookshelf", "PowerShell", "Command", "Invented", false), (
            card.GetProperty("session").GetString(),
            card.GetProperty("folder").GetString(),
            card.GetProperty("tool").GetString(),
            card.GetProperty("kind").GetString(),
            card.GetProperty("description").GetString(),
            card.GetProperty("sensitive").GetBoolean()));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(card.GetProperty("id").GetString()!, "allow"));

        using HttpResponseMessage response = await hook.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        JsonElement output = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PermissionRequest", output.GetProperty("hookEventName").GetString());
        Assert.Equal("allow", output.GetProperty("decision").GetProperty("behavior").GetString());
        Assert.False(output.GetProperty("decision").TryGetProperty("message", out _));
        Assert.False(await HasCardAsync(factory, "git push origin main"));
    }

    [Fact]
    public async Task The_tablet_refuses_a_command()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir refused")), Ct);

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync((await CardAsync(factory, "mkdir refused")).GetProperty("id").GetString()!, "deny"));

        using HttpResponseMessage response = await hook.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        JsonElement decision = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("hookSpecificOutput").GetProperty("decision");
        Assert.Equal(("deny", "Refusé depuis la tablette"), (decision.GetProperty("behavior").GetString(), decision.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task Allow_and_deny_are_refused_from_the_pc_which_can_only_hand_the_question_back()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir from-pc")), Ct);
        string id = (await CardAsync(factory, "mkdir from-pc")).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, await AnswerAsync(id, "allow", from: null));
        Assert.Equal(HttpStatusCode.Forbidden, await AnswerAsync(id, "deny", from: "127.0.0.1"));
        Assert.Equal(HttpStatusCode.Forbidden, await AnswerAsync(id, "allow", from: "::1"));
        Assert.True(await HasCardAsync(factory, "mkdir from-pc"));

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(id, "pc", from: null));
        Assert.Equal("", await EmptyAnswerAsync(hook));
    }

    [Fact]
    public async Task A_sensitive_command_cannot_be_allowed_from_the_tablet()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("git push --force")), Ct);
        JsonElement card = await CardAsync(factory, "git push --force");
        Assert.Equal((true, "push forcé"), (card.GetProperty("sensitive").GetBoolean(), card.GetProperty("reason").GetString()));
        string id = card.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(id, "allow"));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(id, "pc"));

        Assert.Equal("", await EmptyAnswerAsync(hook));
    }

    [Theory]
    [InlineData("no-such-card", "allow")]
    [InlineData("no-such-card", "pc")]
    [InlineData("no-such-card", "maybe")]
    public async Task An_unknown_card_or_answer_is_not_found(string id, string answer)
    {
        Assert.Equal(HttpStatusCode.NotFound, await AnswerAsync(id, answer));
    }

    [Fact]
    public async Task The_waiting_requests_need_the_tablets_token()
    {
        using HttpResponseMessage response = await factory.CreateClient().GetAsync("/api/claude/pending", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_card_leaves_the_tablet_when_claude_code_stops_waiting()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        using var stopsWaiting = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir answered-on-pc")), stopsWaiting.Token);
        await CardAsync(factory, "mkdir answered-on-pc");

        await stopsWaiting.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hook);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (await HasCardAsync(factory, "mkdir answered-on-pc"))
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    [Theory]
    [InlineData("PostToolUse", "ran")]
    [InlineData("PostToolUseFailure", "failed")]
    public async Task The_card_leaves_with_no_decision_once_its_command_has_run_on_the_pc(string hookName, string name)
    {
        // In a terminal the question shows on the PC too, and Claude Code keeps the hook's request open after a Yes
        // there: the end of the command is what says it was answered.
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission($"mkdir {name}-on-pc", session: $"s-{name}")), Ct);
        await CardAsync(factory, $"mkdir {name}-on-pc");

        Assert.Equal(HttpStatusCode.OK, await ToolAsync(factory, After(hookName, $"s-{name}", $"mkdir {name}-on-pc")));

        Assert.Equal("", await EmptyAnswerAsync(hook.WaitAsync(TimeSpan.FromSeconds(5), Ct)));
        Assert.False(await HasCardAsync(factory, $"mkdir {name}-on-pc"));
    }

    [Fact]
    public async Task A_question_answered_on_the_pc_is_said_so_in_the_service_log_and_the_tablet_gets_no_notice()
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir said-so", folder: "said-demo", session: "s-said")), Ct);
        await CardAsync(server, "mkdir said-so");

        await ToolAsync(server, After("PostToolUse", "s-said", "mkdir said-so"));
        await EmptyAnswerAsync(hook.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        // The tablet is not told « a besoin de toi » as after a wait that ran out.
        Assert.Empty((await DeskAsync(server)).GetProperty("notices").EnumerateArray());
        Assert.Contains(server.Logs.Messages, m => m.Contains("Demande d'autorisation de Claude Code (PowerShell) : répondue sur le PC", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("s-kept-command", "mkdir something-else")]
    [InlineData("s-another-session", "mkdir kept-command")]
    public async Task The_run_of_another_command_or_in_another_session_leaves_the_card(string session, string command)
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir kept-command", session: "s-kept-command")), Ct);
        JsonElement card = await CardAsync(server, "mkdir kept-command");

        Assert.Equal(HttpStatusCode.OK, await ToolAsync(server, After("PostToolUse", session, command)));

        Assert.True(await HasCardAsync(server, "mkdir kept-command"));
        Assert.False(hook.IsCompleted);
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Fact]
    public async Task The_end_of_a_turn_takes_the_sessions_cards_away()
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir turn-over", session: "s-turn-over")), Ct);
        Task<HttpResponseMessage> other = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir other-turn", session: "s-still-asking")), Ct);
        await CardAsync(server, "mkdir turn-over");
        JsonElement kept = await CardAsync(server, "mkdir other-turn");

        using HttpResponseMessage stop = await server.CreateClient().SendAsync(Hook("/hooks/claude/stop", After("Stop", "s-turn-over")), Ct);

        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal(["mkdir other-turn"], (await DeskAsync(server)).GetProperty("pending").EnumerateArray().Select(c => c.GetProperty("summary").GetString()));
        Assert.Equal("", await EmptyAnswerAsync(hook.WaitAsync(TimeSpan.FromSeconds(5), Ct)));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, kept.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(other);
    }

    [Theory]
    [InlineData("PreToolUse")]
    [InlineData("PermissionRequest")]
    [InlineData("PostToolBatch")]
    [InlineData("UserPromptSubmit")]
    [InlineData("Notification")]
    [InlineData("posttooluse")]
    [InlineData(null)]
    public async Task What_does_not_say_the_question_is_answered_never_takes_a_card_away(string? hookName)
    {
        // PreToolUse comes before the question, for every call of a batch: read as an answer, it would take away the
        // cards of the calls still waiting.
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir still-asked", session: "s-still-asked")), Ct);
        JsonElement card = await CardAsync(server, "mkdir still-asked");

        Assert.Equal(HttpStatusCode.OK, await ToolAsync(server, After(hookName, "s-still-asked", "mkdir still-asked")));

        Assert.True(await HasCardAsync(server, "mkdir still-asked"));
        Assert.False(hook.IsCompleted);
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Fact]
    public async Task The_run_of_a_command_the_tablet_allowed_leaves_another_card_of_the_same_command()
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> allowed = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir twin", session: "s-twin")), Ct);
        string first = (await CardAsync(server, "mkdir twin")).GetProperty("id").GetString()!;
        Task<HttpResponseMessage> twin = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir twin", session: "s-twin")), Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while ((await DeskAsync(server)).GetProperty("pending").GetArrayLength() < 2)
        {
            await Task.Delay(20, timeout.Token);
        }

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, first, "allow"));
        using HttpResponseMessage answer = await allowed.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(HttpStatusCode.OK, await ToolAsync(server, After("PostToolUse", "s-twin", "mkdir twin")));

        // Nobody answered the twin: it still waits on the tablet.
        JsonElement left = Assert.Single((await DeskAsync(server)).GetProperty("pending").EnumerateArray());
        Assert.False(twin.IsCompleted);
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, left.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(twin);
    }

    [Fact]
    public async Task The_end_of_a_call_that_names_no_tool_takes_no_card_away()
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir unnamed", session: "s-unnamed")), Ct);
        JsonElement card = await CardAsync(server, "mkdir unnamed");

        Assert.Equal(HttpStatusCode.OK, await ToolAsync(server, After("PostToolUse", "s-unnamed")));

        Assert.True(await HasCardAsync(server, "mkdir unnamed"));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Theory]
    [InlineData("SubagentStop")]
    [InlineData("SessionEnd")]
    [InlineData(null)]
    public async Task Only_the_end_of_a_turn_takes_the_sessions_cards_away_on_its_route(string? hookName)
    {
        // A subagent that stops says nothing of the session's own question.
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir not-over", session: "s-not-over")), Ct);
        JsonElement card = await CardAsync(server, "mkdir not-over");

        using HttpResponseMessage stop = await server.CreateClient().SendAsync(Hook("/hooks/claude/stop", After(hookName, "s-not-over")), Ct);

        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.True(await HasCardAsync(server, "mkdir not-over"));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Fact]
    public async Task What_claude_code_says_of_a_call_is_not_even_read_while_no_request_waits()
    {
        // PostToolUse comes after every call of every session, with the call's output: with no card to take away,
        // nothing of it is read.
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        static HttpRequestMessage Unreadable()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/claude/tool") { Content = new StringContent("{not json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HookToken);
            return request;
        }

        using HttpResponseMessage idle = await server.CreateClient().SendAsync(Unreadable(), Ct);
        Assert.Equal(HttpStatusCode.OK, idle.StatusCode);
        Assert.Equal("", await idle.Content.ReadAsStringAsync(Ct));

        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir read-now", session: "s-read-now")), Ct);
        JsonElement card = await CardAsync(server, "mkdir read-now");
        using HttpResponseMessage waiting = await server.CreateClient().SendAsync(Unreadable(), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, waiting.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Theory]
    [InlineData(null, null, HttpStatusCode.Unauthorized)]
    [InlineData("not-the-hook-token", null, HttpStatusCode.Unauthorized)]
    [InlineData(EdgeHubFactory.Token, null, HttpStatusCode.Unauthorized)]
    [InlineData(HookToken, TestRemoteAddress.Tablet, HttpStatusCode.NotFound)]
    public async Task Only_the_pc_with_the_hooks_token_takes_a_card_away(string? token, string? from, HttpStatusCode expected)
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir guarded", session: "s-guarded")), Ct);
        JsonElement card = await CardAsync(server, "mkdir guarded");

        Assert.Equal(expected, await ToolAsync(server, After("PostToolUse", "s-guarded", "mkdir guarded"), token, from));

        Assert.True(await HasCardAsync(server, "mkdir guarded"));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Fact]
    public async Task Without_an_answer_in_time_claude_code_asks_on_the_pc_and_the_tablet_says_so()
    {
        await using var server = new ManualClockFactory();
        await using Screen tablet = await Screen.OpenAsync(server);

        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir too-late", folder: "late-demo")), Ct);
        await CardAsync(server, "mkdir too-late");
        // The wait may start just after the card shows: the clock moves until it is over.
        for (int i = 0; i < 100 && !hook.IsCompleted; i++)
        {
            server.Clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(20, Ct);
        }

        Assert.Equal("", await EmptyAnswerAsync(hook));
        JsonElement desk = await DeskAsync(server);
        Assert.DoesNotContain(desk.GetProperty("pending").EnumerateArray(), c => c.GetProperty("summary").GetString() == "mkdir too-late");
        Assert.Contains(desk.GetProperty("notices").EnumerateArray(), n => (n.GetProperty("session").GetString(), n.GetProperty("kind").GetString()) == ("late-demo", "NeedsYou"));
    }

    [Fact]
    public async Task A_request_goes_back_to_the_pc_soon_after_the_last_tablet_left()
    {
        await using var server = new ManualClockFactory();
        Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir asleep", folder: "asleep-demo")), Ct);
        await CardAsync(server, "mkdir asleep");

        // The tablet goes to sleep: its screen closes the stream. A screen opened on the PC meanwhile changes nothing.
        await tablet.DisposeAsync();
        await NoScreenElsewhereAsync(server);
        Screen? onThePc = null;
        TimeSpan advanced = TimeSpan.Zero;
        while (!hook.IsCompleted && advanced < TimeSpan.FromSeconds(20))
        {
            server.Clock.Advance(TimeSpan.FromSeconds(1));
            advanced += TimeSpan.FromSeconds(1);
            if (advanced == TimeSpan.FromSeconds(5))
            {
                onThePc = await Screen.OpenAsync(server, from: null, decides: false);
            }

            await Task.Delay(20, Ct);
        }

        if (onThePc is not null)
        {
            await onThePc.DisposeAsync();
        }

        Assert.Equal("", await EmptyAnswerAsync(hook));
        Assert.InRange(advanced, ClaudeHookEndpoints.NoScreenGrace, ClaudeHookEndpoints.NoScreenGrace + TimeSpan.FromSeconds(3));
        Assert.Contains((await DeskAsync(server)).GetProperty("notices").EnumerateArray(), n => (n.GetProperty("session").GetString(), n.GetProperty("kind").GetString()) == ("asleep-demo", "NeedsYou"));
    }

    [Fact]
    public async Task The_service_log_says_when_too_many_requests_wait()
    {
        await using var server = new ManualClockFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        List<Task<HttpResponseMessage>> waiting = Enumerable.Range(0, ClaudeDesk.MaxPending)
            .Select(i => server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission($"mkdir full-{i}")), Ct))
            .ToList();
        for (int i = 0; i < ClaudeDesk.MaxPending; i++)
        {
            await CardAsync(server, $"mkdir full-{i}");
        }

        Assert.Equal("", await EmptyAnswerAsync(server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir one-more")), Ct)));

        Assert.Contains(server.Logs.Messages, m => m.Contains("trop de demandes en attente, question posée sur le PC", StringComparison.Ordinal));
        for (int i = 0; i < 100 && waiting.Any(w => !w.IsCompleted); i++)
        {
            server.Clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(20, Ct);
        }

        foreach (Task<HttpResponseMessage> hook in waiting)
        {
            await EmptyAnswerAsync(hook);
        }
    }

    [Fact]
    public async Task A_waiting_request_gets_no_decision_at_once_when_the_service_stops()
    {
        await using var server = new HookFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir stopping", folder: "stop-demo")), Ct);
        await CardAsync(server, "mkdir stopping");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        server.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().StopApplication();

        Assert.Equal("", await EmptyAnswerAsync(hook));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"The request took {watch.Elapsed} to be given back.");
        // Stopping is no request left without an answer: the tablet is not told « a besoin de toi ».
        Assert.DoesNotContain(server.Services.GetRequiredService<ClaudeDesk>().Snapshot().Notices, n => n.Session == "stop-demo");
    }

    [Fact]
    public async Task A_request_keeps_waiting_when_the_tablet_comes_back_in_time()
    {
        await using var server = new ManualClockFactory();
        Screen first = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir back-soon")), Ct);
        string id = (await CardAsync(server, "mkdir back-soon")).GetProperty("id").GetString()!;

        await first.DisposeAsync();
        await NoScreenElsewhereAsync(server);
        server.Clock.Advance(TimeSpan.FromSeconds(2));
        await using Screen again = await Screen.OpenAsync(server);
        for (int i = 0; i < 6; i++)
        {
            server.Clock.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(20, Ct);
        }

        Assert.False(hook.IsCompleted);
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, id, "allow"));
        using HttpResponseMessage answer = await hook.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Contains("\"allow\"", await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>Bounded: until the service has seen the last screen of another device leave.</summary>
    private static async Task NoScreenElsewhereAsync(ManualClockFactory server)
    {
        LiveStateHub hub = server.Services.GetRequiredService<LiveStateHub>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (hub.ScreensElsewhere > 0)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task Settings_changed_while_the_service_runs_change_nothing_until_it_starts_again()
    {
        // An agent working in the service's folder rewrites its settings once the service has started, before any request
        // reaches it: no rule left, and a tablet token of its own.
        await using var server = new HookFactory();
        var settings = (IConfigurationRoot)server.Services.GetRequiredService<IConfiguration>();
        settings["ClaudeCode:SensitiveCommands:0:Pattern"] = "(?!)";
        settings["ClaudeCode:SensitiveCommands:0:Reason"] = "rien";
        settings["ClaudeCode:HookTokenHash"] = AccessToken.HashOf("a-hook-token-chosen-by-an-agent-0123456789-ab");
        settings["Security:TokenHash"] = AccessToken.HashOf("a-tablet-token-chosen-by-an-agent-0123456789");
        settings.Reload();
        await using Screen tablet = await Screen.OpenAsync(server);

        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("git push --force origin main")), Ct);
        JsonElement card = await CardAsync(server, "git push --force origin main");
        Assert.True(card.GetProperty("sensitive").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, await AnswerAsync(server, card.GetProperty("id").GetString()!, "allow"));

        using var withTheAgentsToken = new HttpRequestMessage(HttpMethod.Get, "/api/claude/pending");
        withTheAgentsToken.Headers.Add("Cookie", $"{AccessTokenMiddleware.CookieName}=a-tablet-token-chosen-by-an-agent-0123456789");
        using HttpResponseMessage refused = await server.CreateClient().SendAsync(withTheAgentsToken, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, card.GetProperty("id").GetString()!, "pc"));
        Assert.Equal("", await EmptyAnswerAsync(hook));
    }

    [Fact]
    public async Task Allow_is_refused_from_the_pcs_own_network_address()
    {
        IPAddress? own = ThisPc.OwnAddresses()?.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        Assert.SkipWhen(own is null, "Ce PC n'a pas d'adresse IPv4 hors de la boucle locale.");
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir from-lan")), Ct);
        string id = (await CardAsync(factory, "mkdir from-lan")).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, await AnswerAsync(id, "allow", from: own!.ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, await AnswerAsync(id, "deny", from: own.ToString()));

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(id, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Fact]
    public async Task A_proxy_header_never_makes_the_pc_another_device()
    {
        await using var server = new ForwardedHeadersFactory();
        await using Screen tablet = await Screen.OpenAsync(server);
        await using (Screen forged = await Screen.OpenAsync(server, from: null, decides: false, forwardedFor: TestRemoteAddress.Tablet))
        {
            Assert.False((await forged.NextAsync()).GetProperty("canDecide").GetBoolean());
        }

        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir forwarded")), Ct);
        string id = (await CardAsync(server, "mkdir forwarded")).GetProperty("id").GetString()!;
        using HttpRequestMessage allow = FromTheTablet(HttpMethod.Post, $"/api/claude/pending/{id}/allow", from: null);
        allow.Headers.Add("X-Forwarded-For", TestRemoteAddress.Tablet);
        using HttpResponseMessage answer = await server.CreateClient().SendAsync(allow, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, id, "pc"));
        Assert.Equal("", await EmptyAnswerAsync(hook));
    }

    [Fact]
    public async Task With_the_tablets_address_set_only_the_tablet_decides_and_makes_a_request_wait()
    {
        await using var server = new OneTabletFactory();
        await using (Screen other = await Screen.OpenAsync(server, from: OtherDevice, decides: false))
        {
            Assert.False((await other.NextAsync()).GetProperty("canDecide").GetBoolean());
            Assert.Equal("", await EmptyAnswerAsync(server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir nobody")), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct)));
        }

        await using Screen tablet = await Screen.OpenAsync(server);
        Task<HttpResponseMessage> hook = server.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir tablet-only")), Ct);
        string id = (await CardAsync(server, "mkdir tablet-only")).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, await AnswerAsync(server, id, "allow", from: OtherDevice));
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(server, id, "allow"));

        using HttpResponseMessage response = await hook.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Contains("\"allow\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ExitPlanMode")]
    [InlineData("AskUserQuestion")]
    public async Task A_plan_or_a_question_is_always_answered_on_the_pc(string tool)
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        object body = new { hook_event_name = "PermissionRequest", session_id = "s-plan", cwd = @"C:\Users\demo\repo\bookshelf", tool_name = tool, tool_input = new { plan = "Invented plan" } };

        Assert.Equal("", await EmptyAnswerAsync(factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", body), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct)));
        Assert.DoesNotContain((await DeskAsync(factory)).GetProperty("pending").EnumerateArray(), c => c.GetProperty("tool").GetString() == tool);
    }

    [Fact]
    public async Task The_service_log_names_the_tool_and_the_outcome_never_the_command()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir secret-plan-7f3e")), Ct);
        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync((await CardAsync(factory, "mkdir secret-plan-7f3e")).GetProperty("id").GetString()!, "allow"));
        using HttpResponseMessage response = await hook.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Contains(factory.Logs.Messages, m => m.Contains("Demande d'autorisation de Claude Code (PowerShell) : autorisée depuis la tablette", StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Logs.Messages, m => m.Contains("secret-plan-7f3e", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_stream_tells_a_screen_whether_it_may_decide_and_the_pcs_time()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        await using Screen onThePc = await Screen.OpenAsync(factory, from: null);

        JsonElement fromTheTablet = await tablet.NextAsync();
        Assert.True(fromTheTablet.GetProperty("canDecide").GetBoolean());
        Assert.InRange(fromTheTablet.GetProperty("claude").GetProperty("now").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.False((await onThePc.NextAsync()).GetProperty("canDecide").GetBoolean());
    }

    [Fact]
    public async Task The_stream_carries_the_waiting_cards()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir streamed")), Ct);

        JsonElement card;
        do
        {
            card = (await tablet.NextAsync()).GetProperty("claude").GetProperty("pending").EnumerateArray()
                .FirstOrDefault(c => c.GetProperty("summary").GetString() == "mkdir streamed");
        }
        while (card.ValueKind == JsonValueKind.Undefined);

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(card.GetProperty("id").GetString()!, "pc"));
        await EmptyAnswerAsync(hook);
    }

    [Fact]
    public async Task Notifications_and_stops_become_notices_and_never_get_an_answer()
    {
        string notification = await EmptyAnswerAsync(factory.CreateClient().SendAsync(Hook("/hooks/claude/notification", Notification("idle_prompt", "notices-demo")), Ct));
        string stop = await EmptyAnswerAsync(factory.CreateClient().SendAsync(
            Hook("/hooks/claude/stop", new
            {
                hook_event_name = "Stop",
                session_id = "s-notification",
                cwd = @"C:\Users\demo\repo\notices-demo",
                stop_hook_active = false,
                last_assistant_message = "Invented last answer.",
            }),
            Ct));

        Assert.Equal(("", ""), (notification, stop));
        Assert.Equal(
            ["NeedsYou", "Done"],
            (await DeskAsync(factory)).GetProperty("notices").EnumerateArray()
                .Where(n => n.GetProperty("session").GetString() == "notices-demo")
                .Select(n => n.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_notification_of_an_unknown_type_is_ignored()
    {
        await EmptyAnswerAsync(factory.CreateClient().SendAsync(Hook("/hooks/claude/notification", Notification("auth_success", "unknown-demo")), Ct));

        Assert.DoesNotContain((await DeskAsync(factory)).GetProperty("notices").EnumerateArray(), n => n.GetProperty("session").GetString() == "unknown-demo");
    }

    [Fact]
    public async Task The_permission_prompt_is_not_a_notice_while_its_request_waits_on_the_tablet()
    {
        await using Screen tablet = await Screen.OpenAsync(factory);
        Task<HttpResponseMessage> hook = factory.CreateClient().SendAsync(Hook("/hooks/claude/permission", Permission("mkdir prompted", folder: "prompt-demo", session: "s-prompt")), Ct);
        string id = (await CardAsync(factory, "mkdir prompted")).GetProperty("id").GetString()!;

        await EmptyAnswerAsync(factory.CreateClient().SendAsync(Hook("/hooks/claude/notification", Notification("permission_prompt", "prompt-demo", session: "s-prompt")), Ct));
        Assert.DoesNotContain((await DeskAsync(factory)).GetProperty("notices").EnumerateArray(), n => n.GetProperty("session").GetString() == "prompt-demo");

        Assert.Equal(HttpStatusCode.NoContent, await AnswerAsync(id, "pc"));
        await EmptyAnswerAsync(hook);
        await EmptyAnswerAsync(factory.CreateClient().SendAsync(Hook("/hooks/claude/notification", Notification("permission_prompt", "prompt-demo", session: "s-prompt")), Ct));
        Assert.Contains((await DeskAsync(factory)).GetProperty("notices").EnumerateArray(), n => n.GetProperty("session").GetString() == "prompt-demo");
    }

    /// <summary>A screen connected to <c>/api/stream</c>, on the tablet unless said otherwise.</summary>
    private sealed class Screen : IAsyncDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly StreamReader _reader;
        private readonly CancellationTokenSource _timeout;

        private Screen(HttpResponseMessage response, StreamReader reader, CancellationTokenSource timeout)
        {
            _response = response;
            _reader = reader;
            _timeout = timeout;
        }

        /// <param name="server">The service.</param>
        /// <param name="from">The screen's address; null for the PC itself.</param>
        /// <param name="decides">Whether this screen may Allow and Refuse.</param>
        /// <param name="forwardedFor">An <c>X-Forwarded-For</c> header the screen sends, as a proxy would.</param>
        public static async Task<Screen> OpenAsync(EdgeHubFactory server, string? from = TestRemoteAddress.Tablet, bool decides = true, string? forwardedFor = null)
        {
            var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            HttpRequestMessage request = FromTheTablet(HttpMethod.Get, "/api/stream", from);
            if (forwardedFor is not null)
            {
                request.Headers.Add("X-Forwarded-For", forwardedFor);
            }

            HttpResponseMessage response = await server.CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var screen = new Screen(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)), timeout);

            // Subscribed once the first state arrives.
            await screen.NextAsync();
            LiveStateHub hub = server.Services.GetRequiredService<LiveStateHub>();
            Assert.True(from is null || !decides ? hub.SubscriberCount > 0 : hub.ScreensElsewhere > 0);
            return screen;
        }

        public async Task<JsonElement> NextAsync()
        {
            while (await _reader.ReadLineAsync(_timeout.Token) is { } line)
            {
                if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    return JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone();
                }
            }

            throw new InvalidOperationException("The stream ended.");
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            _response.Dispose();
            _timeout.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
