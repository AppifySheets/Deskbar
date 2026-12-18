using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// SWITCHING CLAUDE SUBSCRIPTIONS FROM THE PIPE (Deskbar task 6ff7038b): the twin of the tray's "Claude account" submenu
// (TrayMenu.AddClaudeAccountItems), through the same IClaudeAccounts the menu calls (ClaudeAccountSwitch in the app).
//
//   claude-account [list]                every stored account (number, email, organization, plan, which is current, until
//                                        when its sign-in holds); listing remembers the signed-in one first
//   claude-account use <number|email>    sign Claude Code in to that one, as /login would, from the stored copy
//   claude-account forget <number|email> drop a stored account (not the signed-in one)
//   claude-account sign-in               `claude auth login` with no window: the browser opens and finishes the sign-in
//                                        (Deskbar task 69214298), for an account not stored yet or an expired login
//
// Replies never carry a token (ClaudeAccounts.Describe).
public sealed partial class RemoteControl
{
    ControlReply ClaudeAccountsList() =>
        WithClaudeAccounts(accounts => accounts.List().Match(
            list => Success(new { claudeAccounts = DescribeAccounts(list) }),
            ControlReply.Fail));

    ControlReply ClaudeAccountUse(string named) =>
        WithClaudeAccounts(accounts => accounts.Use(named).Match(
            used => Success(new
            {
                claudeAccount = ClaudeAccounts.Label(used),
                note = "new Claude sessions start on this account; one already running may keep the one it started with until it is restarted",
            }),
            ControlReply.Fail));

    ControlReply ClaudeAccountForget(string named) =>
        WithClaudeAccounts(accounts => accounts.Forget(named).Match(
            gone => Success(new { forgotten = ClaudeAccounts.Label(gone) }),
            ControlReply.Fail));

    ControlReply ClaudeAccountSignIn() =>
        WithClaudeAccounts(accounts => accounts.SignInAnother().Match(
            () => Success(new { note = "the browser opens on Claude's sign-in page; once signed in there, Deskbar remembers the account and says so" }),
            ControlReply.Fail));

    static object[] DescribeAccounts(ClaudeAccountList list) =>
        list.Accounts.Select((account, i) => ClaudeAccounts.Describe(account, i + 1, account.Key == list.CurrentKey)).ToArray();

    ControlReply WithClaudeAccounts(Func<IClaudeAccounts, ControlReply> act) =>
        claudeAccounts is null ? ControlReply.Fail("Claude accounts cannot be switched from here.") : act(claudeAccounts);
}
