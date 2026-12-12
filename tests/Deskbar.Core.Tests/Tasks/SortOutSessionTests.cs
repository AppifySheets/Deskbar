using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The sort-out session's folder (design: docs/superpowers/specs/2026-12-12-intake-session-design.md). Like the manager,
// it lives under the state directory, so its sessions are told apart from the user's by folder alone.
public class SortOutSessionTests
{
    // A start "error" that says the session DID start (waiting on a question at its start, or listed late and joining when
    // it shows up) must keep the flag: that session is the sort-out session, and its hand-off needs the flag.
    [Fact]
    public void A_start_that_waits_on_a_question_or_was_listed_late_keeps_the_flag()
    {
        Assert.False(SortOutSession.StartErrorTakesFlagBack(WaitingAtStart.StartedLine("abcd1234", @"C:\state\sort-out")));
        Assert.False(SortOutSession.StartErrorTakesFlagBack(LateListing.Line("abcd1234", @"C:\state\sort-out", 30)));
    }

    [Theory]
    [InlineData("Workspace not trusted")]
    [InlineData("claude is not installed")]
    [InlineData("")]
    public void A_start_that_really_failed_takes_the_flag_back(string error) =>
        Assert.True(SortOutSession.StartErrorTakesFlagBack(error));

    // "Sort it out again" (the bar's line menu): offered on a free, open, unfinished task with no live session, and on a
    // flagged task even with its (sort-out) session live. Never while an ORDINARY session is live on an unflagged task:
    // flagging it would brief that session as a sort-out session on its next prompt, and it could hand the task off.
    [Fact]
    public void CanSortOutAgain_is_offered_only_where_no_ordinary_session_would_be_briefed_as_a_sort_out()
    {
        var at = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        var free = TaskBoard.Empty.AddNote("Reply to the landlord", Maybe<Guid>.None, at, Guid.NewGuid()).Value.Task;
        var live = new TaskSession("s1", @"C:\repos\x", at, Maybe<DateTimeOffset>.None);
        var ended = live with { Ended = at.AddMinutes(5) };

        Assert.True(SortOutSession.CanSortOutAgain(free));
        Assert.True(SortOutSession.CanSortOutAgain(free with { Sessions = [ended] }));
        Assert.True(SortOutSession.CanSortOutAgain(free with { SortingOut = true, Sessions = [live] }));

        Assert.False(SortOutSession.CanSortOutAgain(free with { Sessions = [live] }));
        Assert.False(SortOutSession.CanSortOutAgain(free with { WorkspaceId = Guid.NewGuid() }));
        Assert.False(SortOutSession.CanSortOutAgain(free with { Status = TaskStatus.Done }));
        Assert.False(SortOutSession.CanSortOutAgain(free with { Status = TaskStatus.Closed }));
    }

    // The item's words: "Sort it out" on a note no session ever joined (it was never sorted out), "Sort it out again" on
    // one that had a session, and nothing where the item is not offered.
    [Fact]
    public void MenuText_says_again_only_after_a_session()
    {
        var at = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        var free = TaskBoard.Empty.AddNote("Reply to the landlord", Maybe<Guid>.None, at, Guid.NewGuid()).Value.Task;
        var ended = new TaskSession("s1", @"C:\state\sort-out", at, at.AddMinutes(5));

        Assert.Equal("Sort it out", SortOutSession.MenuText(free).Value);
        Assert.Equal("Sort it out again", SortOutSession.MenuText(free with { Sessions = [ended] }).Value);
        Assert.True(SortOutSession.MenuText(free with { WorkspaceId = Guid.NewGuid() }).HasNoValue);
    }

    [Fact]
    public void FolderIn_is_sort_out_under_the_state_directory() =>
        Assert.Equal(Path.Combine(@"C:\state", "sort-out"), SortOutSession.FolderIn(@"C:\state"));

    [Theory]
    [InlineData(@"C:\state\sort-out")]
    [InlineData(@"c:\STATE\Sort-Out")]
    [InlineData(@"C:\state\sort-out\")]
    [InlineData("C:/state/sort-out/")]
    public void IsSortOutFolder_ignores_case_and_a_trailing_slash(string folder) =>
        Assert.True(SortOutSession.IsSortOutFolder(@"C:\state", folder));

    [Theory]
    [InlineData(@"C:\state\manager")]
    [InlineData(@"C:\state\sort-out2")]
    [InlineData(@"C:\state")]
    public void IsSortOutFolder_refuses_other_folders(string folder) =>
        Assert.False(SortOutSession.IsSortOutFolder(@"C:\state", folder));
}
