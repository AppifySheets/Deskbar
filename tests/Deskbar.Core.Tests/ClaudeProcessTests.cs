using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests;

// Task adccefa9: a comment waiter ends with its Claude process. The waiter's client names the Claude process above it
// (ClaudeProcess.Above), CommentInbox keeps it in the session's .claude file, and the app's sweep retires the waiter of a
// process that has gone (CommentInbox.Orphans, RetireOrphan).
public sealed class ClaudeProcessTests : IDisposable
{
    static readonly DateTimeOffset Morning = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-orphans-" + Guid.NewGuid().ToString("N"));
    readonly FakeProcessTree tree = new();

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    // The chain measured on 2026-12-01, child first: the client, the waiter script's cmd, Git Bash twice, the session's
    // claude.exe, its launcher and the background daemon. Each started a minute before the one below it.
    void MeasuredChain() =>
        new (string Name, int Pid)[]
            {
                ("Deskbar", 10), ("cmd", 11), ("bash", 12), ("bash", 13), ("claude", 14), ("claude", 15), ("claude", 16),
            }
            .Select((process, i) => (process, parent: i < 6 ? 11 + i : 0, started: Morning.AddMinutes(-i)))
            .ToList()
            .ForEach(x => tree.Processes[x.process.Pid] = new ProcessFacts(x.process.Pid, x.process.Name, x.parent, x.started));

    [Fact]
    public void The_nearest_claude_above_the_client_is_the_sessions_process()
    {
        MeasuredChain();

        var found = ClaudeProcess.Above(tree, 10);

        Assert.Equal(new ClaudeProcess(14, Morning.AddMinutes(-4).ToUnixTimeMilliseconds()), found.Value);
    }

    [Fact]
    public void No_claude_above_the_client_records_none()
    {
        tree.Chain(("Deskbar", 10), ("cmd", 11), ("pwsh", 12));

        Assert.True(ClaudeProcess.Above(tree, 10).HasNoValue);
    }

    // A parent the tree cannot read (gone, or younger than its child: a reused pid) ends the walk, so a claude above the
    // break is never taken for the waiter's.
    [Fact]
    public void The_walk_stops_where_the_chain_breaks()
    {
        MeasuredChain();
        tree.Processes.Remove(13);

        Assert.True(ClaudeProcess.Above(tree, 10).HasNoValue);
    }

    [Fact]
    public void The_text_round_trips_and_a_malformed_one_is_none()
    {
        Assert.Equal(new ClaudeProcess(4321, 1764600000000), ClaudeProcess.Parse(new ClaudeProcess(4321, 1764600000000).Text).Value);
        new[] { null, "", "4321", "4321:", ":5", "x:5", "-1:5", "0:5", "4321:5:6", "4321:-5" }
            .ToList()
            .ForEach(text => Assert.True(ClaudeProcess.Parse(text).HasNoValue, $"\"{text}\" should not parse"));
    }

    // A pid Windows gave to a newer process is not the recorded one.
    [Fact]
    public void A_reused_pid_does_not_run_the_recorded_process()
    {
        var recorded = new ClaudeProcess(14, Morning.ToUnixTimeMilliseconds());
        tree.Processes[14] = new ProcessFacts(14, "claude", 0, Morning);
        Assert.True(recorded.RunsIn(tree));

        tree.Processes[14] = new ProcessFacts(14, "notepad", 0, Morning.AddHours(1));
        Assert.False(recorded.RunsIn(tree));

        tree.Processes.Remove(14);
        Assert.False(recorded.RunsIn(tree));
    }

    [Fact]
    public void The_client_option_is_parsed_and_a_bad_value_dropped()
    {
        Assert.Equal(new ClaudeProcess(14, 99), ControlArguments.ParseClaudeHook(["--claude", "14:99", "--json", "{}"]).Value.Claude);
        Assert.Null(ControlArguments.ParseClaudeHook(["--claude", "nonsense", "--json", "{}"]).Value.Claude);
    }

    // --- the inbox: a waiter whose process has gone ------------------------------------------------------------------

    CommentInbox Inbox() => new(folder, () => Morning, tree);

    string Gen(string session) => Path.Combine(folder, session + ".gen");

    string ProcessFile(string session) => Path.Combine(folder, session + ".claude");

    // The gen file stays the one number every Deskbar and every waiter script reads; the process has a file of its own.
    [Fact]
    public void The_process_goes_beside_the_gen_file_which_keeps_one_number()
    {
        var waiter = Inbox().Register("s1", process: new ClaudeProcess(14, 99)).Value;

        Assert.Equal(waiter.Generation.ToString(), File.ReadAllText(Gen("s1")));
        Assert.Equal("14:99", File.ReadAllText(ProcessFile("s1")));
    }

