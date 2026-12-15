using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task bf518019: a dialog only the screen shows is read off `claude logs` (ScreenDialog) and put on the task with
// its answers as buttons (ScreenQuestion).
public class ScreenDialogTests
{
    // The end of `claude logs` on IT-PC094 on 2026-12-14 (Claude Code 2.1.347), colours kept, emails replaced.
    const string AccountPicker =
        "  merged, and the release is building now.\n\n✻ Brewed for 14s · done 1:58 AM\n" +
        "▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔\u001b[m  \u001b[1mThis session belongs to another account\u001b[m\u001b[K\n\u001b[K\n" +
        "  \u001b[38;2;153;153;153mStarted as    \u001b[ma@example.com\u001b[K\n" +
        "  \u001b[38;2;153;153;153mLogged in as  \u001b[mb@example.com (Org)\u001b[K\n\u001b[K\n" +
        "  \u001b[38;2;177;185;249m❯ Exit Claude Code\u001b[K\u001b[m\n" +
        "    Change login\u001b[K\n" +
        "    Copy to b@example.com (Org) and continue\u001b[K\n" +
        "    Continue, and don't ask again for a@example.com → b@example.com (Org)\u001b[K\n\u001b[K\n\u001b[K\n" +
        "  enter to confirm · esc to exit\u001b[K\u001b[88C";

    // The confirm that follows "Continue, and don't ask again", with Go Back preselected (same night, same machine).
    const string Confirm =
        "▔▔▔▔▔▔▔▔▔▔▔▔  Continue this session as b@example.com (Org)?\n\n" +
        "  Continuing this conversation in a new account shares its history, including the files that Claude read, with that\n" +
        "  account. Its organization's admins may be able to read it.\n\n" +
        "    Continue\n" +
        "  ❯ Go Back\n\n\n" +
        "  enter to confirm · esc to cancel";

    // A session at its idle prompt: the input line starts with the cursor too, but nothing under it names a key.
    const string IdlePrompt =
        "● Done. The pull request is open.\n\n" +
        "────────────────────────────────────────\n" +
        "❯ \n" +
        "────────────────────────────────────────\n" +
        "  ⏵⏵ auto mode on (shift+tab to cycle)";

    [Fact]
    public void The_account_picker_is_read_with_its_headline_lines_and_four_options()
    {
        // Arrays apart from the tuple: a tuple compares the arrays it holds by reference.
        var dialog = ScreenDialog.Of(AccountPicker).Value;
        Assert.Equal(new[] { "This session belongs to another account", "", "Started as    a@example.com", "Logged in as  b@example.com (Org)" }, dialog.Text);
        Assert.Equal(new[] { "Exit Claude Code", "Change login", "Copy to b@example.com (Org) and continue", "Continue, and don't ask again for a@example.com → b@example.com (Org)" }, dialog.Options);
        Assert.Equal((0, true), (dialog.Selected, dialog.OtherAccount));
    }

    [Fact]
    public void The_confirm_is_read_with_the_cursor_on_its_second_option()
    {
        var dialog = ScreenDialog.Of(Confirm).Value;
        Assert.Equal(new[] { "Continue", "Go Back" }, dialog.Options);
        Assert.Equal(("Continue this session as b@example.com (Org)?", 1, false), (dialog.Text[0], dialog.Selected, dialog.OtherAccount));
    }

    [Fact]
    public void The_cursor_moved_down_the_picker_is_read_where_it_is()
    {
        var moved = AccountPicker
            .Replace("❯ Exit Claude Code", "  Exit Claude Code")
            .Replace("    Continue, and don't", "  ❯ Continue, and don't");
        Assert.Equal(3, ScreenDialog.Of(moved).Value.Selected);
    }

    [Fact]
    public void The_idle_prompt_and_a_plain_screen_are_no_dialog() =>
        Assert.Equal((false, false, false),
            (ScreenDialog.Of(IdlePrompt).HasValue, ScreenDialog.Of("● Working on it\n").HasValue, ScreenDialog.Of("").HasValue));

    [Fact]
    public void A_numbered_permission_prompt_skips_its_indented_descriptions()
    {
        const string screen =
            "╭──────────────────────────────────────╮\n" +
            " Bash command\n\n" +
            "   git push origin feature\n\n" +
            " Do you want to proceed?\n" +
            " ❯ 1. Yes\n" +
            "   2. Yes, and don't ask again for git push commands in E:\\repo\n" +
            "      (this session only)\n" +
            "   3. No, and tell Claude what to do differently (esc)\n\n" +
            " Esc to cancel";
        var dialog = ScreenDialog.Of(screen).Value;
        Assert.Equal(new[] { "1. Yes", "2. Yes, and don't ask again for git push commands in E:\\repo", "3. No, and tell Claude what to do differently (esc)" }, dialog.Options);
        Assert.Equal("Do you want to proceed?", dialog.Text[^1]);
        Assert.Equal("Bash command", dialog.Text[0]);
    }

