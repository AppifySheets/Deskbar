using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;

namespace Deskbar.Core.Tasks;

// THE CLAUDE PROCESS A COMMENT WAITER BELONGS TO (task adccefa9). A waiter (claude-wait-hook.cmd, ClaudeSkill.WaitScript)
// polls its gen file every 2 seconds and only stops when that file goes or names a newer waiter. Nothing stopped it when
// its Claude process ended without a SessionEnd hook (a killed process, a closed VS Code window, Claude Code restarting
// its background sessions): measured on 2026-12-01 at 16:31, 33 of the machine's 44 waiter loops had no Claude process
// behind them, the oldest from the day before, each starting a ping.exe every 2 seconds for as long as the machine ran.
//
// So the waiter's client (ControlClient.RegisterWaiterAsync) names the Claude process above it when it registers
// (`--claude <pid>:<started>`), CommentInbox keeps it in the session's .claude file, and Deskbar retires the waiter of a
// process that is gone (CommentInbox.Orphans, swept every minute by the app): the gen file goes, and the loop exits at
// its next look, as it does for any retired waiter.
//
// The process is a pid AND its start time, in milliseconds since 1970 (UTC, from GetProcessTimes): a pid alone could name
// an unrelated process once Windows reuses it, and the waiter would then never be retired.
//
// The chain above the client, measured on 2026-12-01: Deskbar.exe (the client) <- cmd.exe (the waiter script, which
// `call`s the shim) <- bash.exe <- bash.exe (Claude Code runs a hook through Git Bash) <- claude.exe (the session's own
// process) <- claude.exe (its launcher) <- claude.exe (the background daemon, for a background session). The FIRST
// claude above is the session's process, which is the one whose end matters. A Claude Code installed with npm runs as
// node.exe, so node counts too; cmd, bash and Deskbar never do.
public sealed record ClaudeProcess(int Pid, long StartedMs)
{
    // How far up the walk goes: the measured chain reaches the session's process in four steps, so eight leaves room for a
    // wrapper or two without climbing to the user's shell.
    const int MostSteps = 8;

    static readonly IReadOnlyList<string> Names = ["claude", "node"];

    /// <summary>The option's text, "pid:started", as `--claude` carries it and the .claude file keeps it.</summary>
    public string Text => $"{Pid.ToString(CultureInfo.InvariantCulture)}:{StartedMs.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>A process from its text (<see cref="Text"/>); none for anything else, so a malformed value records no
    /// process and the waiter is kept as it was before this existed.</summary>
    public static Maybe<ClaudeProcess> Parse(string? text) =>
        text?.Split(':') is [var pid, var started]
        && int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0
        && long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var s)
            ? new ClaudeProcess(p, s)
            : Maybe<ClaudeProcess>.None;

    /// <summary>
    /// The nearest Claude process above <paramref name="self"/>, or none when the walk finds none (an older Claude Code, a
    /// hand-run `claude-wait`, a parent that cannot be read). <see cref="IProcessTree.Of"/> already ends the walk at a
    /// parent that is gone or younger than its child (a reused pid), so every step is a real ancestor.
    /// </summary>
    public static Maybe<ClaudeProcess> Above(IProcessTree tree, int self) =>
        Ancestors(tree, tree.Of(self), MostSteps)
            .Where(facts => Names.Contains(facts.Name, StringComparer.OrdinalIgnoreCase) && facts.Started is not null)
            .Select(facts => Maybe.From(new ClaudeProcess(facts.ProcessId, facts.Started!.Value.ToUnixTimeMilliseconds())))
            .FirstOrDefault(Maybe<ClaudeProcess>.None);

    // The processes above `from`, nearest first, at most `steps` of them. A parent of 0 is the tree's "none" (gone, younger
    // than its child, or unreadable), which ends the walk.
    static IEnumerable<Core.Domain.ProcessFacts> Ancestors(IProcessTree tree, Maybe<Core.Domain.ProcessFacts> from, int steps) =>
        steps > 0 && from is { HasValue: true } child && child.Value.ParentProcessId > 0
            && tree.Of(child.Value.ParentProcessId) is { HasValue: true } parent
            ? Ancestors(tree, parent, steps - 1).Prepend(parent.Value)
            : [];

    /// <summary>
    /// Whether this process still runs: its pid opens and started at the recorded moment. A pid that is gone, unreadable,
    /// or now names a process started at another moment (Windows reused it) is not this process.
    /// </summary>
    // The start time is read by the same call on both sides (GetProcessTimes, through ProcessTree), so a live process
    // matches to the millisecond; a second of slack still keeps a rounding difference from retiring a live waiter.
    public bool RunsIn(IProcessTree tree) =>
        tree.Of(Pid) is { HasValue: true } facts && facts.Value.Started is { } started
        && Math.Abs(started.ToUnixTimeMilliseconds() - StartedMs) <= 1000;
}
