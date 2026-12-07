using EdgeHub.ClaudeHooks;
using EdgeHub.Tests.TestSupport;

namespace EdgeHub.Tests.ClaudeHooks;

public sealed class ClaudeDeskTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private readonly ManualTimeProvider _time = new(Now);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("edgehub-decisions-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Bounded: an answer that never comes fails the test instead of hanging it (and the mutation script).</summary>
    private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

    private static Task Soon(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

    private ClaudeDesk Desk() => new(_time, new DecisionLog(_folder.FullName, _time));

    private static PermissionRequestInfo Request(string summary = "git push origin main", bool sensitive = false) =>
        new("DEMO-101", "PowerShell", PermissionKind.Command, summary, "Push the branch", "bookshelf", sensitive, sensitive ? "push forcé" : null);

    private string DecisionsLog => Path.Combine(_folder.FullName, "decisions.log");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task Gives_the_tablets_answer_to_the_waiting_request()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);

        PermissionCard card = Assert.Single(desk.Snapshot().Pending);
        Assert.Equal(("DEMO-101", "git push origin main", "bookshelf"), (card.Session, card.Summary, card.Folder));
        Assert.Equal(Now + Wait, card.ExpiresAt);
        Assert.Equal(AnswerResult.Done, desk.Answer(card.Id, Verdict.Allow));

        Assert.Equal(Verdict.Allow, await Soon(asked));
        Assert.Empty(desk.Snapshot().Pending);
    }

    [Theory]
    [InlineData(Verdict.Deny)]
    [InlineData(Verdict.OnPc)]
    public async Task Passes_on_a_refusal_or_hands_the_question_back_to_the_pc(Verdict verdict)
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);

        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, verdict);

        Assert.Equal(verdict, await Soon(asked));
    }

    [Fact]
    public async Task Never_lets_the_tablet_allow_a_sensitive_request()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request("git push --force", sensitive: true), Wait, Ct);
        string id = Assert.Single(desk.Snapshot().Pending).Id;

        Assert.Equal(AnswerResult.NotAllowed, desk.Answer(id, Verdict.Allow));
        Assert.False(asked.IsCompleted);

        Assert.Equal(AnswerResult.Done, desk.Answer(id, Verdict.OnPc));
        Assert.Equal(Verdict.OnPc, await Soon(asked));
    }

    [Fact]
    public async Task Gives_no_decision_when_nobody_answers_in_time()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);

        _time.Advance(Wait);

        Assert.Null(await Soon(asked));
        Assert.Empty(desk.Snapshot().Pending);
    }

    [Fact]
    public async Task Takes_the_card_away_when_the_question_is_answered_on_the_pc()
    {
        // Claude Code drops the hook's request: the card must leave the tablet.
        ClaudeDesk desk = Desk();
        using var aborted = new CancellationTokenSource();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, aborted.Token);

        await aborted.CancelAsync();

        Assert.Null(await Soon(asked));
        Assert.Empty(desk.Snapshot().Pending);
    }

    [Fact]
    public async Task Takes_the_card_away_with_no_decision_when_its_session_says_the_question_was_answered_on_the_pc()
    {
        // In a terminal, Claude Code keeps the hook's request open after an answer on the PC: only what the session
        // does next says so.
        ClaudeDesk desk = Desk();
        bool onPc = false;
        Task<Verdict?> asked = desk.AskAsync(Request() with { SessionId = "session-a" }, Wait, Ct, whenAnsweredOnPc: () => onPc = true);

        Assert.Equal(1, desk.AnsweredOnPc("session-a"));

        Assert.Null(await Soon(asked));
        Assert.True(onPc);
        Assert.Empty(desk.Snapshot().Pending);
        Assert.False(File.Exists(DecisionsLog));
    }

    [Fact]
    public async Task Takes_away_only_the_request_of_the_call_that_ran()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> push = desk.AskAsync(Request("git push origin main") with { SessionId = "session-a", Call = "PowerShell\ngit push origin main" }, Wait, Ct);
        Task<Verdict?> build = desk.AskAsync(Request("dotnet build") with { SessionId = "session-a", Call = "PowerShell\ndotnet build" }, Wait, Ct);

        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\ngit push origin main"));

        Assert.Null(await Soon(push));
        Assert.False(build.IsCompleted);
        Assert.Equal("dotnet build", Assert.Single(desk.Snapshot().Pending).Summary);
    }

    [Fact]
    public async Task Takes_away_the_older_of_two_requests_of_the_same_call()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> older = desk.AskAsync(Request("mkdir exports") with { SessionId = "session-a", Call = "PowerShell\nmkdir exports" }, Wait, Ct);
        Task<Verdict?> newer = desk.AskAsync(Request("mkdir exports") with { SessionId = "session-a", Call = "PowerShell\nmkdir exports" }, Wait, Ct);

        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir exports"));

        Assert.Null(await Soon(older));
        Assert.False(newer.IsCompleted);
    }

    [Fact]
    public async Task Takes_away_every_request_of_a_session_that_moved_on()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> first = desk.AskAsync(Request("mkdir exports") with { SessionId = "session-a", Call = "PowerShell\nmkdir exports" }, Wait, Ct);
        Task<Verdict?> second = desk.AskAsync(Request("dotnet build") with { SessionId = "session-a", Call = "PowerShell\ndotnet build" }, Wait, Ct);
        Task<Verdict?> other = desk.AskAsync(Request("git push origin main") with { SessionId = "session-b" }, Wait, Ct);

        Assert.Equal(2, desk.AnsweredOnPc("session-a"));

        Assert.Null(await Soon(first));
        Assert.Null(await Soon(second));
        Assert.False(other.IsCompleted);
        Assert.Equal("git push origin main", Assert.Single(desk.Snapshot().Pending).Summary);
    }

    [Theory]
    [InlineData("session-b", null)]
    [InlineData("session-a", "PowerShell\ndotnet build")]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void Leaves_the_request_of_another_session_or_of_another_call(string? sessionId, string? call)
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request() with { SessionId = "session-a", Call = "PowerShell\ngit push origin main" }, Wait, Ct);
        Task<Verdict?> nameless = desk.AskAsync(Request("mkdir exports"), Wait, Ct);

        Assert.Equal(0, desk.AnsweredOnPc(sessionId, call));

        Assert.False(asked.IsCompleted);
        Assert.False(nameless.IsCompleted);
        Assert.Equal(2, desk.Snapshot().Pending.Count);
        Assert.Empty(desk.Snapshot().Notices);
    }

    [Fact]
    public async Task Tells_the_screen_once_that_the_cards_left_and_adds_no_notice()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> first = desk.AskAsync(Request("mkdir exports") with { SessionId = "session-a" }, Wait, Ct);
        Task<Verdict?> second = desk.AskAsync(Request("dotnet build") with { SessionId = "session-a" }, Wait, Ct);
        // The event may come from several threads at once: none is lost here.
        var waitingAtEachChange = new System.Collections.Concurrent.ConcurrentQueue<int>();
        desk.Changed += (_, _) => waitingAtEachChange.Enqueue(desk.Snapshot().Pending.Count);

        desk.AnsweredOnPc("session-a");
        await Soon(Task.WhenAll(first, second));

        // The cards simply leave, as after a No on the PC: a notice would push « a besoin de toi » off the screen.
        Assert.Equal([0], waitingAtEachChange);
        Assert.Empty(desk.Snapshot().Notices);
    }

    [Fact]
    public async Task A_request_decided_on_the_tablet_is_not_said_answered_on_the_pc_when_its_call_then_runs()
    {
        ClaudeDesk desk = Desk();
        bool onPc = false;
        Task<Verdict?> asked = desk.AskAsync(Request() with { SessionId = "session-a", Call = "PowerShell\ngit push origin main" }, Wait, Ct, whenAnsweredOnPc: () => onPc = true);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);

        // The command the tablet allowed has run: Claude Code says so, as after every call.
        Assert.Equal(0, desk.AnsweredOnPc("session-a", "PowerShell\ngit push origin main"));

        Assert.Equal(Verdict.Allow, await Soon(asked));
        Assert.False(onPc);
        Assert.Contains("autorisé depuis la tablette", Assert.Single(File.ReadAllLines(DecisionsLog)), StringComparison.Ordinal);
        Assert.Empty(desk.Snapshot().Notices);
    }

    [Fact]
    public async Task An_allowance_from_the_tablet_answers_for_one_run_of_its_call()
    {
        // Two requests of one session for the same call: the run of the one the tablet allowed must not take the other
        // away, which nobody answered.
        ClaudeDesk desk = Desk();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        Task<Verdict?> twin = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(desk.Snapshot().Pending[0].Id, Verdict.Allow);
        Assert.Equal(Verdict.Allow, await Soon(allowed));

        Assert.Equal(0, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));
        Assert.False(twin.IsCompleted);
        Assert.Empty(desk.Snapshot().Notices);

        // The next run of that call is the twin's, answered on the PC.
        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));
        Assert.Null(await Soon(twin));
    }

    [Theory]
    [InlineData("session-b", "PowerShell\nmkdir twin")]
    [InlineData("session-a", "PowerShell\ndotnet build")]
    public async Task An_allowance_answers_for_the_run_of_its_own_call_in_its_own_session_only(string session, string call)
    {
        // The tablet allowed « mkdir twin » in session-a. Another call, or the same one in another session, was
        // answered on the PC: its run takes its own card away.
        ClaudeDesk desk = Desk();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(allowed);
        Task<Verdict?> onThePc = desk.AskAsync(Request("another") with { SessionId = session, Call = call }, Wait, Ct);

        Assert.Equal(1, desk.AnsweredOnPc(session, call));

        Assert.Null(await Soon(onThePc));
    }

    [Fact]
    public async Task The_end_of_a_turn_forgets_the_runs_expected_in_its_session_only()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(allowed);
        Task<Verdict?> twin = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);

        // Another session's turn ends: the run the tablet allowed in session-a is still expected.
        Assert.Equal(0, desk.AnsweredOnPc("session-b"));
        Assert.Equal(0, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));

        Assert.False(twin.IsCompleted);
        Assert.Single(desk.Snapshot().Pending);
    }

    [Fact]
    public async Task An_allowance_claude_code_no_longer_waited_for_expects_no_run()
    {
        ClaudeDesk desk = Desk();
        using var claudeCode = new CancellationTokenSource();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, claudeCode.Token);
        string id = Assert.Single(desk.Snapshot().Pending).Id;
        Task<Verdict?> twin = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        // The tablet answers once Claude Code has stopped waiting (the last registered runs first): its command will
        // not run for that answer.
        using CancellationTokenRegistration tablet = claudeCode.Token.Register(() => desk.Answer(id, Verdict.Allow));
        await claudeCode.CancelAsync();
        Assert.Equal(Verdict.Allow, await Soon(allowed));

        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));
        Assert.Null(await Soon(twin));
    }

    [Fact]
    public async Task The_end_of_a_turn_forgets_the_run_still_expected()
    {
        // The command the tablet allowed was interrupted: its run never comes, and must not stand for a later one.
        ClaudeDesk desk = Desk();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(allowed);
        Assert.Equal(0, desk.AnsweredOnPc("session-a"));

        Task<Verdict?> later = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);

        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));
        Assert.Null(await Soon(later));
    }

    [Fact]
    public async Task A_run_is_expected_for_an_hour_at_most()
    {
        // A session closed before its command ended never says so: the desk must not stay busy for ever.
        ClaudeDesk desk = Desk();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(allowed);

        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.False(desk.IsIdle);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(desk.IsIdle);
    }

    [Fact]
    public async Task A_run_expected_for_more_than_an_hour_no_longer_stands_for_a_later_one()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> allowed = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(allowed);
        _time.Advance(TimeSpan.FromHours(1));

        Task<Verdict?> later = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);

        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));
        Assert.Null(await Soon(later));
    }

    [Theory]
    [InlineData(Verdict.Deny)]
    [InlineData(Verdict.OnPc)]
    public async Task Only_an_allowance_expects_a_run(Verdict verdict)
    {
        // Refused, the command does not run; handed back to the PC, its run is the PC's answer.
        ClaudeDesk desk = Desk();
        Task<Verdict?> answered = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, verdict);
        await Soon(answered);
        Task<Verdict?> twin = desk.AskAsync(Request("mkdir twin") with { SessionId = "session-a", Call = "PowerShell\nmkdir twin" }, Wait, Ct);

        Assert.Equal(1, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir twin"));
        Assert.Null(await Soon(twin));
    }

    [Fact]
    public void A_request_that_names_no_call_is_not_taken_away_by_the_run_of_one()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request("?") with { SessionId = "session-a" }, Wait, Ct);

        Assert.Equal(0, desk.AnsweredOnPc("session-a", "PowerShell\nmkdir exports"));

        Assert.False(asked.IsCompleted);
        Assert.Single(desk.Snapshot().Pending);
    }

    [Fact]
    public async Task Is_idle_when_no_request_waits_and_no_run_is_expected()
    {
        // Idle, the service does not even read what Claude Code says of a call.
        ClaudeDesk desk = Desk();
        Assert.True(desk.IsIdle);

        Task<Verdict?> asked = desk.AskAsync(Request() with { SessionId = "session-a", Call = "PowerShell\ngit push origin main" }, Wait, Ct);
        Assert.False(desk.IsIdle);

        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(asked);
        Assert.False(desk.IsIdle);

        desk.AnsweredOnPc("session-a", "PowerShell\ngit push origin main");
        Assert.True(desk.IsIdle);
    }

    [Fact]
    public async Task The_tablet_cannot_answer_a_card_taken_away()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request() with { SessionId = "session-a" }, Wait, Ct);
        string id = Assert.Single(desk.Snapshot().Pending).Id;
        desk.AnsweredOnPc("session-a");

        Assert.Equal(AnswerResult.Unknown, desk.Answer(id, Verdict.Allow));

        Assert.Null(await Soon(asked));
        Assert.False(File.Exists(DecisionsLog));
    }

    [Fact]
    public async Task Lists_the_waiting_requests_oldest_first_and_answers_each_once()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> first = desk.AskAsync(Request("mkdir exports"), Wait, Ct);
        _time.Advance(TimeSpan.FromSeconds(2));
        Task<Verdict?> second = desk.AskAsync(Request("git push origin main"), Wait, Ct);

        IReadOnlyList<PermissionCard> pending = desk.Snapshot().Pending;
        Assert.Equal(["mkdir exports", "git push origin main"], pending.Select(c => c.Summary));
        Assert.NotEqual(pending[0].Id, pending[1].Id);

        Assert.Equal(AnswerResult.Done, desk.Answer(pending[0].Id, Verdict.Deny));
        Assert.Equal(AnswerResult.Unknown, desk.Answer(pending[0].Id, Verdict.Allow));
        Assert.Equal(AnswerResult.Unknown, desk.Answer("no-such-card", Verdict.Allow));
        Assert.Equal(Verdict.Deny, await Soon(first));
        Assert.False(second.IsCompleted);
    }

    [Fact]
    public async Task Logs_each_decision_taken_on_the_tablet()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(asked);

        string line = Assert.Single(await File.ReadAllLinesAsync(DecisionsLog, Ct));
        Assert.Contains("autorisé depuis la tablette", line, StringComparison.Ordinal);
        Assert.Contains("git push origin main", line, StringComparison.Ordinal);
        Assert.Contains("DEMO-101", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_a_refusal_and_keeps_a_command_of_several_lines_on_one_line()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request("git add .\ngit commit -m wip"), Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Deny);
        await Soon(asked);

        string line = Assert.Single(await File.ReadAllLinesAsync(DecisionsLog, Ct));
        Assert.Contains("refusé depuis la tablette", line, StringComparison.Ordinal);
        Assert.Contains("git add . ⏎ git commit -m wip", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_nothing_without_a_folder()
    {
        var desk = new ClaudeDesk(_time, new DecisionLog(null, _time));
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);

        Assert.Equal(Verdict.Allow, await Soon(asked));
        Assert.Empty(_folder.EnumerateFiles());
    }

    [Fact]
    public async Task Knows_which_session_waits_for_the_tablet()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request() with { SessionId = "session-a" }, Wait, Ct);

        Assert.True(desk.IsAsking("session-a"));
        Assert.False(desk.IsAsking("session-b"));
        Assert.False(desk.IsAsking(null));

        _time.Advance(Wait);
        await Soon(asked);
        Assert.False(desk.IsAsking("session-a"));
    }

    [Fact]
    public async Task Says_when_a_card_comes_and_goes()
    {
        ClaudeDesk desk = Desk();
        int changes = 0;
        desk.Changed += (_, _) => changes++;

        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);
        Assert.Equal(1, changes);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(asked);
        Assert.Equal(2, changes);

        desk.Notify(NoticeKind.Done, "DEMO-101");
        Assert.Equal(3, changes);
    }

    [Fact]
    public async Task Logs_nothing_when_the_tablet_did_not_decide()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);
        _time.Advance(Wait);
        await Soon(asked);

        Assert.False(File.Exists(DecisionsLog));
    }

    [Fact]
    public async Task Gives_no_decision_at_once_when_too_many_requests_wait()
    {
        ClaudeDesk desk = Desk();
        List<Task<Verdict?>> waiting = Enumerable.Range(0, ClaudeDesk.MaxPending).Select(i => desk.AskAsync(Request($"mkdir d{i}"), Wait, Ct)).ToList();

        Task<Verdict?> oneMore = desk.AskAsync(Request("mkdir one-more"), Wait, Ct);

        Assert.True(oneMore.IsCompleted);
        Assert.Null(await oneMore);
        Assert.Equal(ClaudeDesk.MaxPending, desk.Snapshot().Pending.Count);
        _time.Advance(Wait);
        await Soon(Task.WhenAll(waiting));
    }

    [Fact]
    public void Gives_the_pcs_time_with_its_state()
    {
        Assert.Equal(Now, Desk().Snapshot().Now);
    }

    [Fact]
    public void Says_when_claude_code_no_longer_waited_for_a_decision()
    {
        new DecisionLog(_folder.FullName, _time).Record(Card(), Verdict.Allow, delivered: false);

        Assert.Contains("autorisé depuis la tablette (Claude Code n'attendait plus)", Assert.Single(File.ReadAllLines(DecisionsLog)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_decision_handed_back_is_logged_as_delivered()
    {
        ClaudeDesk desk = Desk();
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, Ct);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);
        await Soon(asked);

        Assert.DoesNotContain("n'attendait plus", Assert.Single(File.ReadAllLines(DecisionsLog)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_that_comes_as_claude_code_stops_waiting_says_so()
    {
        ClaudeDesk desk = Desk();
        using var claudeCode = new CancellationTokenSource();
        // Claude Code stops waiting just as the tablet answers.
        desk.Changed += (_, _) =>
        {
            if (desk.Snapshot().Pending.Count == 0)
            {
                claudeCode.Cancel();
            }
        };
        Task<Verdict?> asked = desk.AskAsync(Request(), Wait, claudeCode.Token);
        desk.Answer(Assert.Single(desk.Snapshot().Pending).Id, Verdict.Allow);

        Assert.Equal(Verdict.Allow, await Soon(asked));
        Assert.Contains("autorisé depuis la tablette (Claude Code n'attendait plus)", Assert.Single(File.ReadAllLines(DecisionsLog)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_log_keeps_no_control_character_of_a_command()
    {
        // An escape sequence would erase or rewrite earlier lines when the log is shown in a terminal.
        PermissionCard card = Card() with { Summary = "git status" + (char)0x1B + "[1A" + (char)0x1B + "[2K · refusé" + (char)0x07 + (char)0x202E };

        new DecisionLog(_folder.FullName, _time).Record(card, Verdict.Deny);

        string line = Assert.Single(File.ReadAllLines(DecisionsLog));
        Assert.DoesNotContain(line, c => char.IsControl(c) || c == (char)0x202E);
    }

    [Fact]
    public void Writing_the_log_never_fails_a_decision()
    {
        var log = new DecisionLog("C:\\no\0such\\folder", _time);

        log.Record(Card(), Verdict.Allow);
    }

    private static PermissionCard Card() =>
        new("c1", "DEMO-101", "PowerShell", PermissionKind.Command, "git push origin main", null, "bookshelf", false, null, Now, Now + Wait);

    [Fact]
    public void Keeps_the_latest_notices_for_the_screen()
    {
        ClaudeDesk desk = Desk();
        desk.Notify(NoticeKind.NeedsYou, "DEMO-101");
        _time.Advance(TimeSpan.FromSeconds(30));
        desk.Notify(NoticeKind.Done, "DEMO-102");

        Assert.Equal([(NoticeKind.NeedsYou, "DEMO-101"), (NoticeKind.Done, "DEMO-102")], desk.Snapshot().Notices.Select(n => (n.Kind, n.Session)));
        Assert.Equal(2, desk.Snapshot().Notices.Select(n => n.Id).Distinct().Count());
    }

    [Fact]
    public void Forgets_a_notice_after_an_hour()
    {
        ClaudeDesk desk = Desk();
        desk.Notify(NoticeKind.Done, "DEMO-099");
        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.Single(desk.Snapshot().Notices);

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(desk.Snapshot().Notices);
    }

    [Fact]
    public void Keeps_twenty_notices_at_most()
    {
        ClaudeDesk desk = Desk();
        for (int i = 0; i < 25; i++)
        {
            desk.Notify(NoticeKind.NeedsYou, $"DEMO-{i}");
        }

        IReadOnlyList<Notice> notices = desk.Snapshot().Notices;
        Assert.Equal(20, notices.Count);
        Assert.Equal(("DEMO-5", "DEMO-24"), (notices[0].Session, notices[^1].Session));
    }
}
