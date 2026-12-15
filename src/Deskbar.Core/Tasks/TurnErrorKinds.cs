namespace Deskbar.Core.Tasks;

// CLAUDE'S RED LINES, EVERY KIND OF THEM (task c4e6d782).
//
// When a turn dies on an API error, Claude Code prints a red line in the terminal and writes the same line into the
// transcript as an assistant entry with "isApiErrorMessage": true, an "error" code and, on newer versions, an "apiError"
// code (ClaudeTranscript.LastTurnError). Deskbar acted on two of them before this: a usage limit (it waits for the reset)
// and an expired login (it waits for the login to work). Every other one left the session silent. On 2026-12-15 the
// manager's turn ended on "Autocompact is thrashing" and nothing told Petre until he looked at its terminal.
//
// Measured over every transcript on Petre's machine that day (error / apiError, count):
//   rate_limit / usage_limit_reached ............ 4881  usage limit, has a reset moment  -> Limit
//   rate_limit / model_requires_usage_credits ...   80  "You've reached your Fable limit", has a reset -> Limit
//   authentication_failed .......................  769  login expired                     -> Login
//   oauth_org_not_allowed .......................   30  the organization turned subscriptions off -> Other
//   server_error ................................    2  "Server error mid-response"       -> Transient
//   server_error / connection_failed ............    1  "Can't reach the API server"      -> Transient
//   invalid_request / autocompact_thrashing .....    1  context refills right after each compact -> ContextFull
//
// What Deskbar does with each (ClaudeSessions.TurnErrors.cs for tasks, ManagerActions for the manager), Petre's pick:
//   Transient    the session is resumed with a carry-on message once the error is RetryAfter old, up to MaxRetries times
//                in a row; after that it is put to Petre like Other.
//   ContextFull  the session is ended and a fresh one started on the same task (the session line's Clear), since a
//                /compact would only fill up again: the thrashing message itself says the context refilled within three
//                turns of each compact. The manager gets a fresh manager (its page's Clear).
//   Other        a question on the task quoting Claude's line, so it is never silent: only Petre can fix those.
// Limit and Login stay with SessionKeeper and ClaudeLogin, as before.

/// <summary>What kind of API error a turn ended on (TurnErrorKinds.Of).</summary>
public enum TurnErrorKind
{
    /// <summary>A usage limit that names its reset: SessionKeeper waits for it.</summary>
    Limit,

    /// <summary>An expired Claude login: ClaudeLogin waits for it to work again.</summary>
    Login,

    /// <summary>A server or connection error that a retry a minute later usually gets past.</summary>
    Transient,

    /// <summary>The conversation no longer fits: autocompact thrashing, or a prompt too long. Needs a fresh session.</summary>
    ContextFull,

    /// <summary>Anything else, including codes Claude Code adds later: only the user can deal with it.</summary>
    Other,
}

/// <summary>Sorts Claude Code's API error entries into what Deskbar does about them (see the header).</summary>
public static class TurnErrorKinds
{
    /// <summary>How old a transient error must be before the session is resumed past it.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>How many resumes a transient error gets within RetryWindow before it is put to the user.</summary>
    public const int MaxRetries = 3;

    /// <summary>
    /// The window the retries are counted in. Not "since the last good turn": the retry's own resume writes a user entry,
    /// so the transcript stops ending on the error while Claude Code retries the request, and a count dropped then
    /// would never reach MaxRetries (review of task c4e6d782).
    /// </summary>
    public static readonly TimeSpan RetryWindow = TimeSpan.FromMinutes(30);

    /// <summary>How many times in a row a Clear refused on a session that still looks busy is tried again before asking.</summary>
    public const int MaxClearRefusals = 3;

    // "error" codes a retry gets past. "api_error" and "overloaded_error" are the API's own names for a 500 and a 529,
    // listed in case Claude Code passes them through; "timeout" was seen five times in the Deskbar usage probe's output.
    static readonly IReadOnlySet<string> TransientCodes =
        new HashSet<string>(StringComparer.Ordinal) { "server_error", "timeout", "api_error", "overloaded_error", "overloaded" };

    // "apiError" codes a retry gets past, whatever their "error" says.
    static readonly IReadOnlySet<string> TransientApiErrors =
        new HashSet<string>(StringComparer.Ordinal) { "connection_failed", "overloaded", "timeout" };

    /// <summary>The kind of <paramref name="error"/>. A reset moment makes any error a limit: that is what it waits for.</summary>
    public static TurnErrorKind Of(TurnError error) =>
        error.Login ? TurnErrorKind.Login
        : error.ResetsAt.HasValue ? TurnErrorKind.Limit
        : IsContextFull(error) ? TurnErrorKind.ContextFull
        : TransientApiErrors.Contains(error.ApiError) || TransientCodes.Contains(error.Code) ? TurnErrorKind.Transient
        : TurnErrorKind.Other;

