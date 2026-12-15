using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tasks;

// THE MAIN PC (Deskbar task 8875a256, "One main Deskbar takes labelled threads"). Every Deskbar signed in to gh as the same
// login asks GitHub for the same labelled threads, and before this the first PC to post a claim won the thread
// (InboxRules.EarliestClaim). On 2026-12-14 that was TERMINAL-SRV, an unpaired PC the person never reads: it claimed
// stock-deploy#595 41 s after the label, and the task sat on a board nobody looks at. Standing a paired server down
// (Deskbar #1250) did not cover an unpaired PC, which still raced.
//
// So exactly one PC per login is the MAIN one, and only it runs the Claude inbox. The person picks it, in Manage ("Make
// this PC the main one") or with `main-pc this`; nothing ever picks it on its own. Electing one by itself ("the first PC
// that is not a server") was weighed and turned down: the always-on server updates and looks first, so it would win the
// election exactly as it won the race. Until the person picks, NO PC takes a labelled thread.
//
// WHERE IT LIVES: a private gist of the login, one file (FileName) holding this record as JSON. GitHub is the one place
// every PC with that login can read, paired or not; the remote link reaches only paired PCs, which is how #595 got lost.
// Each PC reads it once a minute (App.MainPc.cs) and keeps the last answer in its own state (AppState.MainPcId), so a PC
// that cannot reach GitHub carries on with what it last read and never starts claiming because it is unsure.
//
// A PC that runs sessions for another one (AppState.RemoteServer) is never main, paired or not (the person, 2026-12-14:
// "only one deskbar is primary and the remote pc is never it"): it cannot be picked, and should it be named by a gist a
// PC wrote before its role was switched on, its inbox stays off all the same (AppState.ClaudeInboxInEffect).
//
// CLAIMS LEFT OVER FROM BEFORE (Deskbar task ee1dd4d3). Threads another PC of the login claimed before the person picked a
// main PC stayed on that PC's board, and the main PC remembered them as lost for good (AppState.InboxLeftAlone): stock PR
// 754's author answered on 2026-12-15 and only IT-PC094's board heard it. On the main PC another machine's claim under this
// login therefore counts for nothing, and such a thread is taken over once something is asked on it after that claim
// (ClaudeInbox's `sole`, InboxRules.EarliestClaim and StaleClaimAt).
public sealed record MainPcMark(
    [property: JsonPropertyName("machineId")] Guid MachineId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("setAt")] DateTimeOffset SetAt);

public static class MainPc
{
    /// <summary>The one file of the gist. Found by this name among the login's gists, so its id need not be known first.</summary>
    public const string FileName = "deskbar-main-pc.json";

    /// <summary>The gist's description, for the person who comes across it in their gists.</summary>
    public const string GistDescription = "Deskbar: the PC that takes GitHub threads labelled claude (written by Deskbar, do not edit)";

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>The gist file's text for <paramref name="mark"/>.</summary>
    public static string Json(MainPcMark mark) => JsonSerializer.Serialize(mark, Options);

    /// <summary>
    /// The mark the gist file holds. A file that is not this JSON, or names no machine (an empty id), is a failure: the caller
    /// then keeps the answer it last read rather than reading "nobody is main" into a file somebody broke by hand.
    /// </summary>
    public static Result<MainPcMark> Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<MainPcMark>(text, Options) is { } mark && mark.MachineId != Guid.Empty
                ? Result.Success(mark with { Name = mark.Name ?? "" })
                : Result.Failure<MainPcMark>($"{FileName} names no PC");
        }
        catch (JsonException e)
        {
            return Result.Failure<MainPcMark>($"{FileName} is not Deskbar's JSON: {e.Message}");
        }
    }

    /// <summary>
    /// Why this PC cannot be made the main one, or success when it can. Only a PC that runs sessions for another one is
    /// refused (see the head of this file).
    /// </summary>
    public static Result CanBeMain(AppState state) =>
        state.RemoteServer
            ? Result.Failure("This PC runs Claude sessions for another PC, and such a PC is never the main one. Make the PC you read your tasks on the main one.")
            : Result.Success();

    /// <summary>
    /// One line for Manage and `main-pc status`: where labelled threads go, as this PC last read it.
    /// </summary>
    public static string Describe(AppState state, Guid me) =>
        (state.MainPcId, state.RemoteServer) switch
        {
            ({ } id, false) when id == me => "This is the main PC: it takes GitHub threads labelled claude.",
            ({ } id, true) when id == me => "The main PC is set to this one, but it runs Claude sessions for another PC, so it takes nothing. Make another PC the main one.",
            ({ }, _) => $"The main PC is {Named(state.MainPcName)}: it takes GitHub threads labelled claude, this PC never does.",
            _ when state.MainPcReadAt is null => "Deskbar has not read which PC is the main one yet, so this PC takes nothing for now.",
            _ => "No PC is the main one yet, so no PC takes GitHub threads labelled claude. Make the PC you read your tasks on the main one.",
        };

    static string Named(string? name) => string.IsNullOrWhiteSpace(name) ? "another PC" : name;
}
