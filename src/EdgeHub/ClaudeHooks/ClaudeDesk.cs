using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace EdgeHub.ClaudeHooks;

[JsonConverter(typeof(JsonStringEnumConverter<PermissionKind>))]
public enum PermissionKind
{
    /// <summary>A shell command (<c>PowerShell</c>, <c>Bash</c>).</summary>
    Command,

    /// <summary>A file written or edited: the card shows its path, never its content.</summary>
    File,

    Other,
}

public enum Verdict
{
    Allow,
    Deny,

    /// <summary>« Répondre sur le PC »: no decision, Claude Code asks in VS Code.</summary>
    OnPc,
}

public enum AnswerResult
{
    Done,

    /// <summary>No such card waits any more: answered, given up, or never there.</summary>
    Unknown,

    /// <summary>The tablet may not allow a sensitive request.</summary>
    NotAllowed,
}

[JsonConverter(typeof(JsonStringEnumConverter<NoticeKind>))]
public enum NoticeKind
{
    /// <summary>« Claude Code a besoin de toi ».</summary>
    NeedsYou,

    /// <summary>« Claude Code a fini ».</summary>
    Done,
}

/// <summary>
/// A permission request as the tablet will show it. <paramref name="SessionId"/> only ties the request to its session's
/// notifications, and <paramref name="Call"/> names what it asks to run, to know it again once its session says it ran;
/// neither is ever shown.
/// </summary>
public sealed record PermissionRequestInfo(
    string Session,
    string Tool,
    PermissionKind Kind,
    string Summary,
    string? Description,
    string? Folder,
    bool Sensitive,
    string? Reason,
    string? SessionId = null,
    string? Call = null);

/// <summary>A request waiting for the tablet's answer, until <paramref name="ExpiresAt"/>.</summary>
public sealed record PermissionCard(
    string Id,
    string Session,
    string Tool,
    PermissionKind Kind,
    string Summary,
    string? Description,
    string? Folder,
    bool Sensitive,
    string? Reason,
    DateTimeOffset ReceivedAt,
    DateTimeOffset ExpiresAt);

public sealed record Notice(string Id, NoticeKind Kind, string Session, DateTimeOffset At);

/// <summary>
/// The waiting requests, oldest first, and the notices of the last hour, oldest first. <paramref name="Now"/> is the PC's
/// time: the tablet reads the time left on the PC's clock, whatever its own says.
/// </summary>
public sealed record DeskState(IReadOnlyList<PermissionCard> Pending, IReadOnlyList<Notice> Notices, DateTimeOffset Now);

/// <summary>
/// Where Claude Code's requests wait for the tablet. A request waits until the tablet answers, until its time is up, or
/// until Claude Code stops waiting; only an answer from the tablet gives a decision, and the service never decides on its
/// own. Each decision taken on the tablet goes to <c>decisions.log</c>, once handed to Claude Code. A request whose
/// question was answered on the PC leaves with no decision (<see cref="AnsweredOnPc"/>).
/// </summary>
public sealed class ClaudeDesk(TimeProvider time, DecisionLog decisions)
{
    public const int MaxNotices = 20;

    /// <summary>Beyond this, a request gets no decision at once: anything on the PC can post requests.</summary>
    public const int MaxPending = 10;
    public static readonly TimeSpan NoticesFor = TimeSpan.FromHours(1);

    /// <summary>Beyond this, the run of a call the tablet allowed is no longer expected: its session was closed.</summary>
    public static readonly TimeSpan RunsExpectedFor = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly List<Waiting> _pending = [];
    private readonly List<Notice> _notices = [];

    /// <summary>
    /// The calls the tablet allowed and that have not run yet. Claude Code says that a call ran in the same words
    /// whoever allowed it: the run of one of these answers for no other request.
    /// </summary>
    private readonly List<(string SessionId, string Call, DateTimeOffset Since)> _expectedRuns = [];

