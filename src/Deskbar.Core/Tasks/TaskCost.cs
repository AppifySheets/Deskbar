using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A TASK COST IN CLAUDE TOKENS AND DOLLARS (task b0fd7957, Petre: "i want to calculate tokens and prices per task ...
// so i do an analysis later").
//
// A task's cost is the sum of the API calls its sessions made while they worked on it (ClaudeUsage reads them from the
// transcripts), priced at API list prices (ClaudePrices). It is STORED on the task (TaskItem.Cost) rather than computed on
// demand, because Claude Code deletes transcripts after 30 days (cleanupPeriodDays) and the point is analysis later: once a
// transcript is gone, the stored number is the only record left.
//
// ONE PART PER SESSION, AND A PART NEVER SHRINKS (TaskCost.MergedWith, used by TaskBoard.RecordCosts). The cost is kept
// as one part per session rather than as one total, so a session whose transcript is gone keeps its part while the task's
// other sessions keep adding theirs. A recount of a session that finds fewer calls than its part holds (a transcript or a
// subagent's file went missing) keeps the part; one that finds at least as many replaces it. A single total could only
// choose between freezing (refusing every smaller recount while the task keeps spending) and losing the gone session's
// spend (accepting the recount once it passes the old count); the review of the first version found both.
//
// WHICH CALLS ARE THE TASK'S. A session can work on several tasks one after another, and the same session id then sits in
// each task's Sessions. A call belongs to the task the session joined most recently before the call (a "stint"). Each
// entry gives a stint at its Joined and, when the session joined that task before and has rejoined since, another at its
// FirstJoined (TaskSession.FirstJoined): a rejoin restamps Joined, and without the first stint the task's early calls
// would fall to whichever task the session joined in between. The session's first stint reaches back to its start,
// because the first turn's calls (often the costliest, loading the whole context) come before the session runs `task
// join`. Ended is ignored on purpose: a session resumed after it ended keeps working on its task without a new stint, and
// a call nobody owns would be lost.
//
// ONE CALL, ONE SESSION. A fork or a resumed copy starts its transcript with its parent's lines: same message and request
// ids, same timestamps, its own session id written over the parent's (measured 2026-11-28: 3,452 of 8,599 call keys in
// the latest 400 transcripts sit in more than one file, and in every copy the line names the file it is in). So the
// transcript cannot say which session really made a call. A call found in several sessions' transcripts goes to the
// session that first joined a task earliest: the parent joined before its copy existed. This is decided across every
// session one scan reads (TaskCosts.CostsOf), not per task, so a fork that joins another task does not count its parent's
// calls there again. What it cannot see is a parent whose task is closed and final (not read any more): a copy of such a
// session on another task counts the copied calls again. Rare, and the price of not reading every transcript forever.
//
// Subagents' calls are in their own files under the session's folder and count for the session that started them.

/// <summary>One model's share of a cost: its tokens of every kind and their price.</summary>
public sealed record ModelCost(string Model, long Tokens, decimal Dollars);

/// <summary>One local day's share of a cost, for spend over time.</summary>
public sealed record DayCost(DateOnly Day, long Tokens, decimal Dollars);

/// <summary>
/// What one session spent on one task (task b0fd7957): the four kinds of tokens, their price at API list prices, the
/// number of calls, the largest prompt any call sent (the context's high-water mark), the time of the last call counted,
/// and the split by model and by local day.
/// </summary>
public sealed record SessionCost(
    string Session, long Input, long Written, long Read, long Output, decimal Dollars, int Calls, long LargestContext,
    DateTimeOffset Through, IReadOnlyList<ModelCost> Models, IReadOnlyList<DayCost> Days)
{
    /// <summary>
    /// Whether two parts record the same calls. The record's own equality compares the lists by reference, so it would
    /// call every recount new and save the task file on every scan.
    /// </summary>
    public bool SameAs(SessionCost other) =>
        Session == other.Session && Calls == other.Calls && Input == other.Input && Written == other.Written
        && Read == other.Read && Output == other.Output && Dollars == other.Dollars && Through == other.Through;

    /// <summary>
    /// The part these calls make, or none when there are none. Days are the calls' dates in <paramref name="zone"/>, the
    /// user's own, so "today" is the user's today. Dollars are rounded to a hundredth of a cent.
    /// </summary>
    public static Maybe<SessionCost> Of(string session, IEnumerable<UsageCall> calls, TimeZoneInfo zone)
    {
        var all = calls.ToArray();
        return all.Length == 0
            ? Maybe<SessionCost>.None
            : new SessionCost(session, all.Sum(c => c.Input), all.Sum(c => c.Written), all.Sum(c => c.Read),
                all.Sum(c => c.Output), TaskCost.Rounded(all.Sum(c => c.Dollars)), all.Length, all.Max(c => c.Prompt),
                all.Max(c => c.At),
                all.GroupBy(c => c.Model)
                    .Select(g => new ModelCost(g.Key, g.Sum(c => c.Tokens), TaskCost.Rounded(g.Sum(c => c.Dollars)))).ToArray(),
                all.GroupBy(c => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(c.At, zone).DateTime))
                    .Select(g => new DayCost(g.Key, g.Sum(c => c.Tokens), TaskCost.Rounded(g.Sum(c => c.Dollars)))).ToArray());
    }
}

