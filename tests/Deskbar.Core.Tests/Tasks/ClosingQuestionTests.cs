using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// ClosingQuestion (Deskbar task 3255bcf5): whether a session's reply closes by asking the user something. Most cases are
// replies measured in real transcripts on 2026-12-06, shortened; the rest came from the review of the branch.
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
    [InlineData("Both are built. Please let me know which you prefer.")]
    // A question, then its options: bulleted, lettered and loose, or bold-lettered.
    [InlineData("I measured both.\n\nWhich way should it go?\n\n- A: keep it\n- B: drop it")]
    [InlineData("Which do you want?\n\nA. Keep it\n\nB. Drop it")]
    [InlineData("Which one do you want?\n\n**A** keep it\n\n**B** drop it")]
    // A question followed by its link alone, and a question ending on an address.
    [InlineData("CI is green.\n\nShould I merge it?\n\n[Deskbar #306](https://github.com/AppifySheets/Deskbar/pull/306)")]
    [InlineData("Is it live at https://deskbar.app?")]
    public void A_reply_closing_on_a_question_asks(string reply) => Assert.True(ClosingQuestion.AsksUser(reply));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    // A question answered by the reply itself, earlier on, or by what follows its heading or its lead-in.
    [InlineData("Why did it fail? Because the hook skipped it.\n\nFixed in the branch, CI is running.")]
    [InlineData("## What changed?\n\n- the hook\n- the nudge")]
    [InlineData("Why did it fail? Because the hook skipped it.\n\nThe fix:\n\n- one\n- two")]
    // Quoted words with a question mark, and a question mark that ends a sentence inside code.
    [InlineData("About \"where's the stop?\": it scrolled out of view.")]
    [InlineData("I ran `x ? y : z` and it matched.")]
    [InlineData("It printed\n```\nready? yes\n```\nso it works.")]
    [InlineData("The merge is still yours once CI is green. Deskbar is watching the pull request.")]
    // What someone else will tell the session is no ask of the user's.
    [InlineData("The release is building. Deskbar will let me know when it finishes.")]
    [InlineData("My merge request on the task is still open, and Deskbar will tell me if CI fails.")]
    public void A_reply_that_asks_nothing_at_its_close_does_not(string? reply) => Assert.False(ClosingQuestion.AsksUser(reply));
}