    /// <summary>Raised after each change (a card came or left, a notice came), outside the desk's lock.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Shows the request on the tablet and waits for its answer: the verdict, or null when nobody answered within
    /// <paramref name="wait"/> or when <paramref name="cancellationToken"/> says Claude Code stopped waiting.
    /// </summary>
    /// <param name="request">The card to show.</param>
    /// <param name="wait">How long the tablet has to answer.</param>
    /// <param name="cancellationToken">Claude Code stopped waiting, the service stops, or the tablet left.</param>
    /// <param name="whenFull">Called when <see cref="MaxPending"/> requests wait already: this one is not shown.</param>
    /// <param name="whenAnsweredOnPc">Called when the card was taken away by <see cref="AnsweredOnPc"/>.</param>
    public async Task<Verdict?> AskAsync(
        PermissionRequestInfo request,
        TimeSpan wait,
        CancellationToken cancellationToken,
        Action? whenFull = null,
        Action? whenAnsweredOnPc = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTimeOffset now = time.GetUtcNow();
        var waiting = new Waiting(
            new PermissionCard(NewId(), request.Session, request.Tool, request.Kind, request.Summary, request.Description, request.Folder, request.Sensitive, request.Reason, now, now + wait),
            request.SessionId,
            request.Call);
        bool full;
        lock (_gate)
        {
            full = _pending.Count >= MaxPending;
            if (!full)
            {
                _pending.Add(waiting);
            }
        }

        if (full)
        {
            whenFull?.Invoke();
            return null;
        }

        OnChanged();
        Verdict? verdict;
        try
        {
            verdict = await waiting.Answer.Task.WaitAsync(wait, time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            lock (_gate)
            {
                // The tablet may have answered at the very last moment: its answer stands. A card taken away
                // (answered on the PC) is gone already.
                verdict = waiting.Verdict;
                if (verdict is null && !waiting.OnPc)
                {
                    waiting.Closed = true;
                    _pending.Remove(waiting);
                }
            }

            if (verdict is null)
            {
                if (waiting.OnPc)
                {
                    whenAnsweredOnPc?.Invoke();
                }
                else
                {
                    OnChanged();
                }

                return null;
            }
        }

        // Logged once handed back: a decision Claude Code no longer waited for says so, and its command will not run.
        bool delivered = !cancellationToken.IsCancellationRequested;
        if (verdict == Verdict.Allow && delivered && waiting.SessionId is { } session && waiting.Call is { } call)
        {
            lock (_gate)
            {
                _expectedRuns.Add((session, call, time.GetUtcNow()));
            }
        }

        decisions.Record(waiting.Card, verdict.Value, delivered);
        return verdict;
    }

    public AnswerResult Answer(string id, Verdict verdict)
    {
        Waiting? answered;
        lock (_gate)
        {
            answered = _pending.Find(w => string.Equals(w.Card.Id, id, StringComparison.Ordinal));
            if (answered is null || answered.Closed)
            {
                return AnswerResult.Unknown;
            }

            if (verdict == Verdict.Allow && answered.Card.Sensitive)
            {
                return AnswerResult.NotAllowed;
            }

            answered.Closed = true;
            answered.Verdict = verdict;
            _pending.Remove(answered);
        }

        answered.Answer.TrySetResult(verdict);
        OnChanged();
        return AnswerResult.Done;
    }

    /// <summary>
    /// The session says its question was answered on the PC: its cards leave the tablet, with no decision and no
    /// notice, as when Claude Code stops waiting.
    /// </summary>
    /// <param name="sessionId">The session that went on.</param>
    /// <param name="call">The call that ran, to take away its card only; null for every card of the session.</param>
    /// <returns>How many cards left.</returns>
    public int AnsweredOnPc(string? sessionId, string? call = null)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return 0;
        }

        List<Waiting> gone;
        lock (_gate)
        {
            ForgetOldRuns();
            if (call is null)
            {
                // The turn is over: a run still expected will not come.
                _expectedRuns.RemoveAll(r => string.Equals(r.SessionId, sessionId, StringComparison.Ordinal));
            }
            else if (_expectedRuns.FindIndex(r => string.Equals(r.SessionId, sessionId, StringComparison.Ordinal) && string.Equals(r.Call, call, StringComparison.Ordinal)) is >= 0 and int expected)
            {
                _expectedRuns.RemoveAt(expected);
                return 0;
            }

            // A call that ran answers one question, the oldest of those that look like it.
            gone = _pending
                .Where(w => string.Equals(w.SessionId, sessionId, StringComparison.Ordinal) && (call is null || string.Equals(w.Call, call, StringComparison.Ordinal)))
                .Take(call is null ? int.MaxValue : 1)
                .ToList();
            if (gone.Count == 0)
            {
                return 0;
            }

            foreach (Waiting waiting in gone)
            {
                waiting.Closed = true;
                waiting.OnPc = true;
                _pending.Remove(waiting);
            }
        }

        foreach (Waiting waiting in gone)
        {
            waiting.Answer.TrySetCanceled();
        }

        OnChanged();
        return gone.Count;
    }

    /// <summary>No request waits, and no run of a call allowed on the tablet is still expected.</summary>
    public bool IsIdle
    {
        get
        {
            lock (_gate)
            {
                ForgetOldRuns();
                return _pending.Count == 0 && _expectedRuns.Count == 0;
            }
        }
    }

    /// <summary>Whether a request of this session waits for the tablet.</summary>
    public bool IsAsking(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        lock (_gate)
        {
            return _pending.Exists(w => string.Equals(w.SessionId, sessionId, StringComparison.Ordinal));
        }
    }

    public void Notify(NoticeKind kind, string session)
    {
        DateTimeOffset now = time.GetUtcNow();
        lock (_gate)
        {
            ForgetOldNotices(now);
            _notices.Add(new Notice(NewId(), kind, session, now));
            if (_notices.Count > MaxNotices)
            {
                _notices.RemoveRange(0, _notices.Count - MaxNotices);
            }
        }

        OnChanged();
    }

    public DeskState Snapshot()
    {
        DateTimeOffset now = time.GetUtcNow();
        lock (_gate)
        {
            ForgetOldNotices(now);
            return new DeskState(_pending.Select(w => w.Card).ToList(), _notices.ToList(), now);
        }
    }

    /// <summary>Under the desk's lock.</summary>
    private void ForgetOldRuns()
    {
        DateTimeOffset now = time.GetUtcNow();
        _expectedRuns.RemoveAll(r => now - r.Since >= RunsExpectedFor);
    }

    private void ForgetOldNotices(DateTimeOffset now) => _notices.RemoveAll(n => now - n.At >= NoticesFor);

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Random, so that a card still shown from before a restart can never answer a new request.</summary>
    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private sealed class Waiting(PermissionCard card, string? sessionId, string? call)
    {
        public PermissionCard Card { get; } = card;

        public string? SessionId { get; } = sessionId;

        /// <summary>What the request asks to run, to know it again when its session says it ran.</summary>
        public string? Call { get; } = call;

        public TaskCompletionSource<Verdict> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Answered or given up; changed under the desk's lock only.</summary>
        public bool Closed { get; set; }

        /// <summary>Taken away because its question was answered on the PC; changed under the desk's lock only.</summary>
        public bool OnPc { get; set; }

        public Verdict? Verdict { get; set; }
    }
}