    // Autocompact thrashing by its code, and "Prompt is too long" by its text: Claude Code writes the latter as a plain
    // invalid_request, which on its own also covers requests a fresh session would not fix.
    static bool IsContextFull(TurnError error) =>
        error.ApiError == "autocompact_thrashing"
        || error.Text.Contains("Prompt is too long", StringComparison.OrdinalIgnoreCase)
        || error.Text.StartsWith("Autocompact is thrashing", StringComparison.Ordinal);

    /// <summary>
    /// What Deskbar does now about a session whose last turn ended on <paramref name="error"/>, given how many times in a
    /// row it already resumed the session past a transient error (<paramref name="retries"/>) and whether the session can
    /// be driven from outside (<paramref name="background"/>: a VS Code or terminal session cannot be resumed or cleared
    /// by Deskbar, so whatever it needs is put to the user).
    /// </summary>
    public static TurnErrorStep StepFor(TurnError error, int retries, bool background, DateTimeOffset now) =>
        error.Kind switch
        {
            TurnErrorKind.Transient when !background || retries >= MaxRetries => TurnErrorStep.Ask,
            TurnErrorKind.Transient when error.At.HasValue && now - error.At.Value < RetryAfter => TurnErrorStep.Wait,
            TurnErrorKind.Transient => TurnErrorStep.Retry,
            TurnErrorKind.ContextFull when !background => TurnErrorStep.Ask,
            // The list holds a session "working" for two quiet polls after its last turn (ClaudeActivity), and the Clear
            // refuses a working session, so a fresh error waits RetryAfter first (review of task c4e6d782).
            TurnErrorKind.ContextFull when error.At.HasValue && now - error.At.Value < RetryAfter => TurnErrorStep.Wait,
            TurnErrorKind.ContextFull => TurnErrorStep.Clear,
            TurnErrorKind.Other => TurnErrorStep.Ask,
            _ => TurnErrorStep.None,
        };

    /// <summary>Whether Deskbar acts on this error through StepFor, so SessionKeeper's plain cut-off resume leaves it alone.</summary>
    public static bool ActedOnHere(TurnError error) => error.Kind is TurnErrorKind.ContextFull or TurnErrorKind.Other;

    /// <summary>The carry-on message a transient error's retry resumes the session with.</summary>
    public static string RetryMessage(TurnError error, int retry) =>
        $"Deskbar: your last turn stopped on an API error ({Quote(error)}). This is retry {retry} of {MaxRetries}: carry on where you left off.";

    /// <summary>The question put on the task (TurnErrorStep.Ask), quoting Claude's line.</summary>
    public static string Question(TurnError error, int retries, bool background) =>
        error.Kind switch
        {
            TurnErrorKind.Transient when background =>
                $"Claude stopped on an API error again after Deskbar resumed it {retries} times. Comment here to try again, or open Claude on this task to look at its terminal.",
            TurnErrorKind.Transient =>
                "Claude stopped on an API error in its VS Code or terminal window. Type continue there to carry on.",
            // Only asked for a background session when Deskbar's own Clear was refused; the reason follows the question.
            TurnErrorKind.ContextFull when background =>
                "Claude's conversation no longer fits, and Deskbar could not replace the session with a fresh one. Press Clear on its session line once the reason below is dealt with.",
            TurnErrorKind.ContextFull =>
                "Claude's conversation no longer fits, and its window is a VS Code or terminal one Deskbar cannot clear. Type /clear there and tell it what to carry on with.",
            _ => "Claude stopped on an error it cannot get past by itself. Open Claude on this task to deal with it in its terminal, then comment here to wake it.",
        } + $"\n\nClaude Code said:\n\n> {Quote(error)}";

    /// <summary>The thread note written before a ContextFull session is cleared.</summary>
    public static string ClearNote(TurnError error) =>
        $"Claude's conversation no longer fits, so Deskbar ends this session and starts a fresh one on the task. Claude Code said:\n\n> {Quote(error)}\n\n"
        + "The fresh session: read big files and tool outputs in small parts, or the same happens again.";

    // Claude's line, on one line, or its codes when the entry had no text.
    static string Quote(TurnError error) =>
        error.Text.Length > 0 ? error.Text.ReplaceLineEndings(" ").Trim()
        : string.Join(" / ", new[] { error.Code, error.ApiError }.Where(code => code.Length > 0)) is { Length: > 0 } codes ? codes
        : "no text";
}

/// <summary>What Deskbar does about a session's API error now (TurnErrorKinds.StepFor).</summary>
public enum TurnErrorStep
{
    /// <summary>Nothing here: a limit or login error, handled elsewhere.</summary>
    None,

    /// <summary>A transient error too fresh to retry yet.</summary>
    Wait,

    /// <summary>Resume the session with TurnErrorKinds.RetryMessage.</summary>
    Retry,

    /// <summary>End the session and start a fresh one on the task.</summary>
    Clear,

    /// <summary>Put TurnErrorKinds.Question to the user on the task.</summary>
    Ask,
}
