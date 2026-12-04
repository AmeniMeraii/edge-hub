using EdgeHub.Calendar;
using EdgeHub.ClaudeHooks;
using EdgeHub.ClaudeSessions;
using EdgeHub.Configuration;
using EdgeHub.ConsoleMode;
using EdgeHub.Journal;
using EdgeHub.Metrics;
using EdgeHub.LogFiles;
using EdgeHub.Security;
using EdgeHub.Spotify;
using EdgeHub.Streaming;
using EdgeHub.SystemStats;

if (args.Contains(TokenCommand.Argument))
{
    Console.Write(TokenCommand.Text(AccessToken.Create()));
    return 0;
}

if (args.Contains(HookTokenCommand.Argument))
{
    Console.Write(HookTokenCommand.Text(AccessToken.Create()));
    return 0;
}

if (args.Contains("--console"))
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        // First Ctrl+C: stop cleanly. A second one ends the process at once, in case something hangs.
        if (!stop.IsCancellationRequested)
        {
            e.Cancel = true;
            stop.Cancel();
        }
    };
    return await ConsoleProbe.RunOnWindowsAsync(stop.Token);
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = PublishedContentRoot(),
});

// Personal values (the token, the calendar's secret link) live outside git: user secrets in development, or
// appsettings.Local.json, which environment variables and the command line can still override.
builder.Configuration.AddLocalSettings();

// Logs of requests and of outgoing calls would print addresses: ?k=<token>, the calendar's secret link. The rule
// covers the console and the log file alike.
builder.Logging.AddLogFile();
builder.Logging.KeepRequestAddressesOutOfLogs();

ServerOptions server = builder.Configuration.GetSection(ServerOptions.Section).Get<ServerOptions>() ?? new ServerOptions();
builder.WebHost.ConfigureKestrel(kestrel =>
{
    // The decision is made (and tested) in ServerOptions; ListenLocalhost and ListenAnyIP add Kestrel's fallback
    // when one address family is unavailable.
    if (server.ListenAddresses().All(System.Net.IPAddress.IsLoopback))
    {
        kestrel.ListenLocalhost(server.Port);
    }
    else
    {
        kestrel.ListenAnyIP(server.Port);
    }
});

builder.Services.AddEdgeHubOptions();