/// <summary>
/// What a task's Claude sessions spent on it (task b0fd7957), one part per session, with the totals across them. See the
/// header of TaskCost.cs for which calls are counted and why the parts never shrink.
/// </summary>
public sealed record TaskCost(IReadOnlyList<SessionCost> Sessions)
{
    public long Input => Sessions.Sum(s => s.Input);
    public long Written => Sessions.Sum(s => s.Written);
    public long Read => Sessions.Sum(s => s.Read);
    public long Output => Sessions.Sum(s => s.Output);
    public decimal Dollars => Sessions.Sum(s => s.Dollars);
    public int Calls => Sessions.Sum(s => s.Calls);
    public long LargestContext => Sessions.Select(s => s.LargestContext).DefaultIfEmpty(0).Max();
    public DateTimeOffset Through => Sessions.Select(s => s.Through).DefaultIfEmpty(DateTimeOffset.MinValue).Max();

    /// <summary>Every token, of all four kinds.</summary>
    public long Tokens => Input + Written + Read + Output;

    /// <summary>The split by model across the sessions, costliest first.</summary>
    public IReadOnlyList<ModelCost> Models =>
        Sessions.SelectMany(s => s.Models).GroupBy(m => m.Model)
            .Select(g => new ModelCost(g.Key, g.Sum(m => m.Tokens), g.Sum(m => m.Dollars)))
            .OrderByDescending(m => m.Dollars).ToArray();

    /// <summary>The split by local day across the sessions, oldest first.</summary>
    public IReadOnlyList<DayCost> Days =>
        Sessions.SelectMany(s => s.Days).GroupBy(d => d.Day)
            .Select(g => new DayCost(g.Key, g.Sum(d => d.Tokens), g.Sum(d => d.Dollars)))
            .OrderBy(d => d.Day).ToArray();

    /// <summary>Whether two costs hold the same parts (see SessionCost.SameAs for why not the record's equality).</summary>
    public bool SameAs(TaskCost other) =>
        Sessions.Count == other.Sessions.Count
        && Sessions.All(part => other.Sessions.Any(o => o.SameAs(part)));

    /// <summary>
    /// This recorded cost with a fresh count laid over it: each session's part from the count when it holds at least as
    /// many calls as the recorded one, the recorded part otherwise, and parts only one side has kept as they are.
    /// </summary>
    public TaskCost MergedWith(TaskCost fresh) =>
        new(Sessions.Select(had => fresh.Sessions.FirstOrDefault(f => f.Session == had.Session) is { } now && now.Calls >= had.Calls ? now : had)
            .Concat(fresh.Sessions.Where(f => Sessions.All(had => had.Session != f.Session)))
            .ToArray());

    internal static decimal Rounded(decimal dollars) => Math.Round(dollars, 4, MidpointRounding.AwayFromZero);
}

public static class TaskCosts
{
    /// <summary>A session's time on one task: from when it joined, until it joined another (see the header).</summary>
    public sealed record Stint(Guid Task, DateTimeOffset From);

    /// <summary>
    /// How long a closed task keeps being recounted after its last change, so the calls its session made while finishing
    /// (after the last scan, before the close) still count. After that its cost is final.
    /// </summary>
    public static readonly TimeSpan SettleAfterClose = TimeSpan.FromDays(1);

    /// <summary>
    /// Every session on the board with its stints, oldest first: one at each entry's Joined and one at its FirstJoined when
    /// the session rejoined. The first stint starts at the beginning of time (see the header).
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Stint>> StintsOf(IEnumerable<TaskItem> tasks) =>
        tasks.SelectMany(task => task.Sessions.SelectMany(session =>
                new[] { session.FirstJoined.GetValueOrDefault(session.Joined), session.Joined }.Distinct()
                    .Select(from => (session.Id, Stint: new Stint(task.Id, from)))))
            .GroupBy(pair => pair.Id)
            .ToDictionary(group => group.Key, group => Opened(group.Select(pair => pair.Stint).OrderBy(s => s.From).ToArray()));

    static IReadOnlyList<Stint> Opened(Stint[] stints) => [stints[0] with { From = DateTimeOffset.MinValue }, .. stints.Skip(1)];

    /// <summary>The task a session's call at <paramref name="at"/> belongs to: the one it joined last before then.</summary>
    public static Maybe<Guid> OwnerOf(IReadOnlyList<Stint> stints, DateTimeOffset at) =>
        stints.Where(s => s.From <= at).Select(s => Maybe.From(s.Task)).LastOrDefault(Maybe<Guid>.None);

