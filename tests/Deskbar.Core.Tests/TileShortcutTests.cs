using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;

namespace Deskbar.Core.Tests;

// The four chords that jump between tiles (TileShortcuts) and their command, `tile-jump`.
public class TileShortcutTests
{
    static WorkspaceManager Manager() =>
        new(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore());

    [Fact]
    public void The_defaults_are_win_ctrl_shift_and_the_arrows() =>
        Assert.Equal(["Win+Ctrl+Shift+Left", "Win+Ctrl+Shift+Right", "Win+Ctrl+Shift+Up", "Win+Ctrl+Shift+Down"],
            TileShortcuts.Directions.Select(Manager().TileShortcuts.Of));

    // A default written in another order than Chord prints would be rewritten on the first Apply.
    [Fact]
    public void The_defaults_are_in_the_canonical_spelling() =>
        Assert.Equal(TileShortcuts.Default, TileShortcuts.Default.Each((_, text) => Chord.Parse(text).Value.ToString()));

    [Fact]
    public void Two_directions_can_trade_chords_in_one_go()
    {
        var manager = Manager();
        var swapped = TileShortcuts.Default with { Left = TileShortcuts.Default.Right, Right = TileShortcuts.Default.Left };

        Assert.True(manager.SetTileShortcuts(swapped).IsSuccess);
        Assert.Equal(swapped, manager.TileShortcuts);
    }

    [Theory]
    [InlineData("Win+Ctrl+Shift+Right")] // another direction's
    [InlineData("Win+Ctrl+Shift+Tab")]   // the switcher's reverse half
    [InlineData("Win+Alt+Space")]        // quick find's
    [InlineData("Ctrl+Bananas")]
    public void A_chord_in_use_or_no_chord_is_refused_and_nothing_changes(string left)
    {
        var manager = Manager();

        Assert.True(manager.SetTileShortcuts(TileShortcuts.Default with { Left = left }).IsFailure);
        Assert.Equal(TileShortcuts.Default, manager.TileShortcuts);
    }

    [Fact]
    public void The_other_shortcuts_cannot_take_a_tile_chord()
    {
        var manager = Manager();

        Assert.True(manager.SetSwitcherShortcut("Win+Ctrl+Shift+Up").IsFailure);
        // The switcher would register this with Shift added for walking backwards.
        Assert.True(manager.SetSwitcherShortcut("Win+Ctrl+Up").IsFailure);
        Assert.True(manager.SetQuickFindShortcut("Win+Ctrl+Shift+Up").IsFailure);
    }

    // Set before the jumps existed, so nothing refused it then: the user's own chord stands, the other three work.
    [Theory]
    [InlineData("Win+Ctrl+Up", "Win+Alt+Space", TileDirection.Up)]
    [InlineData("Win+Ctrl+Tab", "Win+Ctrl+Shift+Left", TileDirection.Left)]
    public void A_jump_on_a_chord_the_user_already_gave_away_is_not_registered(string switcher, string quickFind, TileDirection without)
    {
        var store = new FakeStore { Stored = Persistence.AppState.Empty with { SwitcherShortcut = switcher, QuickFindShortcut = quickFind } };
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), store);
        Assert.True(manager.Start().IsSuccess);

        Assert.Equal(TileShortcuts.Directions.Where(d => d != without), manager.TileJumps.Select(j => j.Direction));
        Assert.True(manager.CheckTileShortcuts(manager.TileShortcuts).IsFailure);
    }

    [Fact]
    public void A_state_file_with_no_tile_shortcuts_in_it_gets_the_defaults()
    {
        var store = new FakeStore { Stored = Persistence.AppState.Empty with { TileShortcuts = null! } };
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), store);
        Assert.True(manager.Start().IsSuccess);

        Assert.Equal(TileShortcuts.Default, manager.TileShortcuts);
    }

    [Fact]
    public void Tile_jump_answers_the_window_it_went_to()
    {
        var asked = new List<TileDirection>();
        var control = new RemoteControl(Manager(), jumpToTile: d => { asked.Add(d); return Maybe.From(new WindowHandle(0x2A)); });

        var reply = control.Execute(["tile-jump", "Left"]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("0x2A", reply.Output);
        Assert.Equal([TileDirection.Left], asked);
    }

    [Fact]
    public void Tile_jump_with_nothing_that_way_is_no_error() =>
        Assert.Equal(ControlReply.Ok, new RemoteControl(Manager(), jumpToTile: _ => Maybe<WindowHandle>.None).Execute(["tile-jump", "up"]).ExitCode);

    [Theory]
    [InlineData("sideways")]
    [InlineData("1")]
    public void Tile_jump_takes_only_the_four_words(string direction) =>
        Assert.NotEqual(ControlReply.Ok,
            new RemoteControl(Manager(), jumpToTile: _ => Maybe<WindowHandle>.None).Execute(["tile-jump", direction]).ExitCode);
}
