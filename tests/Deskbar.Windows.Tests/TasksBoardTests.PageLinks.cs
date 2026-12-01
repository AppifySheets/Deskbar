using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// LINKS IN A PAGE'S DESCRIPTION CLICK (task 2e21bddf, Petre of a page whose description named two pull requests: "links in
// here are not clickable; should be"). The page reuses the List's description box (DescriptionBlock), which takes no hits
// and leaves its links to the line's hand-made hit test (DescriptionLinkAt). A page has no line, so the box itself has to
// take the press: a RichTextBox only lets a Hyperlink in its document take a click when IsDocumentEnabled is set, and
// without it WPF keeps every link disabled (IsEnabled false), which is what a press on one met.
public partial class TasksBoardTests
{
    [Fact]
    public void A_link_in_a_pages_description_is_enabled_and_opens_its_address() => StaThread.Run(() =>
    {
        var opened = new List<Uri>();
        using var t = Build(width: 460, openUri: opened.Add);
        var id = t.Tasks.Create("Rebase open PRs when main moves", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.Describe(id, "The user asked why [PR 856](https://github.com/AppifySheets/Deskbar/pull/856) and https://example.com/pull/676 were not rebased.");
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();

        var box = Inside(t.Window.InboxPageContent!).OfType<RichTextBox>().Single(b => Equals(b.Tag, "task-description"));
        var links = Inside(box.Document).OfType<Hyperlink>().ToList();
        Assert.Equal(2, links.Count);
        // Every link can take a press (a disabled Hyperlink ignores it), and the box passes the press on to it.
        Assert.All(links, link => Assert.True(link.IsEnabled));
        Assert.True(box.IsHitTestVisible);
        Assert.True(box.IsDocumentEnabled);

        // Wiring only: a raised Click runs even on a disabled link, so the asserts above are what guard the fix.
        links[0].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal([new Uri("https://github.com/AppifySheets/Deskbar/pull/856")], opened);
    });
}
