using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The window an interactive Claude session runs in, found by walking up from its process (SessionWindow, task 0045ddbf).
// The chains are the shapes measured or documented in SessionWindow's header: a console window owned by its first client,
// Windows Terminal owning the window of every tab, VS Code left to the folder rule.
public class SessionWindowTests
{
    const int Deskbar = 900;

    static readonly Maybe<DateTimeOffset> NoStart = Maybe<DateTimeOffset>.None;

    static WindowInfo Window(nint hwnd, int pid, string process, string title = "w") =>
        new(new WindowHandle(hwnd), pid, process, null, title, null);

    // Deskbar opened a console on claude.exe (no Windows Terminal, Windows Server 2022): the console window reports
    // claude's launcher, its first client, as its owner; the session's process is the launcher's child.
    [Fact]
    public void A_console_opened_on_claude_is_found_through_the_launcher()
    {
        var tree = new FakeProcessTree();
        tree.Chain(("claude", 20), ("claude", 10), ("Deskbar-2.6.131-win-x64", Deskbar));

        var found = SessionWindow.Of(tree, 20, NoStart, [Window(0x40, Deskbar, "Deskbar-2.6.131-win-x64"), Window(0x50, 10, "claude")], Deskbar);

        Assert.Equal(new WindowHandle(0x50), found.Value);
    }

    // Claude typed into a shell: the console window belongs to the shell, two steps up, and the nearest owner wins over
    // anything further up.
    [Fact]
    public void A_console_a_shell_owns_is_found_and_the_nearest_owner_wins()
    {
        var tree = new FakeProcessTree();
        tree.Chain(("claude", 30), ("claude", 20), ("cmd", 10), ("WindowsTerminal", 5));

        var found = SessionWindow.Of(tree, 30, NoStart, [Window(0x60, 5, "WindowsTerminal"), Window(0x61, 10, "cmd")], Deskbar);

        Assert.Equal(new WindowHandle(0x61), found.Value);
    }

    // Windows Terminal runs a tab's program as its own child and owns the window.
    [Fact]
    public void A_windows_terminal_tab_is_found()
    {
        var tree = new FakeProcessTree();
        tree.Chain(("claude", 30), ("pwsh", 20), ("WindowsTerminal", 5), ("explorer", 2));

        var found = SessionWindow.Of(tree, 30, NoStart, [Window(0x70, 5, "WindowsTerminal")], Deskbar);

        Assert.Equal(new WindowHandle(0x70), found.Value);
    }

    // VS Code's windows all belong to one process whatever folder they show, so they are left to the folder rule, and the
    // walk ends at VS Code rather than reach whatever started it (review finding 1: a GitExtensions window would have
    // beaten the editor). It never reaches explorer's windows (the taskbar, folders) or Deskbar's own either.
    [Fact]
    public void Editors_what_started_them_explorer_and_deskbar_are_never_the_answer()
    {
        var editor = new FakeProcessTree();
        editor.Chain(("claude", 30), ("pwsh", 25), ("Code", 20), ("Code", 15), ("GitExtensions", 12), ("explorer", 2));
        Assert.True(SessionWindow.Of(editor, 30, NoStart,
            [Window(0x80, 15, "Code"), Window(0x82, 12, "GitExtensions"), Window(0x81, 2, "explorer")], Deskbar).HasNoValue);

        var shell = new FakeProcessTree();
        shell.Chain(("claude", 30), ("explorer", 2));
        Assert.True(SessionWindow.Of(shell, 30, NoStart, [Window(0x81, 2, "explorer")], Deskbar).HasNoValue);

        var started = new FakeProcessTree();
        started.Chain(("claude", 30), ("Deskbar-2.6.131-win-x64", Deskbar));
        Assert.True(SessionWindow.Of(started, 30, NoStart, [Window(0x90, Deskbar, "Deskbar-2.6.131-win-x64")], Deskbar).HasNoValue);
    }

    // A session whose process has gone (a listed row whose pid no longer opens) has no window to find.
    [Fact]
    public void A_process_that_is_gone_has_no_window()
    {
        var tree = new FakeProcessTree();

        Assert.True(SessionWindow.Of(tree, 68968, NoStart, [Window(0x50, 68968, "claude")], Deskbar).HasNoValue);
    }

    // Review finding 4: the pid comes from the last `claude agents` list, so Windows may have reused it since. A process
    // that is not Claude's, or that started well after the session, is a stranger and its window is never brought forward.
    // A process started a moment before the session (its launcher's normal lead) still counts.
    [Fact]
    public void A_reused_pid_is_not_the_session()
    {
        var session = new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);

        var stranger = new FakeProcessTree();
        stranger.Chain(("notepad", 30));
        Assert.True(SessionWindow.Of(stranger, 30, session, [Window(0x50, 30, "notepad")], Deskbar).HasNoValue);

        var later = new FakeProcessTree();
        later.Processes[30] = new ProcessFacts(30, "claude", 0, session.AddMinutes(10));
        Assert.True(SessionWindow.Of(later, 30, session, [Window(0x50, 30, "claude")], Deskbar).HasNoValue);

        var own = new FakeProcessTree();
        own.Processes[30] = new ProcessFacts(30, "claude", 0, session.AddSeconds(-2));
        Assert.Equal(new WindowHandle(0x50), SessionWindow.Of(own, 30, session, [Window(0x50, 30, "claude")], Deskbar).Value);
    }
}
