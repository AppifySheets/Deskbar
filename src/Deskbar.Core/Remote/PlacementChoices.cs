using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// THE CHOICES OF WHERE A TASK'S SESSIONS RUN, as lists a person picks from (server-first placement PR 4, layout B of the
// mockup .claude-mockups/manage-servers/index.html, Petre's pick). Two places show the same list:
//   * Manage's Servers tab, "Run sessions on": one dropdown per repo folder, the twin of `remote run-on <folder> <word>`;
//   * a task's menu, "Start on", beside "Start Claude on this": the twin of `task start <id> --on <word>`.
// Pure, so a unit test pins every entry without a window. The app only draws it.
//
// THE LIST, in the mockup's order:
//   Auto (servers first)    the word "auto": the default, so a repo with it has no stored setting and a task no pin
//   This PC                 "here"
//   Any server              "server", in the Run sessions on list only (the task menu leaves it out, as the mockup does)
//   Machines                one per paired server, by the name it goes by (SessionPlacement.NameOf), storing
//                           SessionMove.PinFor's word (its name, or its id when the name could mean something else), with a short note:
//                           its sessions working of its cap while connected, else the link's state ("connecting")
//   Labels                  every label the paired servers report (HostInfo.Labels, set there with `remote labels`),
//                           each once, sorted. The OS is matched as a label too (SessionPlacement.LabelsOf) but is not
//                           listed: the mockup lists only the labels people gave.
// THIS PC'S OWN NAME AND LABELS (Deskbar-reports #101 and #102): placement reads a pin with this PC's machine name as
// "here" and a label this PC carries as any machine with it (SessionPlacement.ThisPc), so the list does too: This PC ticks
// for its machine name, and a label only this PC carries is listed and available. Without them (a caller that passes no
// ThisPc) such a pin read as an unpaired machine, greyed, while the task in fact started here.
//
// A word stored that the list does not have (a machine unpaired since, a label no server reports now) is added under
// Machines with the note "not paired", so the dropdown can still show what is set and nothing changes behind his back. A
// machine's id (the pin "Restart on" writes) and an OS word are known, not unpaired.
//
// AVAILABLE is whether picking it could start a session there now: a machine that is connected, a label one connected
// server carries. The task menu greys the rest ("greyed when not available"); the Run sessions on list offers every entry,
// since a repo's setting is for later starts too.
public enum PlacementChoiceGroup { Place, Machine, Label }

/// <summary>One entry of the list: the word it stores, the text shown, its group, a short note, and whether it is available now.</summary>
public sealed record PlacementChoice(string Word, string Label, PlacementChoiceGroup Group, string Note = "", bool Available = true)
{
    /// <summary>
    /// Other stored words that mean this entry, so the list ticks it (review of PR 4): a machine's id and, while it names
    /// only this server, its machine names, since "Restart on" and `task start --on` may have stored either; "busy" for Auto.
    /// </summary>
    public ValueList<string> Also { get; init; } = [];
}

public static class PlacementChoices
{
    public const string AutoLabel = "Auto (servers first)";
    public const string HereLabel = "This PC";
    public const string AnyServerLabel = "Any server";

    /// <summary>A label's entry as shown: "Label: gpu".</summary>
    public static string LabelText(string label) => $"Label: {label}";