    // A later waiter with no process found must not inherit the earlier one's: its process file goes.
    [Fact]
    public void A_registration_without_a_process_drops_the_earlier_one()
    {
        var inbox = Inbox();
        inbox.Register("s1", process: new ClaudeProcess(14, 1));

        inbox.Register("s1");

        Assert.False(File.Exists(ProcessFile("s1")));
        Assert.False(inbox.Lapsed("s1"));
        Assert.Empty(inbox.Orphans());
    }

    // Two looks a thread hop apart: a process that only failed to open the first time is alive at the retire, and stays.
    [Fact]
    public void A_process_seen_again_at_the_retire_keeps_its_waiter()
    {
        var inbox = Inbox();
        inbox.Register("s1", process: new ClaudeProcess(14, Morning.ToUnixTimeMilliseconds()));
        var orphan = Assert.Single(inbox.Orphans());

        tree.Processes[14] = new ProcessFacts(14, "claude", 0, Morning);

        Assert.False(inbox.RetireOrphan(orphan));
        Assert.True(File.Exists(Gen("s1")));
    }

    // Retire and Forget take the process file with the gen file.
    [Fact]
    public void Retire_and_forget_take_the_process_file_too()
    {
        var inbox = Inbox();
        inbox.Register("s1", process: new ClaudeProcess(14, 1));
        inbox.Register("s2", process: new ClaudeProcess(15, 1));

        inbox.Retire("s1");
        inbox.Forget("s2");

        Assert.False(File.Exists(ProcessFile("s1")));
        Assert.False(File.Exists(ProcessFile("s2")));
    }

    [Fact]
    public void A_waiter_lapses_once_its_claude_process_has_gone()
    {
        tree.Processes[14] = new ProcessFacts(14, "claude", 0, Morning);
        var inbox = Inbox();
        inbox.Register("s1", process: new ClaudeProcess(14, Morning.ToUnixTimeMilliseconds()));
        Assert.False(inbox.Lapsed("s1"));
        Assert.Empty(inbox.Orphans());

        tree.Processes.Remove(14);

        Assert.True(inbox.Lapsed("s1"));
        var orphan = Assert.Single(inbox.Orphans());
        Assert.Equal("s1", orphan.SessionId);
        Assert.True(inbox.RetireOrphan(orphan));
        Assert.False(File.Exists(Gen("s1")));
        Assert.False(File.Exists(ProcessFile("s1")));
    }

    // A waiter with no process recorded (an older client, or none found above it) keeps the roads it had: never an orphan.
    [Fact]
    public void A_waiter_with_no_process_recorded_is_never_an_orphan()
    {
        var inbox = Inbox();
        inbox.Register("s1");

        Assert.False(inbox.Lapsed("s1"));
        Assert.Empty(inbox.Orphans());
    }

    // The look runs off the UI thread and the retire on it: a session resumed in a new process between the two has a fresh
    // waiter, which must stay.
    [Fact]
    public void A_registration_after_the_look_keeps_its_waiter()
    {
        var inbox = Inbox();
        inbox.Register("s1", process: new ClaudeProcess(14, 1));
        var orphan = Assert.Single(inbox.Orphans());

        tree.Processes[20] = new ProcessFacts(20, "claude", 0, Morning);
        new CommentInbox(folder, () => Morning.AddSeconds(5), tree).Register("s1", process: new ClaudeProcess(20, Morning.ToUnixTimeMilliseconds()));

        Assert.False(inbox.RetireOrphan(orphan));
        Assert.True(File.Exists(Gen("s1")));
        Assert.Empty(inbox.Orphans());
    }

    // The inbox itself stays: the session's message waits there for its next real waiter, as after any retire.
    [Fact]
    public void Retiring_an_orphan_keeps_its_inbox()
    {
        var inbox = Inbox();
        inbox.Register("s1", process: new ClaudeProcess(14, 1));
        inbox.Deliver("s1", "the user's comment");

        inbox.Orphans().ToList().ForEach(orphan => inbox.RetireOrphan(orphan));

        Assert.True(inbox.Waiting("s1"));
        Assert.Equal("the user's comment", inbox.Take("s1").Value.Trim());
    }

    // Task 26b050e2: a Stop's registration that reaches a busy pipe only after the session's waiter was retired (the new
    // process's SessionStart, a Deskbar resume) comes from the process being replaced. Retire deleted the gen file, so it
    // used to be taken, and with its Claude already gone its client recorded no process: an orphan alive for a month.
    static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();

