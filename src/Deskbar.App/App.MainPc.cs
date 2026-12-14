using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using H.NotifyIcon;
using Deskbar.Core;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;

namespace Deskbar.App;

// THE MAIN PC, WIRED IN (Deskbar task 8875a256; MainPc in Core says what it is, GitHubCli.MainPc.cs where it lives). Three
// things only the app can do:
//   - read the login's gist once a minute and store the answer (WorkspaceManager.RememberMainPc), which the Claude inbox's
//     `enabled` reads (AppState.ClaudeInboxInEffect, App.Inbox.cs), so making another PC main stops this one within a minute;
//   - make this PC the main one, for Manage's button and `main-pc this` alike (MakeThisPcMain, one helper so they cannot
//     drift);
//   - say once per run, in a tray balloon, when no PC is main yet: right after the release that brought the main PC, every
//     PC's inbox goes quiet until the person picks one, and without a word they would only notice when a labelled issue
//     sits untaken.
// Nothing is read while sessions do not keep their tasks (ClaudeTasksInEffect off: no inbox to steer) or on a PC that runs
// sessions for another one (never main, so its answer is always "no", whatever the gist says).
public partial class App
{
    IDisposable? mainPcWatch;

    // A read still out makes the next tick skip, so a slow GitHub never stacks reads up. UI thread only.
    bool mainPcReading;

    // The "no PC is main" balloon is shown once per run at most.
    bool nobodyMainAnnounced;

    // Whether the gist was read (or written) successfully in this run since sessions last began keeping their tasks. The
    // inbox waits for it (MainPcKnown): state.json's answer may be days old, from before another PC was made main or from
    // before tasks were switched off (no reads then), and the inbox ticks at once on start, before the first read is back.
    // Without this a PC that WAS main would race the new main PC on its first tick (review of the first cut). UI thread only.
    bool mainPcReadThisRun;

    // Counts "Make this PC the main one" calls. A minute's read that went out before a write and comes back after it would
    // store the old answer over the new one (review of the first cut), so a read drops its answer when this moved meanwhile.
    int mainPcWrites;

    // What the inbox's `enabled` asks on top of AppState.ClaudeInboxInEffect (App.Inbox.cs).
    bool MainPcKnown => mainPcReadThisRun;

    // Called once at start-up, beside the Claude inbox. The first read comes a few seconds in rather than at once, so it
    // queues behind the rest of start-up; then every minute, the inbox's own pace.
    void StartMainPcWatch(WorkspaceManager workspaces, System.Reactive.Concurrency.IScheduler uiScheduler) =>
        mainPcWatch = Observable.Timer(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1), uiScheduler)
            .Do(_ => { if (!workspaces.State.ClaudeTasksInEffect) mainPcReadThisRun = false; })
            .Where(_ => !mainPcReading && workspaces.State is { ClaudeTasksInEffect: true, RemoteServer: false })
            .Subscribe(_ => ReadMainPc(workspaces));

    // One read, started and finished on the UI thread (the awaits come back to it), so the state is written there as every
    // other setting is. A failure keeps what was read last and is only traced: GitHub being away is today's answer.
    async void ReadMainPc(WorkspaceManager workspaces)
    {
        mainPcReading = true;
        var writes = mainPcWrites;
        try
        {
            (await GitHubCli.ReadMainPc()).Match(
                read =>
                {
                    // A write landed while this read was out: its answer is older than what the write stored.
                    if (writes != mainPcWrites) return;
                    workspaces.RememberMainPc(read.Mark, read.GistId, DateTimeOffset.Now);
                    mainPcReadThisRun = true;
                    if (read.Mark.HasNoValue) AnnounceNobodyMain();
                },
                error => ClickTrace.Write($"main pc: the gist could not be read, keeping the last answer: {error}"));
        }
        catch (Exception e)
        {
            // async void: an exception here would end the app. Nothing in the read is expected to throw.
            ClickTrace.Write($"main pc: the read threw {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            mainPcReading = false;
        }
    }

    /// <summary>
    /// Makes this PC the main one: refused on a PC that runs sessions for another one; otherwise reads the gist (to write
    /// into the one that exists), writes this PC's mark and stores it at once, so this PC's inbox starts on its next tick
    /// and every other PC stops on its next read. Answers the line Manage shows. Call on the UI thread.
    /// </summary>
    internal async Task<Result<string>> MakeThisPcMain(WorkspaceManager workspaces)
    {
        var allowed = MainPc.CanBeMain(workspaces.State);
        if (allowed.IsFailure) return Result.Failure<string>(allowed.Error);
        // Counted before the first await, so a minute's read that is out now drops its answer (see mainPcWrites).
        mainPcWrites++;
        var read = await GitHubCli.ReadMainPc();
        if (read.IsFailure) return Result.Failure<string>($"GitHub could not be read, so nothing changed: {read.Error}");
        var mark = new MainPcMark(workspaces.MachineId(), Environment.MachineName, DateTimeOffset.Now);
        return (await GitHubCli.WriteMainPc(read.Value.GistId, mark))
            .MapError(error => $"The main PC could not be written to GitHub: {error}")
            .Tap(gist => workspaces.RememberMainPc(mark, gist, DateTimeOffset.Now))
            .Tap(_ => mainPcReadThisRun = true)
            .Tap(gist => ClickTrace.Write($"main pc: this PC ({mark.Name}) is the main one now, gist {gist}"))
            .Map(_ => MainPc.Describe(workspaces.State, workspaces.MachineId()));
    }

    // The balloon, best effort like the update's (Announce in App.xaml.cs): Windows may drop it, and the same words are in
    // Manage's GitHub tab, where clicking it leads.
    void AnnounceNobodyMain()
    {
        if (nobodyMainAnnounced || trayIcon is null) return;
        nobodyMainAnnounced = true;
        try
        {
            trayIcon.ShowNotification(
                title: "No PC takes GitHub threads labelled claude",
                message: "Pick the main PC: click here on the PC you read your tasks on, then Make this PC the main one.");
            ClickTrace.Write("main pc: nobody is main, balloon requested");
        }
        catch (Exception e)
        {
            ClickTrace.Write($"main pc: nobody is main, balloon threw {e.GetType().Name}: {e.Message}");
        }
    }

    // A click on any tray balloon. Routed by what is true NOW rather than by which balloon came last, since Windows keeps
    // balloons in the Action Center and one may be clicked long after another came out (review of the first cut): an
    // update waiting wins, as the update balloon was the first; otherwise, with nobody main, Manage on its GitHub tab.
    void OnBalloonClicked()
    {
        if (availableUpdate is not null || storeUpdate is not null) OnUpdateNotificationClicked();
        else if (manager?.State.MainPcId is null) OpenManageOnGitHub();
    }

    // Manage, opened (or brought forward) on its GitHub tab, where the main PC's line and button are.
    void OpenManageOnGitHub()
    {
        OpenManage();
        if (manageWindow is { } shown) shown.GitHubTabItem.IsSelected = true;
    }
}
