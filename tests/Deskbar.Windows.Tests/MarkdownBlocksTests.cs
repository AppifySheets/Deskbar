using System.Windows;
using System.Windows.Documents;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// The comment threads' markdown (MarkdownBlocks; docs/superpowers/specs/2026-11-22-tasks-board-design.md, "Comments" and
// "Left to the builder": no WebView, a subset of markdown rendered in WPF). One test per construct the subset covers,
// and one for what it does not: anything else shows as the text it is. FlowDocuments are dispatcher objects, so these
// run on an STA thread like the window tests, though nothing is shown.
public class MarkdownBlocksTests
{
    static string TextOf(TextElement element) => new TextRange(element.ContentStart, element.ContentEnd).Text;

    // A list item's own text, without the marker a TextRange over the whole item includes.
    static string ItemText(ListItem item) => string.Concat(item.Blocks.SelectMany(BlockInlines).OfType<Run>().Select(r => r.Text));

    static string TextOf(FlowDocument document) => new TextRange(document.ContentStart, document.ContentEnd).Text;

    // Every inline in the document, however deep, in order.
    static IEnumerable<Inline> InlinesOf(FlowDocument document) =>
        document.Blocks.SelectMany(BlockInlines);

    static IEnumerable<Inline> BlockInlines(Block block) => block switch
    {
        Paragraph p => p.Inlines.SelectMany(Deep),
        List l => l.ListItems.SelectMany(i => i.Blocks).SelectMany(BlockInlines),
        Section s => s.Blocks.SelectMany(BlockInlines),
        Table t => t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells).SelectMany(c => c.Blocks).SelectMany(BlockInlines),
        _ => [],
    };

    static IEnumerable<Inline> Deep(Inline inline) =>
        new[] { inline }.Concat(inline is Span span ? span.Inlines.SelectMany(Deep) : []);

    [Fact]
    public void Paragraphs_are_split_by_a_blank_line() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("The branch is built.\n\nSwapping in means stopping the build.");

        var paragraphs = document.Blocks.OfType<Paragraph>().ToList();
        Assert.Equal(2, paragraphs.Count);
        Assert.Equal("The branch is built.", TextOf(paragraphs[0]));
        Assert.Equal("Swapping in means stopping the build.", TextOf(paragraphs[1]));
    });

    [Fact]
    public void A_single_newline_breaks_the_line_inside_a_paragraph() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("one\ntwo");

        var paragraph = Assert.Single(document.Blocks.OfType<Paragraph>());
        Assert.Contains(paragraph.Inlines, i => i is LineBreak);
    });

    [Fact]
    public void Double_stars_are_bold() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("this is **important** now");

        Assert.Equal("important", TextOf(Assert.Single(InlinesOf(document).OfType<Bold>())));
        Assert.Equal("this is important now", TextOf(document).Trim());
    });

    // Deskbar task d7fe85a5: a link to a GitHub thread says whether it is an issue or a pull request, whatever the session
    // wrote; not twice when the words before it say so, and a link without the number keeps its words.
    [Theory]
    [InlineData("Approve [db-scripts #12](https://github.com/o/db-scripts/issues/12) before [stock #812](https://github.com/o/stock/pull/812).",
        "Approve db-scripts issue #12 before stock PR #812.")]
    [InlineData("Merge PR [stock #812](https://github.com/o/stock/pull/812)", "Merge PR stock #812")]
    [InlineData("**Merge [stock #812](https://github.com/o/stock/pull/812)**", "Merge stock PR #812")]
    [InlineData("The pull request **[stock #812](https://github.com/o/stock/pull/812)** is green", "The pull request stock #812 is green")]
    [InlineData("See [the grid fix](https://github.com/o/stock/pull/812)", "See the grid fix")]
    public void A_link_to_a_GitHub_thread_says_which_kind_it_is(string markdown, string shown) => StaThread.Run(() =>
        Assert.Equal(shown, TextOf(MarkdownBlocks.Render(markdown)).Trim()));

    [Fact]
    public void Single_stars_are_italic() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("an *aside* here");

        Assert.Equal("aside", TextOf(Assert.Single(InlinesOf(document).OfType<Italic>())));
    });

    [Fact]
    public void Backticks_are_inline_code() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("run `deskbar.cmd help` first");

        var code = Assert.Single(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
        Assert.Equal("deskbar.cmd help", code.Text);
        // Nothing inside code is read as markdown.
        Assert.Equal("a **b**", Assert.Single(InlinesOf(MarkdownBlocks.Render("`a **b**`")).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag)).Text);
    });

    [Fact]
    public void A_fenced_block_is_code_kept_line_for_line() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("Before\n\n```powershell\ndotnet build -c Release\n  **not bold**\n```\n\nAfter");

        var blocks = document.Blocks.OfType<Paragraph>().ToList();
        Assert.Equal(3, blocks.Count);
        var code = blocks[1];
        Assert.Equal(MarkdownBlocks.CodeBlockTag, code.Tag);
        Assert.Contains("dotnet build -c Release", TextOf(code));
        Assert.Contains("  **not bold**", TextOf(code));
        Assert.DoesNotContain(code.Inlines, i => i is Bold);
        Assert.DoesNotContain("powershell", TextOf(code));
    });

    [Fact]
    public void A_link_opens_through_the_opener() => StaThread.Run(() =>
    {
        var opened = new List<Uri>();
        var document = MarkdownBlocks.Render("see [the PR](https://github.com/AppifySheets/Deskbar/pull/398) now", opened.Add);

        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        Assert.Equal("the PR", TextOf(link));
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal([new Uri("https://github.com/AppifySheets/Deskbar/pull/398")], opened);
    });

    // "COPY LINK" ON A RIGHT-CLICK (task ed98ac02: "link right click should give me copy link"). The menu's one item
    // copies the address, through the copy the tests hand in, and says "Copied" at the pointer.
    static string CopyLinkFrom(Hyperlink link)
    {
        var menu = Assert.IsType<System.Windows.Controls.ContextMenu>(MarkdownBlocks.LinkMenuOf(link));
        var item = Assert.IsType<System.Windows.Controls.MenuItem>(Assert.Single(menu.Items));
        Assert.Equal("Copy link", item.Header);
        item.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent, item));
        return (string)item.ToolTip;
    }

    [Theory]
    [InlineData("see [the PR](https://github.com/AppifySheets/Deskbar/pull/398) now", "https://github.com/AppifySheets/Deskbar/pull/398")]
    [InlineData("at https://example.com/a b", "https://example.com/a")]
    // A space or a non-Latin letter is copied escaped, so the address pastes whole.
    [InlineData("[page](<https://example.com/my page?q=ჯ>)", "https://example.com/my%20page?q=%E1%83%AF")]
    // A file is copied as the path Windows writes, the same as its hover text.
    [InlineData("[variants](file:///C:/Projects/design/index.html)", @"C:\Projects\design\index.html")]
    public void A_right_click_on_a_link_offers_copy_link(string markdown, string copied) => StaThread.Run(() =>
    {
        var copies = new List<string>();
        var notes = new List<string>();
        var link = Assert.Single(InlinesOf(MarkdownBlocks.Render(markdown, _ => { }, copies.Add, notes.Add)).OfType<Hyperlink>());

        Assert.Equal(copied, CopyLinkFrom(link));
        Assert.Equal([copied], copies);
        Assert.Equal([MarkdownBlocks.CopiedNote], notes);
        // Asked again, it is the same menu: made once, on the first right-click.
        Assert.Same(MarkdownBlocks.LinkMenuOf(link), MarkdownBlocks.LinkMenuOf(link));
    });

    // A task id's link copies its markdown link, as "Copy link" on a task line does.
    [Fact]
    public void Copy_link_on_a_task_id_copies_the_markdown_link() => StaThread.Run(() =>
    {
        var id = Guid.Parse("30a1e404-aaaa-4bbb-8ccc-ddddeeeeffff");
        var board = Deskbar.Core.Tasks.TaskBoard.Empty
            .AddNote("Deploy recipes", CSharpFunctionalExtensions.Maybe<Guid>.None, DateTimeOffset.UnixEpoch, id).Value.Board;
        var copies = new List<string>();
        var document = MarkdownBlocks.Render("Recipes (30a1e404)", _ => { }, copies.Add, _ => { }, Deskbar.Core.Tasks.TaskMentions.On(board));

        CopyLinkFrom(Assert.Single(InlinesOf(document).OfType<Hyperlink>()));
        // The same task written as a markdown link to its address copies the same markdown link.
        CopyLinkFrom(Assert.Single(InlinesOf(MarkdownBlocks.Render($"see [it]({Deskbar.Core.Tasks.TaskLink.Web(id)})", _ => { }, copies.Add, _ => { })).OfType<Hyperlink>()));
        Assert.Equal([Deskbar.Core.Tasks.TaskLink.Markdown(id), Deskbar.Core.Tasks.TaskLink.Markdown(id)], copies);
    });

    // A link in a TextBlock (a task line's question) has the menu too.
    [Fact]
    public void A_link_in_a_text_block_has_copy_link_too() => StaThread.Run(() =>
    {
        var link = Assert.Single(MarkdownBlocks.InlinesOf("Merge [PR 22](https://example.com/22)").SelectMany(Deep).OfType<Hyperlink>());

        Assert.NotNull(MarkdownBlocks.LinkMenuOf(link));
    });

    // The right-click is the link's own: taken on the link, so it never bubbles on to the read-only box's Copy, Cut and
    // Paste, and the link's menu opens. ContextMenuEventArgs has no public constructor, so it is made the way WPF's
    // popup service makes it.
    [Fact]
    public void A_right_click_on_a_link_is_taken_by_the_link() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("see [the PR](https://example.com/22) now", _ => { }, _ => { }, _ => { });
        var box = new System.Windows.Controls.RichTextBox { Document = document, IsReadOnly = true, IsDocumentEnabled = true };
        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        var reachedBox = false;
        box.ContextMenuOpening += (_, _) => reachedBox = true;

        var args = (System.Windows.Controls.ContextMenuEventArgs)Activator.CreateInstance(typeof(System.Windows.Controls.ContextMenuEventArgs),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [link, true], null)!;
        args.RoutedEvent = System.Windows.Controls.ContextMenuService.ContextMenuOpeningEvent;
        link.RaiseEvent(args);

        var menu = MarkdownBlocks.LinkMenuOf(link)!;
        try
        {
            Assert.True(args.Handled);
            Assert.False(reachedBox);
            Assert.True(menu.IsOpen);
        }
        finally
        {
            menu.IsOpen = false;
        }
    });

    // Task 7f151ba3: a link whose text is itself an address, [https://...](https://...), read its text again, found a
    // bare address there and put a Hyperlink inside the Hyperlink, which WPF refuses with an exception that closed the
    // app. A link's text is one link; an address in it, bold or not, is text. The same holds in a TextBlock's inlines.
    [Theory]
    [InlineData("[https://github.com/AppifySheets/Deskbar/pull/700](https://github.com/AppifySheets/Deskbar/pull/700)")]
    [InlineData("[**https://github.com/AppifySheets/Deskbar/pull/700**](https://github.com/AppifySheets/Deskbar/pull/700)")]
    [InlineData("[the page file:///C:/Projects/index.html](file:///C:/Projects/index.html)")]
    public void An_address_in_a_link_s_text_is_not_a_second_link(string markdown) => StaThread.Run(() =>
    {
        var opened = new List<Uri>();
        var link = Assert.Single(InlinesOf(MarkdownBlocks.Render(markdown, opened.Add)).OfType<Hyperlink>());
        Assert.DoesNotContain(link.Inlines.SelectMany(Deep), inline => inline is Hyperlink);
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Single(opened);

        var inlines = MarkdownBlocks.InlinesOf(markdown).SelectMany(Deep).ToArray();
        Assert.Single(inlines.OfType<Hyperlink>());
    });

    [Fact]
    public void A_bare_web_address_is_a_link() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("CI: https://github.com/AppifySheets/Deskbar/actions/runs/1.");

        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        // The full stop ending the sentence is not part of the address.
        Assert.Equal(new Uri("https://github.com/AppifySheets/Deskbar/actions/runs/1"), link.NavigateUri);
    });

    // A comment can come from a session, so a click must never run a program: a share (opening one signs in to its
    // server) and a scheme that starts a program stay text. What a local file's click does is FileLink's, in Core.
    [Theory]
    [InlineData("[setup](file://server/share/setup.html)")]
    [InlineData("[settings](ms-settings:display)")]
    [InlineData("[stream](file:///C:/docs/page.html:run.exe)")]
    public void A_link_that_is_neither_a_web_address_nor_a_local_file_stays_text(string markdown) => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render(markdown);

        Assert.Empty(InlinesOf(document).OfType<Hyperlink>());
        Assert.Equal(markdown, TextOf(document).Trim());
    });

    // Task f9f25172 ("when giving file links, they should be clickable too"): his screenshot's question named a mockup
    // page as a file link and the panel showed the markdown written out.
    [Theory]
    [InlineData("the page: [soft blue variants](file:///C:/Projects/design/light/index.html)", @"C:\Projects\design\light\index.html")]
    [InlineData(@"the page: [soft blue variants](C:\Projects\design\light\index.html)", @"C:\Projects\design\light\index.html")]
    [InlineData(@"the page: [soft blue variants](<C:\My Projects\light\index.html>)", @"C:\My Projects\light\index.html")]
    public void A_link_to_a_local_file_is_a_link(string markdown, string path) => StaThread.Run(() =>
    {
        var opened = new List<Uri>();
        var document = MarkdownBlocks.Render(markdown, opened.Add);

        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        Assert.Equal("soft blue variants", TextOf(link));
        Assert.Equal(path, link.ToolTip);
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal(path, Assert.Single(opened).LocalPath);
    });

    [Fact]
    public void A_bare_file_address_is_a_link() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("It is at file:///C:/Projects/design/index.html.");

        Assert.Equal(@"C:\Projects\design\index.html", Assert.Single(InlinesOf(document).OfType<Hyperlink>()).NavigateUri.LocalPath);
    });

    // Task 3cb8e4e6 (a user asked): a path written as code, and nothing else, is the file link the same path would be as a
    // markdown link: the code look inside a link, underlined, a click that goes to the opener and copies nothing.
    [Theory]
    [InlineData(@"start it: `C:\Users\me\dev\start-x.cmd` now", @"C:\Users\me\dev\start-x.cmd")]
    [InlineData("start it: `C:/Users/me/dev/start-x.cmd` now", @"C:\Users\me\dev\start-x.cmd")]
    [InlineData(@"start it: `C:\Program Files\x\a.exe` now", @"C:\Program Files\x\a.exe")]
    public void A_path_in_backticks_is_a_file_link(string markdown, string path) => StaThread.Run(() =>
    {
        var opened = new List<Uri>();
        var copied = new List<string>();
        var document = MarkdownBlocks.Render(markdown, opened.Add, copied.Add, _ => { });

        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        Assert.Equal(path, link.NavigateUri.LocalPath);
        Assert.Equal(path, link.ToolTip);
        // The code look inside the link, and an underline, so the link is not told by colour alone.
        var code = Assert.Single(link.Inlines.OfType<Run>());
        Assert.Equal(MarkdownBlocks.CodeTag, code.Tag);
        Assert.Equal(markdown.Split('`')[1], code.Text);
        Assert.Same(TextDecorations.Underline, link.TextDecorations);
        // A click goes to the opener (FileLink's plan, in the default one), and no longer copies.
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal(path, Assert.Single(opened).LocalPath);
        Assert.False(Press(code));
        Assert.Empty(copied);
    });

    // A command with switches, a word, a variable, a share, a stream and a "! " span are not paths: code, as before, with
    // its press that copies.
    [Theory]
    [InlineData(@"C:\tools\x.exe --help")]
    [InlineData(@"C:\tools\npm.cmd install")]
    [InlineData("dotnet build")]
    [InlineData("start-x.cmd")]
    [InlineData(@"%APPDATA%\Deskbar\x.cmd")]
    [InlineData(@"\\server\share\a.cmd")]
    [InlineData(@"C:\a.html:run.exe")]
    [InlineData(@"! C:\x\a.cmd")]
    public void Other_code_stays_code_that_copies(string code) => StaThread.Run(() =>
    {
        var copied = new List<string>();
        var document = MarkdownBlocks.Render($"see `{code}` here", copy: copied.Add, note: _ => { });

        Assert.Empty(InlinesOf(document).OfType<Hyperlink>());
        var run = Assert.Single(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
        Assert.True(Press(run));
        Assert.Equal([code], copied);
    });

    [Fact]
    public void A_bang_span_holding_a_path_keeps_its_run_button() => StaThread.Run(() =>
    {
        var (runner, _) = Runner();
        var document = MarkdownBlocks.Render(@"type `! C:\x\a.cmd`", note: _ => { }, run: runner);

        Assert.Empty(InlinesOf(document).OfType<Hyperlink>());
        Assert.Single(RunButtons(document));
    });

    // The right-click copies the path as written; where there is a runner it offers "Run in a terminal" under it, as a code
    // span does.
    [Fact]
    public void A_right_click_on_a_path_link_copies_the_path_as_written() => StaThread.Run(() =>
    {
        var copies = new List<string>();
        var link = Assert.Single(InlinesOf(MarkdownBlocks.Render("`C:/Users/me/start-x.cmd`", _ => { }, copies.Add, _ => { })).OfType<Hyperlink>());

        Assert.Equal("C:/Users/me/start-x.cmd", CopyLinkFrom(link));
        Assert.Equal(["C:/Users/me/start-x.cmd"], copies);
    });

    [Fact]
    public void A_path_link_with_a_runner_offers_copy_link_alone() => StaThread.Run(() =>
    {
        var (runner, ran) = Runner();
        var copies = new List<string>();
        var link = Assert.Single(InlinesOf(MarkdownBlocks.Render(@"`C:\Users\me\start-x.cmd`", _ => { }, copies.Add, _ => { }, run: runner)).OfType<Hyperlink>());

        var menu = Assert.IsType<System.Windows.Controls.ContextMenu>(MarkdownBlocks.LinkMenuOf(link));
        Assert.Same(menu, MarkdownBlocks.LinkMenuOf(link));
        var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
        Assert.Equal(["Copy link"], items.Select(i => i.Header));
        items.ForEach(i => i.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent, i)));
        Assert.Equal([@"C:\Users\me\start-x.cmd"], copies);
        Assert.Empty(ran);
    });

    // No link inside a link: code in a link's text stays code.
    [Fact]
    public void A_path_in_a_link_s_text_is_not_a_second_link() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render(@"[the file `C:\x\a.html`](https://example.com)");

        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        Assert.Equal(new Uri("https://example.com"), link.NavigateUri);
        Assert.Contains(link.Inlines.OfType<Run>(), run => Equals(run.Tag, MarkdownBlocks.CodeTag));
    });

    // A task line's question is a TextBlock's inlines: its links are links, so a path there is one too.
    [Fact]
    public void A_path_in_backticks_in_a_task_line_is_a_link_too() => StaThread.Run(() =>
    {
        var link = Assert.Single(MarkdownBlocks.InlinesOf(@"run `C:\x\start.cmd`").SelectMany(Deep).OfType<Hyperlink>());
        Assert.Equal(@"C:\x\start.cmd", link.NavigateUri.LocalPath);
    });

    [Fact]
    public void Dashes_make_a_bullet_list() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("Left:\n- the hooks\n- **the skill**\n* the window");

        var list = Assert.Single(document.Blocks.OfType<List>());
        Assert.Equal(TextMarkerStyle.Disc, list.MarkerStyle);
        Assert.Equal(["the hooks", "the skill", "the window"], list.ListItems.Select(ItemText));
        Assert.Single(InlinesOf(document).OfType<Bold>());
    });

    [Fact]
    public void Numbers_make_a_numbered_list() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("3. build\n4. test");

        var list = Assert.Single(document.Blocks.OfType<List>());
        Assert.Equal(TextMarkerStyle.Decimal, list.MarkerStyle);
        Assert.Equal(3, list.StartIndex);
        Assert.Equal(["build", "test"], list.ListItems.Select(ItemText));
    });

    [Fact]
    public void Unknown_markdown_shows_as_text() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("#tag\n| a | b |\n**unclosed");

        Assert.All(document.Blocks, b => Assert.IsType<Paragraph>(b));
        var text = TextOf(document);
        // "#tag" has no space after its hash, so it is not a heading (as on GitHub) and stays as written.
        Assert.Contains("#tag", text);
        Assert.Contains("| a | b |", text);
        Assert.Contains("**unclosed", text);
        Assert.Empty(InlinesOf(document).OfType<Bold>());
    });

    // A quote block as a session writes one (Deskbar task cd394cb8: a message "ready to send" showed every line with
    // its ">" and the table and list inside it as rows of pipes and dashes). The ">" lines become one tagged section,
    // the markers are gone, and what they held is read as markdown again: bold, a paragraph break at a bare ">", a
    // table and a list. The line before it and the line after it stay paragraphs of their own.
    [Fact]
    public void Lines_starting_with_a_marker_are_one_quote_read_as_markdown() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render(
            "Here is the message:\n" +
            "> **Firewall request**\n" +
            ">\n" +
            "> Please allow:\n" +
            ">\n" +
            "> | Destination | Port |\n" +
            "> |---|---|\n" +
            "> | 10.0.0.44 | 1433/TCP |\n" +
            ">\n" +
            "> - one works\n" +
            "> - two time out\n" +
            "after");

        var quote = Assert.Single(document.Blocks.OfType<Section>());
        Assert.Equal(MarkdownBlocks.QuoteBlockTag, quote.Tag);
        Assert.True(quote.BorderThickness.Left > 0);
        Assert.Equal(["Here is the message:", "after"], document.Blocks.OfType<Paragraph>().Select(p => TextOf(p).Trim()));

        var inner = quote.Blocks.ToList();
        Assert.Equal([typeof(Paragraph), typeof(Paragraph), typeof(Table), typeof(List)], inner.Select(b => b.GetType()));
        Assert.Equal("Firewall request", TextOf(Assert.Single(InlinesOf(document).OfType<Bold>())));
        var table = (Table)inner[2];
        Assert.Equal(["Destination", "Port"], CellTexts(table.RowGroups[0].Rows[0]));
        Assert.Equal(["10.0.0.44", "1433/TCP"], CellTexts(table.RowGroups[1].Rows[0]));
        Assert.Equal(["one works", "two time out"], ((List)inner[3]).ListItems.Select(ItemText));
        Assert.DoesNotContain(">", TextOf(quote));
        // The last block inside gives up its gap, so the rule ends with the text.
        Assert.Equal(0, inner[^1].Margin.Bottom);
    });

    // Up to three spaces may stand before the marker, a quote nests, a paragraph ends where a quote starts, and a
    // line without the marker ends the quote (no lazy continuation; see the header).
    [Fact]
    public void A_quote_nests_and_ends_at_a_line_without_its_marker() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("intro\n   > outer\n> > inner\nplain");

        var quote = Assert.Single(document.Blocks.OfType<Section>());
        Assert.Equal("outer", TextOf((Paragraph)quote.Blocks.FirstBlock).Trim());
        var nested = Assert.IsType<Section>(quote.Blocks.LastBlock);
        Assert.Equal(MarkdownBlocks.QuoteBlockTag, nested.Tag);
        Assert.Equal("inner", TextOf(nested).Trim());
        Assert.Equal(["intro", "plain"], document.Blocks.OfType<Paragraph>().Select(p => TextOf(p).Trim()));
    });

    // A ">" with no space after it is a comparison, not a quote, so it keeps its meaning; and a run of markers (a
    // pasted merge conflict's ">>>>>>> origin/main") nests three quotes deep, then the rest stays as written.
    [Fact]
    public void A_comparison_stays_text_and_quotes_nest_three_deep_at_most() => StaThread.Run(() =>
    {
        var comparison = MarkdownBlocks.Render(">=5 GB free\n>90% used");
        Assert.All(comparison.Blocks, b => Assert.IsType<Paragraph>(b));
        Assert.Contains(">=5 GB free", TextOf(comparison));

        var conflict = MarkdownBlocks.Render(">>>>>>> origin/main");
        var depth = 0;
        Block block = Assert.Single(conflict.Blocks);
        while (block is Section section) { depth++; block = Assert.Single(section.Blocks); }
        Assert.Equal(3, depth);
        Assert.Equal(">>>> origin/main", TextOf(Assert.IsType<Paragraph>(block)).Trim());
    });

    // Task descriptions are written in sections under "## ..." lines (2026-11-23): each heading is its own semibold
    // paragraph without its hashes, the closing kind of hashes dropped too, and it ends the paragraph above it.
    [Fact]
    public void Headings_are_semibold_lines_without_their_hashes() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("intro line\n## What you need to do next\n1. answer\n### Done ###");

        var headings = document.Blocks.OfType<Paragraph>().Where(p => Equals(p.Tag, MarkdownBlocks.HeadingTag)).ToList();
        Assert.Equal(["What you need to do next", "Done"], headings.Select(h => TextOf(h).Trim()));
        Assert.All(headings, h => Assert.Equal(FontWeights.SemiBold, h.FontWeight));
        Assert.Equal("intro line", TextOf(document.Blocks.First()).Trim());
        Assert.Single(document.Blocks.OfType<List>());
    });

    // A table as a session writes one (task 24813c78, where the Inbox chat showed it as rows of pipes): a header row, a
    // dashes row, body rows. The cells hold their text without the pipes, the header is its own tagged row group in
    // semibold, colons align columns, and bold inside a cell is still bold.
    static IReadOnlyList<string> CellTexts(TableRow row) => row.Cells.Select(c => TextOf(c).Trim()).ToArray();

    [Fact]
    public void A_pipe_table_is_a_table() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render(
            "Where the time goes:\n\n| Counterparties | Window | Sale lines |\n|---|:---:|---:|\n| one customer | 2 years | 37k |\n| all | 1 year | **over 10M** |\n\nafter");

        var table = Assert.Single(document.Blocks.OfType<Table>());
        Assert.Equal(MarkdownBlocks.TableTag, table.Tag);
        Assert.Equal(3, table.Columns.Count);
        Assert.Equal(MarkdownBlocks.TableHeaderTag, table.RowGroups[0].Tag);
        var header = Assert.Single(table.RowGroups[0].Rows);
        Assert.Equal(["Counterparties", "Window", "Sale lines"], CellTexts(header));
        Assert.All(header.Cells, c => Assert.Equal(FontWeights.SemiBold, ((Paragraph)c.Blocks.FirstBlock).FontWeight));
        var body = table.RowGroups[1].Rows;
        Assert.Equal(["one customer", "2 years", "37k"], CellTexts(body[0]));
        Assert.Equal(["all", "1 year", "over 10M"], CellTexts(body[1]));
        Assert.Equal([TextAlignment.Left, TextAlignment.Center, TextAlignment.Right],
            body[0].Cells.Select(c => ((Paragraph)c.Blocks.FirstBlock).TextAlignment));
        Assert.Equal("over 10M", TextOf(Assert.Single(InlinesOf(document).OfType<Bold>())));
        Assert.Equal(["Where the time goes:", "after"], document.Blocks.OfType<Paragraph>().Select(p => TextOf(p).Trim()));
    });

    // As upstream markdown has it: a table may follow its lead-in line with no blank line between, rows may go without
    // outer pipes, a short row is filled with empty cells, and an escaped pipe stays inside its cell. Unlike upstream,
    // a line with no pipe ends the table (it is far likelier a sentence than a one-cell row; see TableOf).
    [Fact]
    public void A_table_may_follow_its_lead_in_line_and_rows_may_be_loose() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("lead in\na | b\n--- | ---\nx \\| y | z\nshort |\nafter");

        var table = Assert.Single(document.Blocks.OfType<Table>());
        Assert.Equal(["a", "b"], CellTexts(table.RowGroups[0].Rows[0]));
        Assert.Equal(["x | y", "z"], CellTexts(table.RowGroups[1].Rows[0]));
        Assert.Equal(["short", ""], CellTexts(table.RowGroups[1].Rows[1]));
        Assert.Equal(["lead in", "after"], document.Blocks.OfType<Paragraph>().Select(p => TextOf(p).Trim()));
    });

    // A heading or list item right under a table starts its own block even with a pipe in it; body cells carry no
    // weight of their own, so a document drawn semibold keeps them semibold; and a link's address does not count
    // toward its column's share of the width, only its words.
    [Fact]
    public void A_table_ends_at_the_next_block_and_sizes_columns_by_shown_text() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render(
            "| PR | What |\n|---|---|\n| [#306](https://example.com/a/very/long/address/that/goes/on/and/on/for/ever) | a much longer summary of what it does |\n## Next | step\n- a | b");

        var table = Assert.Single(document.Blocks.OfType<Table>());
        Assert.Single(table.RowGroups[1].Rows);
        Assert.Single(document.Blocks.OfType<List>());
        Assert.Single(document.Blocks.OfType<Paragraph>(), p => Equals(p.Tag, MarkdownBlocks.HeadingTag));
        Assert.True(table.Columns[0].Width.Value < table.Columns[1].Width.Value);
        Assert.All(table.RowGroups[1].Rows[0].Cells,
            c => Assert.Equal(DependencyProperty.UnsetValue, c.Blocks.FirstBlock.ReadLocalValue(TextElement.FontWeightProperty)));
    });

    [Fact]
    public void A_table_whose_dashes_row_has_another_cell_count_stays_text() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("| a | b | c |\n|---|---|\n| 1 | 2 | 3 |");

        Assert.Empty(document.Blocks.OfType<Table>());
        Assert.Contains("| a | b | c |", TextOf(document));
    });

    [Fact]
    public void Nothing_renders_as_an_empty_document() => StaThread.Run(() =>
        Assert.Empty(MarkdownBlocks.Render("   \n\n").Blocks));

    // --- copy on a click (task b6af9445) ---------------------------------------------------------------------------
    // The copies go to a list handed in, never to the clipboard, which is shared with the person at the machine.

    // A left press on the element, as the read-only box routes one to the run under the pointer; true when taken.
    static bool Press(TextElement element)
    {
        var press = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent,
        };
        element.RaiseEvent(press);
        return press.Handled;
    }

    // A second press during the flash restarts it; the background the run had before the first press comes back.
    [Fact]
    public void A_second_press_during_the_flash_puts_the_old_background_back() => StaThread.Run(() =>
    {
        var copied = new List<string>();
        var document = MarkdownBlocks.Render("run `git pull --rebase` now", copy: copied.Add, note: _ => { });
        var code = Assert.Single(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
        var original = code.Background;

        Press(code);
        Assert.NotSame(original, code.Background);
        Press(code);
        var frame = new System.Windows.Threading.DispatcherFrame();
        var wait = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        wait.Tick += (_, _) => { wait.Stop(); frame.Continue = false; };
        wait.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);

        Assert.Same(original, code.Background);
        Assert.Equal(2, copied.Count);
    });

    [Fact]
    public void Inline_code_copies_the_whole_command_when_pressed() => StaThread.Run(() =>
    {
        var copied = new List<string>();
        var notes = new List<string>();
        var document = MarkdownBlocks.Render("on contabo1 run `docker logs contabo1-infisical-backup-infisical-backup-1` around it",
            copy: copied.Add, note: notes.Add);

        var code = Assert.Single(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
        Assert.Equal(MarkdownBlocks.CopyHint, code.ToolTip);
        Assert.True(Press(code));
        Assert.Equal(["docker logs contabo1-infisical-backup-infisical-backup-1"], copied);
        // Task f39f5db3: the press says it copied, in a note at the pointer.
        Assert.Equal([MarkdownBlocks.CopiedNote], notes);
    });

    // The default note is a real tooltip at the mouse pointer, one per thread: a second copy reuses it rather than
    // standing a second note beside the first, and it closes by itself.
    [Fact]
    public void The_default_note_is_one_tooltip_at_the_pointer_that_closes_by_itself() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("run `git pull --rebase` and `git push`", copy: _ => { });
        var codes = InlinesOf(document).OfType<Run>().Where(r => Equals(r.Tag, MarkdownBlocks.CodeTag)).ToList();

        Press(codes[0]);
        var note = Assert.IsType<System.Windows.Controls.ToolTip>(MarkdownBlocks.NoteOnThisThread);
        Assert.True(note.IsOpen);
        Assert.Equal(MarkdownBlocks.CopiedNote, note.Content);
        Assert.Equal(System.Windows.Controls.Primitives.PlacementMode.Mouse, note.Placement);

        Press(codes[1]);
        Assert.Same(note, MarkdownBlocks.NoteOnThisThread);
        Assert.True(note.IsOpen);

        var frame = new System.Windows.Threading.DispatcherFrame();
        var wait = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        wait.Tick += (_, _) => { wait.Stop(); frame.Continue = false; };
        wait.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Assert.False(note.IsOpen);
    });

    [Fact]
    public void A_fenced_block_copies_all_its_lines() => StaThread.Run(() =>
    {
        var copied = new List<string>();
        var document = MarkdownBlocks.Render("```\ngit pull --rebase\n  ./bootstrap.sh\n```", copy: copied.Add, note: _ => { });

        var block = Assert.Single(document.Blocks.OfType<Paragraph>());
        Assert.True(Press(block));
        Assert.Equal([$"git pull --rebase{Environment.NewLine}  ./bootstrap.sh"], copied);
    });

    [Fact]
    public void Quoted_words_copy_without_their_quote_marks() => StaThread.Run(() =>
    {
        var copied = new List<string>();
        var document = MarkdownBlocks.Render("then \"Pull and redeploy\" and “merge it”", copy: copied.Add, note: _ => { });

        var quotes = InlinesOf(document).OfType<Run>().Where(r => Equals(r.Tag, MarkdownBlocks.QuoteTag)).ToList();
        Assert.Equal(["Pull and redeploy", "merge it"], quotes.Select(q => q.Text));
        // The marks stay on screen, as written.
        Assert.Equal("then \"Pull and redeploy\" and “merge it”", TextOf(document).Trim());
        quotes.ForEach(q => Press(q));
        Assert.Equal(["Pull and redeploy", "merge it"], copied);
    });

    [Fact]
    public void A_quote_holding_other_markdown_keeps_it() => StaThread.Run(() =>
    {
        var document = MarkdownBlocks.Render("say \"[PR 22](https://example.com/22)\" or \"https://example.com\" or \"`x`\"", copy: _ => { });

        Assert.DoesNotContain(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.QuoteTag));
        Assert.Equal(2, InlinesOf(document).OfType<Hyperlink>().Count());
        Assert.Single(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
    });

    [Fact]
    public void Code_inside_a_link_and_a_task_line_copy_nothing() => StaThread.Run(() =>
    {
        var copied = new List<string>();
        var notes = new List<string>();
        var document = MarkdownBlocks.Render("[`deskbar.cmd`](https://example.com)", copy: copied.Add, note: notes.Add);
        var inLink = Assert.Single(InlinesOf(document).OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
        Assert.False(Press(inLink));
        Assert.Empty(notes);

        var line = MarkdownBlocks.InlinesOf("run `deskbar.cmd help` and \"Done\"").SelectMany(Deep).ToList();
        var code = Assert.Single(line.OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.CodeTag));
        Assert.Null(code.ToolTip);
        Assert.DoesNotContain(line.OfType<Run>(), r => Equals(r.Tag, MarkdownBlocks.QuoteTag));
        Assert.Empty(copied);
    });

    // Task 1789d0e3: a task named by its id in plain text is a link to it, its title on hover, its click the task's web
    // link (which the opener reads as "open this task in its window"). In a longer code span, or with no lookup handed in,
    // it stays text (a span holding only the id is the next test's).
    [Fact]
    public void A_task_id_the_board_knows_is_a_link_to_that_task() => StaThread.Run(() =>
    {
        var id = Guid.Parse("30a1e404-aaaa-4bbb-8ccc-ddddeeeeffff");
        var board = Deskbar.Core.Tasks.TaskBoard.Empty
            .AddNote("Deploy recipes\nsecond line", CSharpFunctionalExtensions.Maybe<Guid>.None, DateTimeOffset.UnixEpoch, id).Value.Board;
        var taskOf = Deskbar.Core.Tasks.TaskMentions.On(board);
        var opened = new List<Uri>();

        var document = MarkdownBlocks.Render("Recipes (30a1e404), and in code `show 30a1e404`.", opened.Add, taskOf: taskOf);
        var link = Assert.Single(InlinesOf(document).OfType<Hyperlink>());
        Assert.Equal(MarkdownBlocks.TaskLinkTag, link.Tag);
        Assert.Equal("30a1e404", TextOf(link));
        Assert.Equal("Deploy recipes", link.ToolTip);
        Assert.Equal("Recipes (30a1e404), and in code show 30a1e404.", TextOf(document).Trim());
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, link));
        Assert.Equal(Deskbar.Core.Tasks.TaskLink.Web(id), Assert.Single(opened).OriginalString);

        Assert.Empty(InlinesOf(MarkdownBlocks.Render("Recipes (30a1e404)")).OfType<Hyperlink>());
        Assert.Single(MarkdownBlocks.InlinesOf("asks about 30a1e404", taskOf: taskOf).SelectMany(Deep).OfType<Hyperlink>());
    });

    // Task 82a48eb6: a manager reply listed tasks as `2fc63639` in backticks and none could be clicked. A code span that
    // is only a known task's id is its link, drawn as a bare id is (no code font, no copy). A span with more in it, a
    // command naming the id, stays code; so does an id the board does not know, and any span inside a link's text.
    [Fact]
    public void A_code_span_holding_only_a_task_id_is_a_link_to_that_task() => StaThread.Run(() =>
    {
        var id = Guid.Parse("30a1e404-aaaa-4bbb-8ccc-ddddeeeeffff");
        var board = Deskbar.Core.Tasks.TaskBoard.Empty
            .AddNote("Deploy recipes", CSharpFunctionalExtensions.Maybe<Guid>.None, DateTimeOffset.UnixEpoch, id).Value.Board;
        var taskOf = Deskbar.Core.Tasks.TaskMentions.On(board);
        var opened = new List<Uri>();

        var document = MarkdownBlocks.Render("- `30a1e404` recipes: done as `30A1E404`.", opened.Add, taskOf: taskOf);
        var links = InlinesOf(document).OfType<Hyperlink>().ToArray();
        Assert.Equal(2, links.Length);
        Assert.All(links, link => Assert.Equal(MarkdownBlocks.TaskLinkTag, link.Tag));
        // The link's own runs, not a TextRange: at the start of a list item a TextRange takes the bullet marker too.
        Assert.Equal(new[] { "30a1e404", "30A1E404" }, links.Select(link => string.Concat(link.Inlines.OfType<Run>().Select(run => run.Text))).ToArray());
        Assert.Equal("Deploy recipes", links[0].ToolTip);
        Assert.DoesNotContain(InlinesOf(document).OfType<Run>(), run => Equals(run.Tag, MarkdownBlocks.CodeTag));
        links[0].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, links[0]));
        Assert.Equal(Deskbar.Core.Tasks.TaskLink.Web(id), Assert.Single(opened).OriginalString);

        // A command naming the id, an id no task has, and a span inside a link's text: code (or link text), no task link.
        Assert.Empty(InlinesOf(MarkdownBlocks.Render("Run `deskbar task show 30a1e404` or `deadbeef`.", taskOf: taskOf)).OfType<Hyperlink>());
        var inLink = InlinesOf(MarkdownBlocks.Render("[see `30a1e404`](https://example.com)", taskOf: taskOf)).ToArray();
        var outer = Assert.Single(inLink.OfType<Hyperlink>());
        Assert.NotEqual(MarkdownBlocks.TaskLinkTag, outer.Tag);
        Assert.Contains(outer.Inlines.OfType<Run>(), run => Equals(run.Tag, MarkdownBlocks.CodeTag) && run.Text == "30a1e404");
    });

    // THE RUN BUTTON (Deskbar task 5b367f87): after a shell fence and a "! " line or span, never on other code, and only
    // where the caller gave a runner.

    static IReadOnlyList<System.Windows.Controls.Border> RunButtons(FlowDocument document) => Buttons(document, MarkdownBlocks.RunButtonTag);

    static IReadOnlyList<System.Windows.Controls.Border> Buttons(FlowDocument document, string tag) =>
        InlinesOf(document).SelectMany(Deep).OfType<InlineUIContainer>().Distinct()
            .Select(c => c.Child).OfType<System.Windows.Controls.Border>()
            .Where(b => Equals(b.Tag, tag)).ToList();

    static (CommandRunner Runner, List<Deskbar.Core.Tasks.CommandToRun> Ran) Runner()
    {
        var ran = new List<Deskbar.Core.Tasks.CommandToRun>();
        return (new CommandRunner(ran.Add, run => "Run in " + run.Shell), ran);
    }

    [Fact]
    public void A_shell_fence_and_a_bang_line_get_the_run_button_and_run_their_command() => StaThread.Run(() =>
    {
        var (runner, ran) = Runner();
        var document = MarkdownBlocks.Render("In the Claude terminal, type:\n\n! cd \"C:/x\" && dotnet script roles.csx\n\n```pwsh\ngh run list\n```",
            note: _ => { }, run: runner);

        var buttons = RunButtons(document);
        Assert.Equal(2, buttons.Count);
        // A press then a release on each, as a click is; a release alone runs nothing.
        buttons.ToList().ForEach(b => new[] { UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeftButtonUpEvent }.ToList().ForEach(routed =>
            b.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = routed })));
        Assert.Equal([new("cd \"C:/x\" && dotnet script roles.csx", Deskbar.Core.Tasks.CommandShell.GitBash),
            new Deskbar.Core.Tasks.CommandToRun("gh run list", Deskbar.Core.Tasks.CommandShell.PowerShell)], ran);
    });

    // Deskbar task 385a564c ("pressing run usually does nothing the first time"): the chat moves the button under a still
    // pointer between the press and the release, which gave it a MouseLeave that disarmed it. Now the press holds the
    // mouse, so neither a MouseLeave nor a capture lost to a redraw that replaced the button loses the run, and the
    // release after a lost capture does not run it a second time.
    [Fact]
    public void A_press_on_the_run_button_runs_once_whatever_moves_before_the_release() => StaThread.Run(() =>
    {
        var (runner, ran) = Runner();
        var buttons = RunButtons(MarkdownBlocks.Render("! git status\n\n! git log", note: _ => { }, run: runner));
        Assert.Equal(2, buttons.Count);
        static void Raise(UIElement element, RoutedEvent routed) =>
            element.RaiseEvent(routed == UIElement.MouseLeftButtonDownEvent || routed == UIElement.MouseLeftButtonUpEvent
                ? new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = routed }
                : new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = routed });

        // The page slides the button away mid-click: the release still runs it.
        new[] { UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeaveEvent, UIElement.MouseLeftButtonUpEvent }.ToList()
            .ForEach(routed => Raise(buttons[0], routed));
        // A redraw takes the button, and its capture, before the release: the press runs once, and the release runs nothing more.
        new[] { UIElement.MouseLeftButtonDownEvent, UIElement.LostMouseCaptureEvent, UIElement.MouseLeftButtonUpEvent }.ToList()
            .ForEach(routed => Raise(buttons[1], routed));

        Assert.Equal(["git status", "git log"], ran.Select(r => r.Command));
    });

    // Deskbar task 385a564c, "Two separate buttons": on the task's own page (a runner that can show a run there) a command
    // gets Run here beside Run, which runs it with InPage; a private command does not, nor does text anywhere else.
    [Fact]
    public void On_the_page_a_command_gets_run_here_beside_run() => StaThread.Run(() =>
    {
        var ran = new List<Deskbar.Core.Tasks.CommandToRun>();
        var onPage = new CommandRunner(ran.Add, _ => "", InPage: true);
        var document = MarkdownBlocks.Render("```pwsh\ngh run list\n```\n\n```pwsh private\nNew-Key\n```", note: _ => { }, run: onPage);

        var here = Buttons(document, MarkdownBlocks.RunHereButtonTag);
        Assert.Single(here);
        Assert.Equal(2, RunButtons(document).Count);
        new[] { UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeftButtonUpEvent }.ToList().ForEach(routed =>
            here[0].RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = routed }));
        Assert.Equal([new Deskbar.Core.Tasks.CommandToRun("gh run list", Deskbar.Core.Tasks.CommandShell.PowerShell, InPage: true)], ran);

        var (elsewhere, _) = Runner();
        Assert.Empty(Buttons(MarkdownBlocks.Render("```pwsh\ngh run list\n```", run: elsewhere), MarkdownBlocks.RunHereButtonTag));
    });

    // Deskbar task 8c355016 ("for the merge loop, show only first 5 lines and hide the rest under show all"): a fenced
    // block past FoldedCodeLines + 1 lines shows its first FoldedCodeLines, a "Show all" toggle and its Run button; the
    // run, the copy and, after the toggle, the drawn text are the whole block. One line over the limit is not folded.
    [Fact]
    public void A_long_code_block_folds_to_five_lines_and_show_all_opens_it() => StaThread.Run(() =>
    {
        var lines = Enumerable.Range(1, 12).Select(i => $"echo line{i}").ToArray();
        var (runner, ran) = Runner();
        var copied = new List<string>();
        var document = MarkdownBlocks.Render("```bash\n" + string.Join("\n", lines) + "\n```", copy: copied.Add, note: _ => { }, run: runner);
        var code = Assert.Single(document.Blocks.OfType<Paragraph>());
        static IReadOnlyList<System.Windows.Controls.TextBlock> Toggles(Paragraph p) =>
            p.Inlines.OfType<InlineUIContainer>().Select(c => c.Child).OfType<System.Windows.Controls.TextBlock>()
                .Where(t => Equals(t.Tag, MarkdownBlocks.ShowAllCodeTag)).ToList();

        Assert.Contains("echo line5", TextOf(code));
        Assert.DoesNotContain("echo line6", TextOf(code));
        var toggle = Assert.Single(Toggles(code));
        Assert.Equal("Show all (7 more lines)", toggle.Text);

        // The Run button runs the whole script, folded or not.
        var button = Assert.Single(RunButtons(document));
        new[] { UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeftButtonUpEvent }.ToList().ForEach(routed =>
            button.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                System.Windows.Input.MouseButton.Left) { RoutedEvent = routed }));
        Assert.Equal(string.Join("\n", lines), Assert.Single(ran).Command);

        // The toggle's press opens the block and copies nothing. Raised as Mouse.MouseDown, the bubbling event a real
        // press is, so the block's own copy-on-press would see it if the toggle did not take it (MouseLeftButtonDown is
        // a direct event and would never reach the paragraph).
        toggle.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
            System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent });
        Assert.Empty(copied);
        Assert.Contains("echo line12", TextOf(code));
        Assert.Empty(Toggles(code));
        Assert.Single(RunButtons(document));

        // A press on the block copies it whole.
        Press(code);
        Assert.Equal(string.Join(Environment.NewLine, lines), Assert.Single(copied));

        // Six lines, one over the limit, show whole.
        var six = Assert.Single(MarkdownBlocks.Render("```bash\n" + string.Join("\n", lines.Take(6)) + "\n```").Blocks.OfType<Paragraph>());
        Assert.Contains("echo line6", TextOf(six));
        Assert.Empty(Toggles(six));
    });

    [Fact]
    public void A_bang_code_span_gets_the_button_and_other_code_does_not() => StaThread.Run(() =>
    {
        var (runner, _) = Runner();
        var document = MarkdownBlocks.Render("type `! git status` or see `MarkdownBlocks.cs`\n\n```json\n{ }\n```", note: _ => { }, run: runner);
        Assert.Single(RunButtons(document));
    });

    [Fact]
    public void Without_a_runner_no_text_gets_a_button() => StaThread.Run(() =>
        Assert.Empty(RunButtons(MarkdownBlocks.Render("! ls\n\n```bash\nls\n```\n\n`! ls`"))));

    [Fact]
    public void Inside_a_link_a_bang_span_gets_no_button() => StaThread.Run(() =>
    {
        var (runner, _) = Runner();
        Assert.Empty(RunButtons(MarkdownBlocks.Render("[`! ls`](https://example.com)", run: runner)));
    });
}
