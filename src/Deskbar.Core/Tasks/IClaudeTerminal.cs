using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A REAL ESC FOR A BACKGROUND SESSION (Deskbar task e139c2a4; Petre: "in the terminal i could press escape and that would
// stop claude's turn and push my messages, but when i observed the terminal fully died when i pressed stop and send").
//
// Until this, Stop and "Stop and send" ended the session's process (`claude stop`) and resumed it, because a key written
// into the daemon's own console never reached the session (measured 2026-11-29, ClaudeSessions.StopTurn). That kills its
// background jobs (a Monitor, a build) and closes the terminal attached to it. Measured 2026-12-15 on IT-PC094: `claude
// attach <short id>` run inside a pseudo console (ConPTY) DOES take keys. An Esc written there shows "Interrupted · What
// should Claude do instead?" and the session goes on idle with its process and jobs; a bracketed paste and Enter then
// start the next turn with those words, exactly as typing in a terminal does. Closing that hidden attach leaves the
// session running.
//
// The one cost, also measured: a session takes one attach at a time. A second one bumps a terminal already attached
// ("Session opened in another window") and that terminal's attach exits, so the caller reopens such a window afterwards.
public interface IClaudeTerminal
{
    /// <summary>
    /// Attaches to the background session with this short id in a hidden pseudo console and waits until its screen has
    /// been drawn. A failure means nothing was typed into it.
    /// </summary>
    Task<Result<IClaudeKeyboard>> Attach(string shortId, string? folder);
}

/// <summary>The keys of one hidden attach. Disposing it closes the attach; the session goes on running.</summary>
public interface IClaudeKeyboard : IDisposable
{
    /// <summary>The screen showed a turn under way ("esc to interrupt") when the attach had drawn it.</summary>
    bool InTurn { get; }

    /// <summary>
    /// Esc, once, and only when <see cref="InTurn"/> (a second Esc in a row opens Claude Code's rewind menu). Success when
    /// the screen says the turn was interrupted, or when there was no turn to interrupt. A failure is a turn that may still
    /// be running.
    /// </summary>
    Task<Result> Escape();

    /// <summary>
    /// The words as one bracketed paste, then Enter. A failure means the words never reached the session. Success carries
    /// whether the screen then showed the new turn; false is words typed whose turn was not seen in time, which the caller
    /// must not send a second time.
    /// </summary>
    Task<Result<bool>> Type(string words);
}
