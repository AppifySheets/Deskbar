using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Which tasks own a worktree, read from transcript lines (Deskbar task f3a15645). Pure: lines come in as strings.
public class WorktreeOwnershipTests
{
    const string A = @"E:\repos\T\.claude\worktrees\a";
    const string B = @"E:\repos\T\.claude\worktrees\b";
    static readonly DateTimeOffset clock = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid id1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    // A transcript line the way Claude Code writes it, reduced to the one field that matters here.
    static IEnumerable<string> Lines(string cwd, int count) =>
        Enumerable.Range(0, count).Select(_ => JsonSerializer.Serialize(new { type = "user", cwd }));

    static string[] Keys(IEnumerable<string> roots) => roots.Select(WorktreeOwnership.Key).ToArray();

    static IReadOnlyDictionary<string, IReadOnlyList<WorktreeOwner>> OwnedBy(string root) =>
        new Dictionary<string, IReadOnlyList<WorktreeOwner>>
        {
            [WorktreeOwnership.Key(root)] = [new WorktreeOwner(id1, "T", TaskStatus.Closed, Maybe<DateTimeOffset>.None, ["s1"])],
        };

    // Finding 7: owner keys stop at worktrees\a, git may list worktrees\a\b, and either way round the owner is found.
    [Theory]
    [InlineData(@"E:\repos\T\.claude\worktrees\a", @"E:\repos\T\.claude\worktrees\a", 1)]
    [InlineData(@"E:\repos\T\.claude\worktrees\a", @"E:\repos\T\.claude\worktrees\a\b", 1)]
    [InlineData(@"E:\repos\T\.claude\worktrees\a\b", @"E:\repos\T\.claude\worktrees\a", 1)]
    [InlineData(@"E:\repos\T\.claude\worktrees\a", @"E:\repos\T\.claude\worktrees\ab", 0)]
    [InlineData(@"E:\repos\T\.claude\worktrees\a", @"E:\repos\T\.claude\worktrees\b", 0)]
    public void Owner_lookup_follows_nested_names(string ownerRoot, string gitPath, int expected) =>
        Assert.Equal(expected, WorktreeOwnership.OwnersOf(OwnedBy(ownerRoot), gitPath).Count);

    // Finding 2: the folder must end at a boundary in the command line.
    [Theory]
    [InlineData(@"node.exe E:\repos\T\.claude\worktrees\foo\x.js", true)]
    [InlineData(@"node.exe E:/repos/T/.claude/worktrees/FOO/x.js", true)]
    [InlineData(@"node.exe E:\repos\T\.claude\worktrees\foo", true)]
    [InlineData(@"node.exe ""E:\repos\T\.claude\worktrees\foo""", true)]
    [InlineData(@"node.exe --dir=E:\repos\T\.claude\worktrees\foo ok", true)]
    [InlineData(@"node.exe E:\repos\T\.claude\worktrees\foo-bar\x.js", false)]
    [InlineData(@"node.exe E:\repos\T\.claude\worktrees\foobar", false)]
    [InlineData(@"node.exe E:\repos\T\.claude\worktrees\foo-bar\x.js E:\repos\T\.claude\worktrees\foo\y", true)]
    public void Command_line_names_a_folder_only_at_a_boundary(string line, bool expected) =>
        Assert.Equal(expected, WorktreeOwnership.NamesFolder(line, @"E:\repos\T\.claude\worktrees\foo"));

    [Fact]
    public void Last_worktree_cwd_owns() =>
        Assert.Equal(Keys([A, B]).Order(), Keys(WorktreeOwnership.WorkedIn(Lines(A, 12).Concat(Lines(B, 2)))).Order());

    [Fact]
    public void Peek_does_not_own() =>
        Assert.Equal(Keys([A]), Keys(WorktreeOwnership.WorkedIn(Lines(A, 20).Concat(Lines(B, 3)).Concat(Lines(A, 20)))));

    [Fact]
    public void Deeper_cwd_maps_to_its_worktree_root() =>
        Assert.Equal(A, WorktreeOwnership.WorktreeRoot(A + @"\src\Deskbar.App"));

    [Fact]
    public void Case_and_slashes_match() =>
        Assert.Equal(
            WorktreeOwnership.Key("e:/repos/T/.claude/worktrees/x"),
            WorktreeOwnership.Key(@"E:\repos\T\.claude\worktrees\x\"));

    [Fact]
    public void Repo_root_cwd_is_not_a_worktree()
    {
        Assert.False(WorktreeOwnership.IsWorktree(@"E:\repos\T"));
        Assert.False(WorktreeOwnership.IsWorktree(@"E:\repos\T\.claude\worktrees\"));
        Assert.True(WorktreeOwnership.IsWorktree("e:/repos/T/.claude/worktrees/x/src"));
        Assert.Empty(WorktreeOwnership.WorkedIn(Lines(@"E:\repos\T", 30).Append("not json").Append("{\"type\":\"x\"}")));
    }

    static TaskBoard BoardOf(string folder, Func<TaskItem, TaskItem>? change = null) =>
        TaskBoard.Empty
            .Create("Task one", Maybe<Guid>.None, new TaskSession("s1", folder, clock, Maybe<DateTimeOffset>.None), clock, id1)
            .Value.Item1 is var board
            ? new TaskBoard(board.Tasks.Select(t => (change ?? (x => x))(t)).ToArray())
            : throw new InvalidOperationException();

    [Fact]
    public void Recorded_worktree_folder_owns()
    {
        var owners = WorktreeOwnership.Owners(BoardOf(A + @"\src"), _ => []);

        var owner = Assert.Single(owners[WorktreeOwnership.Key(A)]);
        Assert.Equal(id1, owner.TaskId);
        Assert.Equal(["s1"], owner.SessionIds);
    }

    [Fact]
    public void Transcript_worktree_owns_even_when_the_folder_is_the_repo()
    {
        var owners = WorktreeOwnership.Owners(BoardOf(@"E:\repos\T"), _ => [B]);

        Assert.Single(owners[WorktreeOwnership.Key(B)]);
        Assert.Single(owners);
    }

    [Fact]
    public void Closed_at_is_the_last_move_to_closed()
    {
        var log = new StatusChange[]
        {
            new(clock.AddHours(1), TaskStatus.InProgress, TaskStatus.Closed),
            new(clock.AddHours(2), TaskStatus.Closed, TaskStatus.InProgress),
            new(clock.AddHours(3), TaskStatus.InProgress, TaskStatus.Closed),
        };
        var board = BoardOf(A, t => t with { Status = TaskStatus.Closed, StatusLog = log });

        var owner = Assert.Single(WorktreeOwnership.Owners(board, _ => [])[WorktreeOwnership.Key(A)]);

        Assert.Equal(clock.AddHours(3), owner.ClosedAt.Value);
        Assert.Equal(TaskStatus.Closed, owner.Status);
    }
}