    /// <summary>
    /// Whether a task's cost is still to be counted at <paramref name="now"/>: it has sessions, and it is open, was changed
    /// within <see cref="SettleAfterClose"/>, or has no cost recorded yet (a task closed before costs were kept, counted
    /// once while its transcripts still exist).
    /// </summary>
    public static bool Due(TaskItem task, DateTimeOffset now) =>
        task.Sessions.Count > 0 && (task.IsOpen || task.UpdatedAt > now - SettleAfterClose || task.Cost.HasNoValue);

    /// <summary>
    /// The costs of the <paramref name="due"/> tasks from their sessions' calls (<paramref name="callsOf"/>: a session id's
    /// calls, its subagents' included). Each call counts once across every session read here, for the session that first
    /// joined a task earliest (see the header), and then for the task that session's stints give it. Tasks whose sessions
    /// made no call of theirs are left out.
    /// </summary>
    public static IReadOnlyList<(Guid Id, TaskCost Cost)> CostsOf(
        IReadOnlyList<TaskItem> board, IReadOnlyList<TaskItem> due, Func<string, IReadOnlyList<UsageCall>> callsOf,
        TimeZoneInfo zone)
    {
        var stints = StintsOf(board);
        var firstJoined = board.SelectMany(t => t.Sessions).GroupBy(s => s.Id)
            .ToDictionary(g => g.Key, g => g.Min(s => s.FirstJoined.GetValueOrDefault(s.Joined)));
        var dueIds = due.Select(t => t.Id).ToHashSet();
        // Sessions in the order they first joined: the earliest claims a call first, a later copy finds it taken.
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var owned = due.SelectMany(t => t.Sessions).Select(s => s.Id).Distinct()
            .OrderBy(id => firstJoined[id]).ThenBy(id => id, StringComparer.Ordinal)
            .Select(id => (Session: id, Calls: callsOf(id).Where(call => claimed.Add(call.Key)).ToArray()))
            .ToArray();
        return owned
            .SelectMany(o => o.Calls.Select(call => (o.Session, Task: OwnerOf(stints[o.Session], call.At), Call: call)))
            .Where(x => x.Task.HasValue && dueIds.Contains(x.Task.Value))
            .GroupBy(x => x.Task.Value)
            .Select(byTask => (byTask.Key, new TaskCost(byTask.GroupBy(x => x.Session)
                .Select(bySession => SessionCost.Of(bySession.Key, bySession.Select(x => x.Call), zone))
                .Where(part => part.HasValue).Select(part => part.Value).ToArray())))
            .ToArray();
    }
}

/// <summary>
/// A task's cost in words, for the task window's chip and its tooltip (task b0fd7957). Invariant culture, so a dollar
/// amount reads the same on every machine.
/// </summary>
public static class TaskCostText
{
    /// <summary>The chip: dollars and tokens, "$14.20 · 3.1M tokens".</summary>
    public static string Chip(TaskCost cost) => $"{Dollars(cost.Dollars)} · {Tokens(cost.Tokens)} tokens";

    /// <summary>The tooltip: the four kinds of tokens in plain words, the largest context, the split by model, the last call.</summary>
    public static string Breakdown(TaskCost cost) =>
        string.Join("\n",
            $"{Dollars(cost.Dollars)} at API list prices, over {cost.Calls.ToString(CultureInfo.InvariantCulture)} calls",
            $"Context loaded (cache writes): {Tokens(cost.Written)} tokens",
            $"Context re-read (cache reads): {Tokens(cost.Read)} tokens",
            $"Written by Claude (output): {Tokens(cost.Output)} tokens",
            $"Plain input: {Tokens(cost.Input)} tokens",
            $"Largest context: {Tokens(cost.LargestContext)} tokens",
            "By model: " + string.Join(", ", cost.Models.Select(m => $"{ModelName(m.Model)} {Dollars(m.Dollars)}")),
            $"Last call counted: {cost.Through.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture)}");

    /// <summary>Dollars to the cent, "&lt;$0.01" for less than a cent that is not nothing.</summary>
    public static string Dollars(decimal dollars) =>
        dollars is > 0m and < 0.01m ? "<$0.01" : "$" + dollars.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>A token count the way people say it: 812, 96k, 3.1M.</summary>
    public static string Tokens(long tokens) => tokens switch
    {
        >= 1_000_000 => (tokens / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (tokens / 1_000d).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => tokens.ToString(CultureInfo.InvariantCulture),
    };

    // "claude-opus-5-5" as "opus-5-5": the prefix every id shares says nothing.
    static string ModelName(string model) => model.StartsWith("claude-", StringComparison.Ordinal) ? model["claude-".Length..] : model;
}