    string Retired(string session) => Path.Combine(folder, session + ".retired");

    [Fact]
    public void A_late_ask_from_before_a_retire_with_no_process_is_refused()
    {
        var inbox = Inbox();
        inbox.Register("s1", asked: Ms(Morning.AddMinutes(-5)));
        inbox.Retire("s1");

        var late = inbox.Register("s1", asked: Ms(Morning.AddSeconds(-3)));

        Assert.True(late.IsFailure);
        Assert.False(File.Exists(Gen("s1")));
        Assert.True(inbox.Lapsed("s1"));
    }

    [Fact]
    public void A_late_ask_naming_a_gone_process_is_refused()
    {
        var inbox = Inbox();
        inbox.Retire("s1");

        Assert.True(inbox.Register("s1", asked: Ms(Morning.AddSeconds(-3)), process: new ClaudeProcess(14, 1)).IsFailure);
        Assert.False(File.Exists(Gen("s1")));
    }

    // A process that still runs is a real waiter (a retire Deskbar misjudged): kept, and the process check retires it later.
    [Fact]
    public void A_late_ask_naming_a_live_process_is_kept()
    {
        tree.Processes[14] = new ProcessFacts(14, "claude", 0, Morning.AddHours(-1));
        var inbox = Inbox();
        inbox.Retire("s1");

        var late = inbox.Register("s1", asked: Ms(Morning.AddSeconds(-3)), process: new ClaudeProcess(14, Ms(Morning.AddHours(-1))));

        Assert.True(late.IsSuccess);
        Assert.False(inbox.Lapsed("s1"));
    }

    // The next turn's Stop asks after the retire: taken, and the retire's file goes with it.
    [Fact]
    public void An_ask_after_the_retire_registers_and_clears_it()
    {
        var inbox = Inbox();
        inbox.Retire("s1");
        Assert.True(File.Exists(Retired("s1")));

        Assert.True(inbox.Register("s1", asked: Ms(Morning)).IsSuccess);
        Assert.False(File.Exists(Retired("s1")));
        Assert.False(inbox.Lapsed("s1"));
    }

    // The waiter a SessionStart registers races the same start's retire, but always belongs to the new process.
    [Fact]
    public void A_start_waiter_is_never_refused_by_the_retire()
    {
        var inbox = Inbox();
        inbox.Retire("s1");

        Assert.True(inbox.Register("s1", asked: Ms(Morning.AddMilliseconds(-40)), atStart: true).IsSuccess);
    }

    // A registration with no ask time (a hand-run claude-wait) is taken as before.
    [Fact]
    public void A_registration_without_an_ask_time_is_taken_after_a_retire()
    {
        var inbox = Inbox();
        inbox.Retire("s1");

        Assert.True(inbox.Register("s1").IsSuccess);
    }

    // The sweep's retire leaves the same mark: the gone process's own late ask records no process and is refused.
    [Fact]
    public void A_late_ask_after_the_orphan_sweep_is_refused()
    {
        var inbox = Inbox();
        inbox.Register("s1", asked: Ms(Morning.AddMinutes(-5)), process: new ClaudeProcess(14, 1));
        Assert.True(inbox.RetireOrphan(Assert.Single(inbox.Orphans())));

        Assert.True(inbox.Register("s1", asked: Ms(Morning.AddSeconds(-30))).IsFailure);
        Assert.False(File.Exists(Gen("s1")));
    }

    // A mark outlives any late ask by far after RetiredKept, so the sweep's prune takes it; a fresh one stays.
    [Fact]
    public void Old_retire_marks_are_pruned_and_fresh_ones_kept()
    {
        new CommentInbox(folder, () => Morning - CommentInbox.RetiredKept - TimeSpan.FromMinutes(1), tree).Retire("old");
        Inbox().Retire("fresh");

        Inbox().PruneRetired();

        Assert.False(File.Exists(Retired("old")));
        Assert.True(File.Exists(Retired("fresh")));
    }

    [Fact]
    public void Forget_takes_the_retire_mark_too()
    {
        var inbox = Inbox();
        inbox.Retire("s1");

        inbox.Forget("s1");

        Assert.False(File.Exists(Retired("s1")));
    }

    // Without a process tree (the inbox before this existed, and tests that do not need it) nothing is ever an orphan.
    [Fact]
    public void Without_a_process_tree_nothing_is_an_orphan()
    {
        var inbox = new CommentInbox(folder, () => Morning);
        inbox.Register("s1", process: new ClaudeProcess(14, 1));

        Assert.False(inbox.Lapsed("s1"));
        Assert.Empty(inbox.Orphans());
    }
}
