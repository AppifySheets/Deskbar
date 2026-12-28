using System.Text;

namespace Deskbar.Core.Tasks;

// WHICH CLAUDE PROCESS RUNS A SESSION, from its command line (Deskbar-reports #32: End and End all sessions).
//
// The list (`claude agents --json`) gives a session's process id only while it counts the session as running, and on the
// report's machine (Windows Server 2022) the sessions Deskbar started were listed with none, so ending "the process" needs
// another way to find it. The command lines name the session. Measured on Petre's machine (2026-12-04), a background
// session is two claude.exe processes, the daemon's pty host and the session under it:
//
//   claude.exe --bg-pty-host \\.\pipe\cc-daemon-37b43e613ddb8ec4-pty-06904f81 200 50 -- claude.exe --session-id 06904f81-e558-... --model opus ... "<prompt>"
//   claude.exe --session-id 06904f81-e558-... --model opus ... "<prompt>"
//
// and a resumed one names its id after --resume. So a process runs the session when one ARGUMENT is --session-id,
// --resume or -r and the next is the session's full id (or the argument is --session-id=<id> or --resume=<id>). The line
// is split into arguments first, the way Windows splits it (quotes group, backslashes escape a quote), because a prompt is ONE argument
// and may well quote another session's id, the manager's briefings do: matching the text anywhere would end the manager.
public static class ClaudeSessionProcess
{
    static readonly string[] IdFlags = ["--session-id", "--resume", "-r"];

    /// <summary>Whether a claude process with this command line runs <paramref name="sessionId"/> (see the header).</summary>
    public static bool Runs(string commandLine, string sessionId) =>
        sessionId.Length > 0 && SessionsIn(commandLine).Contains(sessionId, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The session ids a claude command line names (see the header), so one pass over the processes answers for every
    /// session (SessionHealth), a start known only by its short id included.
    /// </summary>
    public static IReadOnlyList<string> SessionsIn(string commandLine)
    {
        var args = Arguments(commandLine);
        return args.Zip(args.Skip(1)).Where(pair => IdFlags.Contains(pair.First, StringComparer.Ordinal)).Select(pair => pair.Second.Trim())
            .Concat(args.SelectMany(arg => IdFlags.Where(flag => arg.StartsWith(flag + "=", StringComparison.Ordinal)).Select(flag => arg[(flag.Length + 1)..].Trim())))
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// A command line split into arguments, as Windows' CommandLineToArgvW splits one: whitespace outside quotes ends an
    /// argument, a quote toggles quoting, and backslashes count only before a quote: 2n of them then a quote give n
    /// backslashes and the quote toggles quoting; 2n+1 give n backslashes and a literal quote; anywhere else a backslash
    /// is itself. Enough for telling a flag from text inside a quoted prompt, which is all <see cref="Runs"/> needs.
    /// </summary>
    // THE BACKSLASH RULE IN FULL (review of Deskbar-reports #32). A first version read every \" as a literal quote, so a
    // quoted folder ending in a backslash, written "C:\dir\\" (two backslashes, then the closing quote), never closed its
    // quotes: everything after it, a quoted prompt included, fell apart into loose words, and a prompt that mentions
    // `--resume <id>` then read as that flag, which would make End kill a process that only talks about the session.
    // Two things are left out on purpose: the post-2008 `""` inside a quoted region (a literal quote; claude's own lines
    // never carry one, and reading it as two toggles only keeps a prompt in one piece anyway), and argv[0]'s own rule
    // (no escapes in the program's path), which the flags after it never depend on.
    public static IReadOnlyList<string> Arguments(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var (quoted, started) = (false, false);
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                // The whole run of backslashes, and whether a quote follows it.
                var rest = commandLine.AsSpan(i);
                var run = rest.IndexOfAnyExcept('\\') is var end and >= 0 ? end : rest.Length;
                var quoteAfter = i + run < commandLine.Length && commandLine[i + run] == '"';
                current.Append('\\', quoteAfter ? run / 2 : run);
                started = true;
                // An odd run escapes the quote: it is taken here as a literal one. An even run leaves the quote to the
                // branch below on the next pass, where it toggles quoting. With no quote after, the run was literal.
                if (quoteAfter && run % 2 == 1)
                {
                    current.Append('"');
                    i += run;
                }
                else i += run - 1;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (started) args.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }
        if (started) args.Add(current.ToString());
        return args;
    }
}
