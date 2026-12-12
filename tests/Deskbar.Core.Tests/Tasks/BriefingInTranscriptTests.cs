using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// BriefingInTranscript and the short resume briefing (task c1c79bff, pick 4): a resume whose conversation still holds
// this session's own full start briefing, with today's commands, on the live chain and with no compaction since, is not
// sent the task commands again.
public sealed class BriefingInTranscriptTests
{
    const string Sid = "92943450-aaaa-bbbb-cccc-1234567890ab";
    const string Other = "60e5807c-aaaa-bbbb-cccc-1234567890ab";
    static readonly DateTimeOffset At = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    static readonly ClaudeHookEvent Resume = new("SessionStart", Sid, @"C:\repos\TaskSpaces", "resume", Headless: false);

    static readonly Maybe<TaskItem> Own = Maybe.From(new TaskItem(Guid.NewGuid(), "Fix the bar", Guid.NewGuid(),
        TaskStatus.InProgress, "", Maybe<string>.None, At, At, At, [], []));

    // A transcript line as Claude Code writes it: compact JSON, uuid and parentUuid first, the hook's output as content.
    // The hook text is the real briefing (full or held), JSON-escaped the way the transcript stores it.
    static string Hook(string uuid, string? parent, string text) =>
        $$$"""{"parentUuid":{{{Parent(parent)}}},"isSidechain":false,"attachment":{"type":"hook_success","hookName":"SessionStart:resume","hookEvent":"SessionStart","content":{{{System.Text.Json.JsonSerializer.Serialize(text)}}}},"uuid":"{{{uuid}}}"}""";

    static string Turn(string uuid, string? parent) =>
        $$$"""{"parentUuid":{{{Parent(parent)}}},"isSidechain":false,"type":"assistant","message":{"content":"OK"},"uuid":"{{{uuid}}}"}""";

    static string Boundary(string uuid) =>
        $$$"""{"parentUuid":null,"type":"system","subtype":"compact_boundary","content":"Conversation compacted","uuid":"{{{uuid}}}"}""";

    static string Parent(string? parent) => parent is null ? "null" : $"\"{parent}\"";

    static string Full(string sid = Sid) =>
        SessionBriefing.Start(Resume with { SessionId = sid }, Own, []);

    static string Held() => SessionBriefing.Start(Resume, Own, [], held: true);

    [Fact]
    public void A_full_briefing_since_the_last_compaction_is_held() =>
        Assert.True(BriefingInTranscript.StillHeld([Boundary("a"), Turn("b", "a"), Hook("c", "b", Full()), Turn("d", "c")], Sid));

    [Fact]
    public void A_held_briefing_after_the_full_one_still_counts_the_full_one() =>
        Assert.True(BriefingInTranscript.StillHeld([Hook("a", null, Full()), Turn("b", "a"), Hook("c", "b", Held()), Turn("d", "c")], Sid));

    [Fact]
    public void A_held_briefing_alone_is_not_held() =>
        Assert.False(BriefingInTranscript.StillHeld([Boundary("a"), Hook("b", "a", Held()), Turn("c", "b")], Sid));

    [Fact]
    public void A_compaction_after_the_briefing_drops_it() =>
        Assert.False(BriefingInTranscript.StillHeld([Hook("a", null, Full()), Turn("b", "a"), Boundary("c"), Turn("d", "c")], Sid));

    [Fact]
    public void A_forked_copys_inherited_briefing_is_not_this_sessions() =>
        Assert.False(BriefingInTranscript.StillHeld([Hook("a", null, Full(Other)), Turn("b", "a")], Sid));

    // A Deskbar release since the briefing may have changed the commands or the rules: the digest no longer matches.
    [Fact]
    public void A_briefing_with_an_old_digest_is_not_held() =>
        Assert.False(BriefingInTranscript.StillHeld(
            [Hook("a", null, Full().Replace(SessionBriefing.DigestLine(Sid), "Deskbar briefing 00000000.")), Turn("b", "a")], Sid));

    // A /rewind to before the briefing leaves it in the file on a dead branch: the live leaf does not descend from it.
    [Fact]
    public void A_briefing_left_on_a_rewound_branch_is_not_held() =>
        Assert.False(BriefingInTranscript.StillHeld([Turn("a", null), Hook("b", "a", Full()), Turn("c", "b"), Turn("d", "a")], Sid));

    [Fact]
    public void A_request_blob_quoting_the_briefing_does_not_count() =>
        Assert.False(BriefingInTranscript.StillHeld(
            [Boundary("a"), $$$"""{"type":"api-request-blob","message":{"content":{{{System.Text.Json.JsonSerializer.Serialize(Full())}}}}}"""], Sid));

    [Fact]
    public void No_transcript_means_the_full_briefing() =>
        Assert.False(BriefingInTranscript.StillHeld((string?)null, Sid));

    // The file road: read backwards in chunks, the same answer as the lines.
    [Fact]
    public void The_file_is_read_from_the_end()
    {
        var path = Path.Combine(Path.GetTempPath(), $"briefing-{Guid.NewGuid():N}.jsonl");
        try
        {
            var filler = Enumerable.Range(0, 3000).Select(i => Turn($"f{i}", i == 0 ? null : $"f{i - 1}"));
            File.WriteAllLines(path, [.. filler, Hook("h", "f2999", Full()), Turn("z", "h")]);
            Assert.True(BriefingInTranscript.StillHeld(path, Sid));
            File.AppendAllLines(path, [Boundary("y")]);
            Assert.False(BriefingInTranscript.StillHeld(path, Sid));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_held_resume_gets_its_task_without_the_commands()
    {
        var full = Full();
        var held = Held();

        Assert.Contains("Fix the bar", held);
        Assert.Contains("still apply", held);
        Assert.DoesNotContain("task ask - --session", held);
        Assert.DoesNotContain(SessionBriefing.DigestPrefix, held);
        Assert.Contains("task ask - --session", full);
        Assert.Contains(SessionBriefing.DigestLine(Sid), full);
        Assert.True(held.Length < full.Length / 2, $"held {held.Length} vs full {full.Length}");
    }

    [Fact]
    public void A_reopened_task_gets_the_full_briefing_even_when_held() =>
        Assert.Contains("task ask - --session", SessionBriefing.Start(Resume, Own, [], reopened: true, held: true));
}