    // Deskbar task c13208cc: a Bash permission dialog with a hook's confirmation, as the card quoted it on 2026-12-15 on
    // IT-PC094. The command sits between two dashed rules (╌) and it and the hook's message carry a bar (│) in front. The
    // card showed the rules as wrapped lines of dashes and the bars as pipes, and lost the "Bash command" headline to the
    // line cap. The text keeps the headline and the words, without the rules or the bars.
    [Fact]
    public void A_permission_dialog_loses_its_dashed_rules_and_bars_but_keeps_its_headline()
    {
        var dashes = new string('╌', 200);
        var screen =
            new string('─', 200) + "\n" +
            " Bash command\n\n" +
            "   List production databases\n\n" +
            "   " + dashes + "\n" +
            "   │ cd \"D:/repo\" && dotnet script .claude/scripts/prod-sql-read.csx -- --db master \"select name from\n" +
            "   │  sys.databases order by name\" 2>&1 | tail -30\n" +
            "   " + dashes + "\n\n" +
            "   │ Hook PreToolUse:Bash requires confirmation for this command:\n" +
            "   │ prod-sql-read.csx must be run as: dotnet script .claude/scripts/prod-sql-read.csx -- <options> <sql>\n" +
            "   settings.json to update hooks\n\n" +
            " Do you want to proceed?\n" +
            " ❯ 1. Yes\n" +
            "   2. No\n\n" +
            " tab to amend · ctrl+x r to report unwanted prompt · esc to cancel";
        var dialog = ScreenDialog.Of(screen).Value;
        Assert.Equal(new[]
        {
            "Bash command", "", "List production databases", "",
            "cd \"D:/repo\" && dotnet script .claude/scripts/prod-sql-read.csx -- --db master \"select name from",
            "sys.databases order by name\" 2>&1 | tail -30", "",
            "Hook PreToolUse:Bash requires confirmation for this command:",
            "prod-sql-read.csx must be run as: dotnet script .claude/scripts/prod-sql-read.csx -- <options> <sql>",
            "settings.json to update hooks", "", "Do you want to proceed?",
        }, dialog.Text);
        Assert.Equal(new[] { "1. Yes", "2. No" }, dialog.Options);
    }

    [Fact]
    public void A_step_goes_toward_the_option_picked_and_stops_on_it()
    {
        var dialog = ScreenDialog.Of(AccountPicker).Value;
        Assert.Equal((ScreenDialog.Down, ScreenDialog.Up, false),
            (dialog.StepToward(3).Value, (dialog with { Selected = 3 }).StepToward(1).Value, dialog.StepToward(0).HasValue));
    }

    [Fact]
    public void Buttons_are_cut_to_forty_characters_and_stay_apart()
    {
        var labels = ScreenQuestion.Labels(ScreenDialog.Of(AccountPicker).Value);
        Assert.Equal(
            (4, true, 4),
            (labels.Count, labels.All(label => label.Length <= ScreenQuestion.MaxLabel), labels.Distinct(StringComparer.OrdinalIgnoreCase).Count()));
        Assert.Equal("Continue, and don't ask again for a@exa…", labels[3]);
    }

    [Fact]
    public void Options_alike_once_cut_are_numbered()
    {
        var dialog = new ScreenDialog(["Pick"], ["Continue with the long account name number one here", "Continue with the long account name number two here"], 0);
        Assert.Equal(new[] { "1. Continue with the long account name…", "2. Continue with the long account name…" }, ScreenQuestion.Labels(dialog));
    }

    [Fact]
    public void More_options_than_buttons_get_none()
    {
        var dialog = new ScreenDialog(["Pick"], ["a", "b", "c", "d", "e"], 0);
        Assert.Equal((0, true), (ScreenQuestion.Labels(dialog).Count, ScreenQuestion.Text(dialog, Maybe<string>.None).Contains("more answers than buttons")));
    }

    [Fact]
    public void A_click_picks_the_option_by_its_button()
    {
        var dialog = ScreenDialog.Of(AccountPicker).Value;
        Assert.Equal((3, false), (ScreenQuestion.Chosen(dialog, "Continue, and don't ask again for a@exa…").Value, ScreenQuestion.Chosen(dialog, "Something else").HasValue));
    }

    [Fact]
    public void The_question_quotes_the_dialog_and_warns_about_the_account()
    {
        var text = ScreenQuestion.Text(ScreenDialog.Of(AccountPicker).Value, Maybe.From("IT-PC094"));
        Assert.Equal((true, true, true, true),
            (text.StartsWith(ScreenQuestion.Opening, StringComparison.Ordinal), text.Contains("on IT-PC094"),
             text.Contains("> ❯ Exit Claude Code"), text.Contains("organization's admins")));
    }

    [Fact]
    public void Another_dialog_is_told_apart_by_its_options() =>
        Assert.Equal((true, false),
            (ScreenDialog.Of(AccountPicker).Value.SameAs(ScreenDialog.Of(AccountPicker).Value with { Selected = 2 }),
             ScreenDialog.Of(AccountPicker).Value.SameAs(ScreenDialog.Of(Confirm).Value)));

    // Deskbar task a1580e20: the pick a client sends with the ScreenPress act comes back as it went, and is refused when the
    // text holds no place or a place past the options.
    [Fact]
    public void A_pick_crosses_the_link_as_it_went()
    {
        var dialog = ScreenDialog.Of(AccountPicker).Value;
        var back = ScreenPick.FromActText(new ScreenPick(3, dialog.Options).ActText()).Value;
        Assert.Equal((3, true, true), (back.Target, back.Options.SequenceEqual(dialog.Options), back.On(dialog with { Selected = 1 })));
        Assert.Equal((false, false, false, false),
            (ScreenPick.FromActText("").HasValue, ScreenPick.FromActText("x\nA\nB").HasValue, ScreenPick.FromActText("2\nA\nB").HasValue,
             back.On(ScreenDialog.Of(Confirm).Value)));
    }

    // The screen a server sends is plain text, its last lines only, and still reads as the same dialog on the client.
    [Fact]
    public void The_screen_sent_over_the_link_reads_as_the_same_dialog()
    {
        var scrolled = string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i}\n")) + AccountPicker;
        var wire = ScreenDialog.ForWire(scrolled);
        Assert.Equal((false, true, ScreenDialog.WireLines),
            (wire.Contains('\u001b'), ScreenDialog.Of(wire).Value.SameAs(ScreenDialog.Of(AccountPicker).Value), wire.Split('\n').Length));
    }
}
