using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// ClosingQuestion (Deskbar task 3255bcf5): whether a session's reply closes by asking the user something. The cases are
// replies measured in real transcripts on 2026-12-06, shortened.
public class ClosingQuestionTests
{
    // The miss that started it: the question is not the reply's last sentence, but it is in the last paragraph.
    [Theory]
    [InlineData("A web link gets in by the clipboard.\n\nShould I add the clipboard item? The build plan is being written now, so it's easy to slip in.")]
    [InlineData("Two looks are in the mockup.\n\nWhich look do you want? If any of the behaviour is wrong, say so too.")]
    [InlineData("Is anything here wrong or missing?")]
    [InlineData("Done.\n\n**Which one?**")]
    // No question mark, but it asks for the user's say.
    [InlineData("The variable isn't read by anything now. Say if you want me to delete it.")]
    [InlineData("If you meant PR 658, its own session should rebase it; say so if you would rather I do it from here.")]
    [InlineData("It now goes against what you asked, but closing it is your call.")]
    // A question, then its options as a list.
    [InlineData("I measured both.\n\nWhich way should it go?\n\n- A: keep it\n- B: drop it")]
    public void A_reply_closing_on_a_question_asks(string reply) => Assert.True(ClosingQuestion.AsksUser(reply));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    // A question answered by the reply itself, earlier on.
    [InlineData("Why did it fail? Because the hook skipped it.\n\nFixed in the branch, CI is running.")]
    // Quoted words with a question mark, and a question mark in an address or in code.
    [InlineData("About \"where's the stop?\": it scrolled out of view.")]
    [InlineData("It is at [the page](https://example.com/a?b=c) and https://example.com/x?y=1 now.")]
    [InlineData("I ran `grep -E 'a?b'` and it matched.")]
    [InlineData("The merge is still yours once CI is green. Deskbar is watching the pull request.")]
    // What someone else will tell the session is no ask of the user's.
    [InlineData("The release is building. Deskbar will let me know when it finishes.")]
    [InlineData("My merge request on the task is still open, and Deskbar will tell me if CI fails.")]
    public void A_reply_that_asks_nothing_at_its_close_does_not(string? reply) => Assert.False(ClosingQuestion.AsksUser(reply));
}