// The tablet is told from the PC by the connection's address (ThisPc). ASPNETCORE_FORWARDEDHEADERS_ENABLED would let
// any caller replace it with an X-Forwarded-For header, so that a program on the PC could pass for the tablet: the
// service is never behind a proxy, and never reads one's headers.
builder.Services.PostConfigure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.None);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISystemReadings, WindowsSystemReadings>();
builder.Services.AddSingleton<ISystemStats, SystemStatsSampler>();
builder.Services.AddSingleton<IMediaController>(services =>
{
    TimeProvider time = services.GetRequiredService<TimeProvider>();
    return new RetryingMediaController(
        async cancellationToken => await WindowsMediaController.CreateAsync(time, cancellationToken).ConfigureAwait(false),
        time);
});
builder.Services.AddHttpClient(IcalCalendarSource.ClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
    .RemoveAllLoggers();
builder.Services.AddSingleton<ICalendarSource, IcalCalendarSource>();
builder.Services.AddSingleton<CalendarToday>();
builder.Services.AddSingleton<JournalReader>();
builder.Services.AddSingleton<JournalToday>();
builder.Services.AddSingleton<IClaudeSessionReader, ClaudeSessionReader>();
builder.Services.AddSingleton<ClaudeSessionMonitor>();
builder.Services.AddHostedService(services => services.GetRequiredService<ClaudeSessionMonitor>());
builder.Services.AddSingleton<ClaudeCurrent>();
builder.Services.AddSingleton<EventLog>();
builder.Services.AddSingleton<EventRecorder>();
builder.Services.AddSingleton<WeekMetrics>();
builder.Services.AddHostedService<PreparationWatch>();
builder.Services.AddSingleton<LiveStateHub>();
builder.Services.AddSingleton(services => new HookSettings(
    services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ClaudeCodeOptions>>().Value,
    services.GetRequiredService<IWebHostEnvironment>().ContentRootPath));
builder.Services.AddSingleton(services => new DecisionLog(
    services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ClaudeCodeOptions>>().Value.ResolvedDecisionsFolder(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ILogger<DecisionLog>>()));
builder.Services.AddSingleton(services =>
{
    var desk = new ClaudeDesk(services.GetRequiredService<TimeProvider>(), services.GetRequiredService<DecisionLog>());
    // A card that comes or goes reaches the screens at once, not at the next second.
    LiveStateHub hub = services.GetRequiredService<LiveStateHub>();
    desk.Changed += (_, _) => hub.Nudge();
    return desk;
});
builder.Services.AddHostedService<LiveStateService>();
builder.Services.AddHealthChecks();

var app = builder.Build();

// The hooks' token, rules and tablets are read now, once: a settings file changed while the service runs, by an agent
// working in its folder say, changes nothing until the next start. The tablet's token is read the same way, when the
// request pipeline is built.
_ = app.Services.GetRequiredService<HookSettings>();

// The screen's files are served from the service's own assembly, never from the disk: a page changed in the folder
// cannot run on the tablet until the service is built and started again.
app.Environment.WebRootFileProvider = new Microsoft.Extensions.FileProviders.EmbeddedFileProvider(typeof(Program).Assembly, "EdgeHub.wwwroot");

app.UseMiddleware<AccessTokenMiddleware>();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapHealthChecks("/health");
app.MapGet("/api/stream", (HttpContext context, LiveStateHub hub, ClaudeDesk desk, HookSettings hooks, IHostApplicationLifetime lifetime, CancellationToken requestAborted) =>
    TypedResults.ServerSentEvents(
        StreamMessages(hub, desk, canDecide: ThisPc.MayDecide(context.Connection, hooks.Tablets), requestAborted, lifetime.ApplicationStopping),
        eventType: "state"));

app.MapGet("/api/calendar/today", (CalendarToday today, CancellationToken cancellationToken) => today.GetAsync(cancellationToken));
app.MapGet("/api/journal/today", (JournalToday journal, CancellationToken cancellationToken) => journal.GetAsync(cancellationToken));
app.MapGet("/api/claude/current", (ClaudeCurrent current) => current.Get());
app.MapGet("/api/metrics/week", (WeekMetrics week, CancellationToken cancellationToken) => week.GetAsync(cancellationToken));
// An event is a few dozen bytes: a larger body is refused before it is read.
app.MapPost("/api/events", (EventRequest request, EventRecorder recorder) => recorder.Record(request))
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096));
app.MapClaudeHooks();

await app.RunAsync();
return 0;

// Published service: wwwroot and appsettings*.json sit next to the exe, whatever folder it is started from.
// During development (dotnet run, tests), the default content root, the project folder, is kept.
static string? PublishedContentRoot() =>
    Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null;

// A stream ends when the screen leaves or when the service stops, so a connected tablet never delays a restart.
static async IAsyncEnumerable<StreamMessage> StreamMessages(
    LiveStateHub hub,
    ClaudeDesk desk,
    bool canDecide,
    CancellationToken requestAborted,
    CancellationToken stopping,
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken enumeration = default)
{
    using var ending = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, stopping, enumeration);
    // Only a screen that may decide makes a request wait for it.
    IAsyncEnumerator<LiveState> states = hub.Subscribe(fromAnotherDevice: canDecide, ending.Token).GetAsyncEnumerator(ending.Token);
    try
    {
        while (true)
        {
            try
            {
                if (!await states.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                yield break;
            }

            yield return StreamMessage.From(states.Current, desk.Snapshot(), canDecide);
        }
    }
    finally
    {
        await states.DisposeAsync().ConfigureAwait(false);
    }
}
