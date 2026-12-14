using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE ANSWER TO THE MCP SERVERS' QUESTION, AS A VALUE (Deskbar task 8495fd3e; the question is McpQuestion, where the answer
// is written and why is McpApproval).
//
// Until this task the answer was a bool: use every server that waits, or none. Claude Code's own dialog in a terminal lets
// the person tick each server, and Petre asked for the same on the task: "list each server from .mcp.json with a checkbox",
// then save the ticked ones as enabled and the rest as disabled. He picked a checkbox card on the task's page over typed
// names (TasksWindow.McpCard draws it). So the answer has three forms:
//
//   Everything    the question's "Use them" button: every server that waits is approved;
//   Nothing       its "Start without them" button: every server that waits is refused;
//   Only(names)   the card's "Start with the ticked": the ticked servers are approved, every other one that waits refused.
//
// Every form is turned into the same pair of lists at the moment of writing (Split), against the servers that wait THEN,
// so a server somebody decided in a terminal meanwhile is left alone, and a ticked name that no longer waits is ignored.
//
// ON THE LINK (HostedActKind.AnswerStart's Text). Everything and Nothing keep the words older servers know (AnswerUse,
// AnswerWithout). Only is PickPrefix and then one name per line; it is sent only to a server that lists
// LinkFeatures.AnswerStartPick, because an older one answers "no answer in ..." to text it does not know.
public abstract record McpAnswer
{
    McpAnswer() { }

    /// <summary>Approve every server that waits.</summary>
    public static readonly McpAnswer Everything = new All();

    /// <summary>Refuse every server that waits.</summary>
    public static readonly McpAnswer Nothing = new None();

    /// <summary>Approve exactly <paramref name="names"/> of the servers that wait and refuse the others.</summary>
    public static McpAnswer Only(IReadOnlyList<string> names) => new Picked(names.Distinct(StringComparer.Ordinal).ToList());

    /// <summary>The servers to approve, when this answer is a pick (the card); none for the two buttons.</summary>
    public Maybe<IReadOnlyList<string>> Picks => this is Picked picked ? Maybe.From(picked.Names) : Maybe<IReadOnlyList<string>>.None;

    /// <summary>
    /// The servers of <paramref name="pending"/> this answer approves (Use) and refuses (Without), in the pending order.
    /// Every pending server is in exactly one of the two; a picked name that does not wait is in neither.
    /// </summary>
    public (IReadOnlyList<string> Use, IReadOnlyList<string> Without) Split(IReadOnlyList<string> pending) => this switch
    {
        All => (pending, []),
        None => ([], pending),
        Picked picked => (pending.Where(name => picked.Names.Contains(name, StringComparer.Ordinal)).ToList(),
                          pending.Where(name => !picked.Names.Contains(name, StringComparer.Ordinal)).ToList()),
        _ => throw new InvalidOperationException($"Unknown MCP answer {GetType().Name}."),
    };

    // ---- the act's text on the link ----

    /// <summary>The first line of a picked answer's act text; one server name per line follows it.</summary>
    public const string PickPrefix = "pick";

    /// <summary>
    /// The act's Text for this answer: AnswerUse, AnswerWithout, or PickPrefix with a line per picked name. The words for the
    /// two buttons are passed in, so this Core file need not know the link's constants' class.
    /// </summary>
    public string ActText(string use, string without) => this switch
    {
        All => use,
        None => without,
        Picked picked => string.Join("\n", [PickPrefix, .. picked.Names]),
        _ => throw new InvalidOperationException($"Unknown MCP answer {GetType().Name}."),
    };

    /// <summary>The answer an act's Text carries; none for text that is none of the three forms.</summary>
    public static Maybe<McpAnswer> FromActText(string text, string use, string without)
    {
        if (text == use) return Everything;
        if (text == without) return Nothing;
        var lines = text.Replace("\r", "").Split('\n');
        return lines[0] == PickPrefix
            // Names as sent, untrimmed: .mcp.json's keys are compared exactly (McpApproval.Servers keeps them as they are).
            ? Only(lines.Skip(1).Where(line => line.Trim().Length > 0).ToList())
            : Maybe<McpAnswer>.None;
    }

    sealed record All : McpAnswer;
    sealed record None : McpAnswer;
    sealed record Picked(IReadOnlyList<string> Names) : McpAnswer;
}
