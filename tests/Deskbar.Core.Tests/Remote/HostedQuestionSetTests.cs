using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using static Deskbar.Core.Tests.HostedQuestionFixtures;

namespace Deskbar.Core.Tests.Remote;

// The set of questions a server relays (HostedQuestionSet, plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md,
// R1): which questions go, what is cut, and what stays out so one frame never passes the link's limit.
public sealed class HostedQuestionSetTests : IDisposable
{
    readonly string box = Path.Combine(Path.GetTempPath(), "deskbar-hosted-set-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset clock = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid TaskId = Guid.Parse("66666666-7777-8888-9999-000000000000");
    int slots;

    public void Dispose()
    {
        if (Directory.Exists(box)) Directory.Delete(box, true);
    }

    PermissionDesk Desk() => new(box, () => clock);

    Guid Relay(PermissionDesk desk, PermissionRequest request, bool relayed = true)
    {
        var slot = $"req-{++slots}-{slots}";
        Directory.CreateDirectory(Path.Combine(box, slot));
        var id = Guid.NewGuid();
        Assert.True(desk.Register(slot, request, relayId: relayed ? id : null).IsSuccess);
        return id;
    }

    static Maybe<Guid> TaskOf(string session) => session == "none" ? Maybe<Guid>.None : TaskId;

    [Fact]
    public void A_relayed_question_with_a_task_is_in_the_set_with_its_hold_left()
    {
        var desk = Desk();
        var id = Relay(desk, Bash());
        clock += TimeSpan.FromMinutes(1);

        var (questions, left) = HostedQuestionSet.Of(desk.Relayed, TaskOf, clock);

        var question = Assert.Single(questions);
        Assert.Equal((id, TaskId, "s1"), (question.Id, question.TaskId, question.SessionId));
        Assert.Equal((long)(PermissionDesk.HeldFor - TimeSpan.FromMinutes(1)).TotalMilliseconds, question.HeldMs);
        Assert.Equal(desk.All[0].Request.Hook, question.Hook);
        Assert.Empty(left);
    }

    [Fact]
    public void A_local_question_is_not_in_the_set()
    {
        var desk = Desk();
        Relay(desk, Bash(), relayed: false);

        Assert.Empty(HostedQuestionSet.Of(desk.All, TaskOf, clock).Questions);
    }

    [Fact]
    public void A_question_whose_session_has_no_task_is_not_in_the_set()
    {
        var desk = Desk();
        Relay(desk, Bash("none"));
        Relay(desk, Bash("s2"));

        var (questions, _) = HostedQuestionSet.Of(desk.Relayed, TaskOf, clock);

        Assert.Equal("s2", Assert.Single(questions).SessionId);
    }

    [Fact]
    public void A_question_held_past_its_time_is_not_in_the_set()
    {
        var desk = Desk();
        Relay(desk, Bash());
        clock += PermissionDesk.HeldFor + TimeSpan.FromSeconds(1);

        Assert.Empty(HostedQuestionSet.Of(desk.Relayed, TaskOf, clock).Questions);
    }

    [Fact]
    public void A_hook_over_64_kb_comes_back_with_its_long_strings_cut_and_marked()
    {
        var desk = Desk();
        // Two strings over the cut limit, the whole well over 64 KB.
        Relay(desk, Bash(command: new string('x', 40_000) + new string('y', 40_000)));
        Assert.True(desk.All[0].Request.Hook.Length > HostedQuestionSet.CutAbove);

        var question = HostedQuestionSet.Of(desk.Relayed, TaskOf, clock).Questions.Single();

        Assert.True(question.Hook.Length < desk.All[0].Request.Hook.Length);
        var command = JsonDocument.Parse(question.Hook).RootElement.GetProperty("tool_input").GetProperty("command").GetString()!;
        Assert.EndsWith(HostedCallFallback.CutMarker, command);
        Assert.Equal(HostedQuestionSet.CutStringsTo + HostedCallFallback.CutMarker.Length, command.Length);
    }

    [Fact]
    public void A_hook_under_the_limit_goes_as_it_is()
    {
        var desk = Desk();
        Relay(desk, Bash(command: new string('x', 30_000)));

        Assert.Equal(desk.All[0].Request.Hook, HostedQuestionSet.Of(desk.Relayed, TaskOf, clock).Questions.Single().Hook);
    }

    // Four questions of nearly 64 KB fill the budget; a fifth does not fit and is named, and a small one after it does.
    [Fact]
    public void Questions_past_the_budget_are_left_while_a_smaller_later_one_still_fits()
    {
        // Each big one stays just under the cut (about 60 KB as the link writes it), so a dozen pass the 600 KB budget.
        var desk = Desk();
        var big = Enumerable.Range(1, 12).Select(i => Relay(desk, Bash($"big{i}", new string('x', 60_000)))).ToList();
        var small = Relay(desk, Bash("small"));

        var (questions, left) = HostedQuestionSet.Of(desk.Relayed, TaskOf, clock);

        // Sized as the link writes them, never past the budget, the oldest first; the rest named in Left.
        var written = questions.Sum(q => LinkJson.Write(new HostedQuestions(0, [q])).Length);
        Assert.True(written <= HostedQuestionSet.SetBudget, $"{written} bytes passed the budget");
        var kept = questions.Where(q => q.Id != small).Select(q => q.Id).ToList();
        Assert.Equal(big.Take(kept.Count), kept);
        Assert.Equal(big.Skip(kept.Count), left);
        Assert.NotEmpty(left);
        Assert.Contains(small, questions.Select(q => q.Id));
    }

    [Fact]
    public void A_question_is_sized_as_the_link_writes_it_so_non_ascii_text_is_cut_sooner()
    {
        // LinkJson writes every non-ASCII character as an escape six bytes long (the review of the code): 20,000 Georgian
        // letters are well under the 64 KB cut by length, and far over it as written.
        var desk = Desk();
        Relay(desk, Bash("georgian", new string('ქ', 20_000)));

        var (questions, _) = HostedQuestionSet.Of(desk.Relayed, TaskOf, clock);

        // Read back, since the cut JSON writes the marker's own ellipsis escaped too.
        var command = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(questions).Hook)!["tool_input"]!["command"]!.GetValue<string>();
        Assert.EndsWith(HostedCallFallback.CutMarker, command);
    }
}
