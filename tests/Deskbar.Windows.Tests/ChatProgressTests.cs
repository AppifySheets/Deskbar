using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Task e89c5fa8: the page shows Claude's progress the way the terminal does. The run of the turn under way opens by itself,
// each step says what it showed, and the working line and to-do card sit above the comment box (ChatProgressPanel). All text
// is made up.
public class ChatProgressTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);

    static ControlTemplate Bare() => (ControlTemplate)XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='RichTextBox'>"
        + "<ScrollViewer x:Name='PART_ContentHost' Focusable='False' VerticalScrollBarVisibility='Disabled'/></ControlTemplate>");

    static ChatStreamDeps Deps(ChatStreamState state) =>
        new(Bare(), _ => { }, (content, name, press) =>
        {
            var button = new Button { Content = content };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => press();
            return button;
        }, () => Now, state);

    static Maybe<DateTimeOffset> At(int seconds) => Now.AddSeconds(seconds);

    static ChatStep Step(string id, string label, bool done = true, int at = 0, string result = "") =>
        new(id, StepKind.Run, label, false, done, At(at)) { Result = result };

    static ChatSteps Run(string id, params ChatStep[] steps) => new(id, steps, steps[0].At);

    static ChatProgress Working(int since = -60, long tokens = 0, params PlanItem[] plan) => new(true, At(since), tokens, plan);

    static IEnumerable<object> Inside(object node) =>
        new[] { node }.Concat(node is DependencyObject d ? LogicalTreeHelper.GetChildren(d).Cast<object>().SelectMany(Inside) : []);

    static ChatStepsView Block(ChatStreamPanel panel) => Inside(panel).OfType<ChatStepsView>().Single();

    static string[] Words(object scope) => Inside(scope).OfType<TextBlock>().Select(t => t.Text).Where(t => t.Length > 0).ToArray();

    // ---- the run of the turn -----------------------------------------------------------------------------------------

    [Fact]
    public void The_run_of_the_turn_under_way_is_open_and_folds_when_the_turn_ends() => StaThread.Run(() =>
    {
        var panel = new ChatStreamPanel(Deps(new ChatStreamState()), [], false);
        var run = Run("r1", Step("a", "git fetch", at: 0, result: "no output"), Step("b", "dotnet test", done: false, at: 5));

        panel.Apply([run], live: true, progress: Working());
        Assert.True(Block(panel).IsOpen);
        Assert.Contains("└ no output", Words(panel));

        panel.Apply([run with { Steps = [run.Steps[0], run.Steps[1] with { Done = true }] }], live: true, progress: ChatProgress.None);
        Assert.False(Block(panel).IsOpen);
    });

    // A run older than the turn (Claude is still thinking about a new prompt) is the last turn's, and stays folded.
    [Fact]
    public void A_run_from_before_the_turn_began_stays_folded() => StaThread.Run(() =>
    {
        var panel = new ChatStreamPanel(Deps(new ChatStreamState()), [], false);
        panel.Apply([Run("r1", Step("a", "git fetch", at: -300))], live: true, progress: Working(since: -10));
        Assert.False(Block(panel).IsOpen);
    });

    // A session that is not live shows no turn: the transcript cannot tell a killed process from a busy one.
    [Fact]
    public void An_ended_session_opens_nothing() => StaThread.Run(() =>
    {
        var panel = new ChatStreamPanel(Deps(new ChatStreamState()), [], false);
        panel.Apply([Run("r1", Step("a", "git fetch"))], live: false, progress: Working());
        Assert.False(Block(panel).IsOpen);
    });

    // Folded by hand while the turn runs, it stays folded; opened by hand, it stays open after the turn.
    [Fact]
    public void The_owners_own_fold_or_open_wins() => StaThread.Run(() =>
    {
        var state = new ChatStreamState();
        var panel = new ChatStreamPanel(Deps(state), [], false);
        var run = Run("r1", Step("a", "git fetch", done: false));
        panel.Apply([run], live: true, progress: Working());
        var header = Inside(panel).OfType<Button>().First(b => AutomationProperties.GetName(b).Contains("step"));

        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.Apply([run], live: true, progress: Working(tokens: 5));
        Assert.False(Block(panel).IsOpen);

        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.Apply([run], live: true, progress: ChatProgress.None);
        Assert.True(Block(panel).IsOpen);
    });

    // ---- the working line and the to-do card -------------------------------------------------------------------------

    [Fact]
    public void The_working_line_names_the_running_step_the_turns_clock_and_its_tokens() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        line.Show(Working(since: -72, tokens: 3100), [Run("r1", Step("a", "dotnet test", done: false, at: -18))], live: true);

        Assert.Equal(Visibility.Visible, line.Visibility);
        Assert.Equal(" · running Ran dotnet test · 18 s · turn 1 m 12 s · ↓ 3.1k tokens", line.WorkingWords);
    });

    [Fact]
    public void Between_steps_the_line_says_thinking_and_with_no_turn_it_hides() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        line.Show(Working(since: -5), [Run("r1", Step("a", "git fetch"))], live: true);
        Assert.StartsWith(" · thinking", line.WorkingWords);

        line.Show(ChatProgress.None, [], live: true);
        Assert.Equal(Visibility.Collapsed, line.Visibility);
        line.Show(Working(), [], live: false);
        Assert.Equal(Visibility.Collapsed, line.Visibility);
    });

    [Fact]
    public void The_to_do_card_counts_what_is_done_and_marks_each_item_by_shape() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        line.Show(Working(plan: [new PlanItem("Read", PlanState.Done), new PlanItem("Build", PlanState.Active), new PlanItem("Ship", PlanState.Pending)]), [], live: true);

        Assert.Equal("Claude's plan · 1 of 3 done", line.PlanWords);
        var words = Words(line);
        Assert.Contains("[x]", words);
        Assert.Contains("[~]", words);
        Assert.Contains("[ ]", words);
    });

    // ---- what runs in the background (task de58043b) ----------------------------------------------------------------

    static BackgroundJob Agent(string id, string label, int since, int steps = 0, ChatStep? doing = null) =>
        new(id, BackgroundKind.Agent, label, At(since)) { Model = "Sonnet", Steps = steps, Doing = doing };

    // Claude's turn has ended ("I'll wait for the tests"), yet a subagent runs: the card shows without the working line.
    [Fact]
    public void After_the_turn_the_background_card_names_each_job_and_what_a_subagent_does_now() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        var progress = ChatProgress.None with
        {
            Background =
            [
                Agent("a1", "Build and run tests", since: -372, steps: 23, doing: Step("s", "dotnet test", done: false, at: -64)),
                new BackgroundJob("b1", BackgroundKind.Command, "dotnet build -c Release", At(-150)),
            ],
        };
        line.Show(progress, [], live: true);

        Assert.Equal(Visibility.Visible, line.Visibility);
        Assert.False(line.WorkingShown);
        Assert.Equal(
            "Running in the background · 2\n"
            + "Build and run tests · Sonnet · 6 m 12 s · 23 steps · running Ran dotnet test · 1 m 4 s\n"
            + "dotnet build -c Release · command · 2 m 30 s",
            line.BackgroundWords);
    });

    [Fact]
    public void A_subagent_with_no_step_yet_is_starting_and_between_steps_it_is_thinking() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        line.Show(ChatProgress.None with { Background = [Agent("a1", "Review", since: -3)] }, [], live: true);
        Assert.EndsWith("Review · Sonnet · 3 s · starting", line.BackgroundWords);

        line.Show(ChatProgress.None with { Background = [Agent("a1", "Review", since: -30, steps: 1)] }, [], live: true);
        Assert.EndsWith("Review · Sonnet · 30 s · 1 step · thinking", line.BackgroundWords);
    });

    // While the turn runs too, both show; a session that is not live shows neither; a Monitor past its timeout is gone.
    // Deskbar task 05ff383d: while Deskbar compacts a cold session before resuming it, the session is not live and its
    // transcript shows no turn, yet something is at work. The line says what, with its clock, and gives way to a real turn.
    [Fact]
    public void While_deskbar_compacts_or_wakes_the_session_the_working_line_says_so() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        var compacting = new ClaudeWakeStep(ClaudeWakeStep.CompactingWords, At(-42));
        // An ended session with a finished last turn and a background job from it: only the wake step shows.
        line.Show(ChatProgress.None with { Background = [Agent("a1", "Review", since: -600)] }, [Run("r1", Step("a", "git fetch"))],
            live: false, waking: compacting);
        Assert.True(line.WorkingShown);
        Assert.Equal(" · compacting the conversation before resuming · 42 s", line.WorkingWords);
        Assert.Equal("", line.BackgroundWords);

        // The resume: no clock is known.
        var waking = new ClaudeWakeStep(ClaudeWakeStep.WakingWords, Maybe<DateTimeOffset>.None);
        line.Show(ChatProgress.None, [], live: false, waking: waking);
        Assert.Equal(" · waking the session", line.WorkingWords);

        // Once the session runs its transcript decides: idle hides the line, however long the wake step lingers.
        line.Show(ChatProgress.None, [], live: true, waking: waking);
        Assert.Equal(Visibility.Collapsed, line.Visibility);

        // The turn has begun: the transcript's own words win.
        line.Show(Working(since: -5), [Run("r1", Step("a", "git fetch"))], live: true, waking: compacting);
        Assert.StartsWith(" · thinking", line.WorkingWords);

        // Nothing at work any more: the line hides.
        line.Show(ChatProgress.None, [], live: false);
        Assert.Equal(Visibility.Collapsed, line.Visibility);
    });

    // Deskbar task ec5f971a: a session on the paired server is live and at work by the server's word before this PC's copy
    // of its transcript shows the turn. The line says so at once, and the transcript's own words take over once it has it.
    [Fact]
    public void A_hosted_session_at_work_shows_the_line_before_its_transcript_has_the_turn() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        var hosted = new ClaudeWakeStep("on IT-PC094", Maybe<DateTimeOffset>.None) { Server = Guid.NewGuid() };
        line.Show(ChatProgress.None, [Run("r1", Step("a", "git fetch"))], live: true, waking: hosted);
        Assert.Equal(Visibility.Visible, line.Visibility);
        Assert.True(line.WorkingShown);
        Assert.Equal(" · on IT-PC094", line.WorkingWords);

        // The transcript has the turn now: its words win.
        line.Show(Working(since: -5), [Run("r1", Step("a", "git fetch"))], live: true, waking: hosted);
        Assert.StartsWith(" · thinking", line.WorkingWords);

        // The server says idle and the transcript has no turn: the line hides.
        line.Show(ChatProgress.None, [], live: true);
        Assert.Equal(Visibility.Collapsed, line.Visibility);
    });

    [Fact]
    public void The_card_needs_a_live_session_and_a_job_still_running() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        line.Show(Working() with { Background = [Agent("a1", "Review", since: -10)] }, [], live: true);
        Assert.True(line.WorkingShown);
        Assert.StartsWith("Running in the background · 1", line.BackgroundWords);

        line.Show(ChatProgress.None with { Background = [Agent("a1", "Review", since: -10)] }, [], live: false);
        Assert.Equal(Visibility.Collapsed, line.Visibility);

        var expired = new BackgroundJob("m1", BackgroundKind.Monitor, "PR checks", At(-120)) { Until = At(-1) };
        line.Show(ChatProgress.None with { Background = [expired] }, [], live: true);
        Assert.Equal(Visibility.Collapsed, line.Visibility);
    });

    [Fact]
    public void A_long_background_list_counts_what_it_leaves_out() => StaThread.Run(() =>
    {
        var line = new ChatProgressPanel(() => Now);
        var many = Enumerable.Range(1, ChatProgressPanel.BackgroundShown + 2).Select(i => Agent("a" + i, "Job " + i, since: -i)).ToList();
        line.Show(ChatProgress.None with { Background = many }, [], live: true);

        var rows = line.BackgroundWords.Split('\n');
        Assert.Equal($"Running in the background · {many.Count}", rows[0]);
        Assert.Contains("2 more", Words(line));
    });

    // A long list keeps the item Claude is on in view and counts what it leaves out.
    [Fact]
    public void A_long_to_do_list_shows_the_items_around_the_one_under_way() => StaThread.Run(() =>
    {
        var items = Enumerable.Range(1, 20).Select(i => new PlanItem($"Item {i}", i < 12 ? PlanState.Done : i == 12 ? PlanState.Active : PlanState.Pending)).ToArray();
        var line = new ChatProgressPanel(() => Now);
        line.Show(Working(plan: items), [], live: true);

        var words = Words(line);
        Assert.Contains("10 more above", words);
        Assert.Contains("Item 12", words);
        Assert.Contains("2 more", words);
        Assert.DoesNotContain("Item 1", words);
    });

    [Fact]
    public void Token_counts_read_like_the_terminals()
    {
        Assert.Equal("840", ChatProgressPanel.Tokens(840));
        Assert.Equal("3.1k", ChatProgressPanel.Tokens(3100));
        Assert.Equal("41k", ChatProgressPanel.Tokens(41905));
    }
}