    /// <summary>
    /// The list for the paired servers (see the header). <paramref name="anyServer"/> adds "Any server" (the Run sessions on
    /// list); <paramref name="current"/> is the stored word (none is auto), kept in the list even when no server answers to
    /// it any more.
    /// </summary>
    public static IReadOnlyList<PlacementChoice> For(IReadOnlyList<ServerLink> servers, bool anyServer, Maybe<string> current, ThisPc? thisPc = null)
    {
        var me = thisPc ?? ThisPc.Unknown;
        var places = new List<PlacementChoice>
        {
            new(SessionHosting.Auto, AutoLabel, PlacementChoiceGroup.Place) { Also = [SessionHosting.Busy] },
            new(SessionHosting.Here, HereLabel, PlacementChoiceGroup.Place) { Also = (me.Machine.Length > 0 ? [me.Machine] : Array.Empty<string>()).ToValueList() },
        };
        // A task pinned to "server" by `task start --on server` shows it too, though the task menu does not offer it.
        if (anyServer || current.Map(word => Same(word, SessionHosting.ServerWord)).GetValueOrDefault(false))
            places.Add(new(SessionHosting.ServerWord, AnyServerLabel, PlacementChoiceGroup.Place,
                Available: servers.Any(s => s.Status.State == LinkState.Connected)));

        // One per server. Its word is SessionMove.PinFor's (review of PR 4): the machine name while that can only mean this
        // server, else its id, so a machine called "server", a name that is another server's label or OS, or one that is no
        // plain name cannot send the task somewhere else. Its id, and its names while unambiguous, tick it too.
        var machines = servers
            .Select(s => (Server: s, Pin: SessionMove.PinFor(s, servers)))
            .Select(x => new PlacementChoice(x.Pin, SessionPlacement.NameOf(x.Server), PlacementChoiceGroup.Machine,
                NoteOf(x.Server), x.Server.Status.State == LinkState.Connected)
            {
                Also = new[] { x.Server.Id.ToString() }
                    .Concat(x.Pin == x.Server.Id.ToString() ? [] : SessionPlacement.NamesOf(x.Server))
                    .ToValueList(),
            })
            .ToList();

        // A label this PC carries is always available: this PC can take the start itself (see the header).
        var labels = servers
            .SelectMany(s => s.Host.Map(h => h.Labels.AsEnumerable()).GetValueOrDefault([]).Select(label => (Label: label, Connected: s.Status.State == LinkState.Connected)))
            .Concat(me.Labels.Select(label => (Label: label, Connected: true)))
            .GroupBy(x => x.Label, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new PlacementChoice(g.Key, LabelText(g.Key), PlacementChoiceGroup.Label, Available: g.Any(x => x.Connected)))
            .ToList();

        // A stored OS word (windows, linux) is a label every server of that OS answers to (SessionPlacement.LabelsOf): listed
        // as one while it is the stored word, not as an unknown machine.
        var os = current.Where(word => IsOs(word) && !labels.Any(l => Same(l.Word, word)))
            .Map(word => new PlacementChoice(word.Trim().ToLowerInvariant(), LabelText(word.Trim().ToLowerInvariant()), PlacementChoiceGroup.Label,
                Available: servers.Any(s => s.Status.State == LinkState.Connected && SessionPlacement.LabelsOf(s).Contains(word.Trim(), StringComparer.OrdinalIgnoreCase))));
        labels = labels.Concat(os.HasValue ? [os.Value] : Array.Empty<PlacementChoice>()).ToList();

        var all = places.Concat(machines).Concat(labels).ToList();
        // The stored word, when nothing in the list means it: shown as a machine nobody is paired with now.
        var stored = current.Where(word => word.Trim().Length > 0 && !all.Any(c => IsCurrent(c, Maybe.From(word))))
            .Map(word => new PlacementChoice(word.Trim(), word.Trim(), PlacementChoiceGroup.Machine, "not paired", false));
        return stored.HasValue
            ? places.Concat(machines).Append(stored.Value).Concat(labels).ToList()
            : all;
    }

    /// <summary>Whether the entry is the stored word; none (no setting, no pin) is auto. Case is ignored, as placement ignores it.</summary>
    public static bool IsCurrent(PlacementChoice choice, Maybe<string> current) =>
        current.Where(w => w.Trim().Length > 0).GetValueOrDefault(SessionHosting.Auto) is var word
        && (Same(choice.Word, word) || choice.Also.Any(also => Same(also, word)));

    static bool IsOs(string word) => Same(word, HostOs.Windows) || Same(word, HostOs.Linux);

    /// <summary>The text for a stored word, as its entry in the list shows it: "Auto (servers first)", "This PC", "Label: gpu".</summary>
    public static string TextOf(IReadOnlyList<PlacementChoice> choices, Maybe<string> current) =>
        choices.FirstOrDefault(c => IsCurrent(c, current))?.Label ?? current.GetValueOrDefault(AutoLabel);

    // A machine's note: its sessions working of its cap from its last report while connected ("3 of 6"), the link's state
    // otherwise. A connected server with no report yet says nothing.
    static string NoteOf(ServerLink server) => server.Status.State switch
    {
        LinkState.Connected => server.Load.Map(l => $"{l.ClaudeWorking} of {l.Cap}").GetValueOrDefault(""),
        LinkState.Connecting => "connecting",
        LinkState.Refused => "refused",
        _ => "not connected",
    };

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
