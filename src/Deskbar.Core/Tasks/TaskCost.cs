using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A TASK COST IN CLAUDE TOKENS AND DOLLARS (task b0fd7957, Petre: "i want to calculate tokens and prices per task ...
// so i do an analysis later").
//
// A task's cost is the sum of the API calls its sessions made while they worked on it (ClaudeUsage reads them from the
// transcripts), priced at API list prices (ClaudePrices). It is STORED on the task (TaskItem.Cost) rather than computed on
// demand, because Claude Code deletes transcripts after 30 days (cleanupPeriodDays) and the point is analysis later: once a
// transcript is gone, the stored number is the only record left. So a recorded cost never shrinks (TaskBoard.RecordCosts):
// a smaller total means a transcript went missing, not that the task got cheaper.
//
// WHICH CALLS ARE THE TASK'S. A session can work on several tasks one after another, and the same session id then sits in
// each task's Sessions with its own Joined time. A call belongs to the task the session joined most recently before the
// call (a "stint"); the session's first stint reaches back to its start, because the first turn's calls (often the
// costliest one, loading the whole context) are made before the session runs `task join`. Ended is ignored on purpose: a
// session resumed after it ended keeps working on its task without a new stint, and a call nobody owns would simply be
// lost. A task's sessions can share calls (a fork repeats its parent's lines), so the task keeps each call once.
//
// Subagents' calls are in their own files under the session's folder and count for the session that started them.

/// <summary>One model's share of a task's cost: its tokens of every kind and their price.</summary>
public sealed record ModelCost(string Model, long Tokens, decimal Dollars);

/// <summary>One local day's share of a task's cost, for spend over time.</summary>
public sealed record DayCost(DateOnly Day, long Tokens, decimal Dollars);

/// <summary>
/// What a task's Claude sessions spent on it (task b0fd7957): the four kinds of tokens, their price at API list prices, the
/// number of calls, the largest prompt any call sent (the context's high-water mark), the time of the last call counted,
/// and the split by model and by local day. See the header of TaskCost.cs for which calls are counted.
/// </summary>
public sealed record TaskCost(
    long Input, long Written, long Read, long Output, decimal Dollars, int Calls, long LargestContext, DateTimeOffset Through,
    IReadOnlyList<ModelCost> Models, IReadOnlyList<DayCost> Days)
{
    /// <summary>Every token, of all four kinds.</summary>
    public long Tokens => Input + Written + Read + Output;

    /// <summary>
    /// Whether two costs record the same calls. The record's own equality compares the two lists by reference, so it would
    /// call every recomputed cost new and save the task file on every scan.
    /// </summary>
    public bool SameAs(TaskCost other) =>
        Calls == other.Calls && Tokens == other.Tokens && Dollars == other.Dollars && Through == other.Through;

    /// <summary>
    /// The cost of these calls, or none when there are none. Days are the calls' dates in <paramref name="zone"/>, the
    /// user's own, so "today" is the user's today. Dollars are rounded to a hundredth of a cent.
    /// </summary>
    public static Maybe<TaskCost> Of(IEnumerable<UsageCall> calls, TimeZoneInfo zone)
    {
        var all = calls.ToArray();
        return all.Length == 0
            ? Maybe<TaskCost>.None
            : new TaskCost(all.Sum(c => c.Input), all.Sum(c => c.Written), all.Sum(c => c.Read), all.Sum(c => c.Output),
                Rounded(all.Sum(c => c.Dollars)), all.Length, all.Max(c => c.Prompt), all.Max(c => c.At),
                all.GroupBy(c => c.Model)
                    .Select(g => new ModelCost(g.Key, g.Sum(c => c.Tokens), Rounded(g.Sum(c => c.Dollars))))
                    .OrderByDescending(m => m.Dollars).ToArray(),
                all.GroupBy(c => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(c.At, zone).DateTime))
                    .Select(g => new DayCost(g.Key, g.Sum(c => c.Tokens), Rounded(g.Sum(c => c.Dollars))))
                    .OrderBy(d => d.Day).ToArray());
    }

    static decimal Rounded(decimal dollars) => Math.Round(dollars, 4, MidpointRounding.AwayFromZero);
}

public static class TaskCosts
{
    /// <summary>A session's time on one task: from when it joined, until it joined another (see the header).</summary>
    public sealed record Stint(Guid Task, DateTimeOffset From);

    /// <summary>
    /// How long a closed task keeps being recomputed after its last change, so the calls its session made while finishing
    /// (after the last scan, before the close) are still counted. After that its cost is final.
    /// </summary>
    public static readonly TimeSpan SettleAfterClose = TimeSpan.FromDays(1);

    /// <summary>
    /// Every session on the board with its stints, oldest first. The first stint starts at the beginning of time: the
    /// session's calls before it joined anything are the first task's (see the header).
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Stint>> StintsOf(IEnumerable<TaskItem> tasks) =>
        tasks.SelectMany(task => task.Sessions.Select(session => (session.Id, Stint: new Stint(task.Id, session.Joined))))
            .GroupBy(pair => pair.Id)
            .ToDictionary(group => group.Key, group => Opened(group.Select(pair => pair.Stint).OrderBy(s => s.From).ToArray()));

    static IReadOnlyList<Stint> Opened(Stint[] stints) => [stints[0] with { From = DateTimeOffset.MinValue }, .. stints.Skip(1)];

    /// <summary>The task a session's call at <paramref name="at"/> belongs to: the one it joined last before then.</summary>
    public static Maybe<Guid> OwnerOf(IReadOnlyList<Stint> stints, DateTimeOffset at) =>
        stints.Where(s => s.From <= at).Select(s => Maybe.From(s.Task)).LastOrDefault(Maybe<Guid>.None);

    /// <summary>
    /// Whether a task's cost is still to be (re)computed at <paramref name="now"/>: it has sessions, and it is open, was
    /// changed within <see cref="SettleAfterClose"/>, or has no cost recorded yet (a task closed before costs were kept,
    /// counted once while its transcripts still exist).
    /// </summary>
    public static bool Due(TaskItem task, DateTimeOffset now) =>
        task.Sessions.Count > 0 && (task.IsOpen || task.UpdatedAt > now - SettleAfterClose || task.Cost.HasNoValue);

    /// <summary>
    /// The task's cost from its sessions' calls (<paramref name="callsOf"/>: a session id's calls, its subagents' included),
    /// keeping only the calls that are this task's by <paramref name="stints"/>, each once. None when it has no calls.
    /// </summary>
    public static Maybe<TaskCost> CostOf(
        TaskItem task, IReadOnlyDictionary<string, IReadOnlyList<Stint>> stints,
        Func<string, IReadOnlyList<UsageCall>> callsOf, TimeZoneInfo zone) =>
        TaskCost.Of(task.Sessions.Select(s => s.Id).Distinct()
            .SelectMany(id => stints.TryGetValue(id, out var own)
                ? callsOf(id).Where(call => OwnerOf(own, call.At).Map(owner => owner == task.Id).GetValueOrDefault())
                : [])
            .DistinctBy(call => call.Key), zone);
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
