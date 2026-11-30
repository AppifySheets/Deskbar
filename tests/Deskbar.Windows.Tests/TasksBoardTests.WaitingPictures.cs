using System.IO;
using System.Windows;
using System.Windows.Controls;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// A PICTURE WAITING UNDER A BOX OPENS LARGE ON A CLICK (Deskbar task f8325b75, Petre: "if I click on it nothing happens, it
// should be like in VS Code, you can click on the attached screenshot and see what's in there"). The windows hand the
// picture's bytes to OpenPendingImage (a recording seam here, never a real lightbox), a picture already saved as a file
// to OpenImage by its path. The x stays its own button and only removes.
public partial class TasksBoardTests
{
    static IEnumerable<Button> WaitingPictures(object scope) =>
        Inside(scope).OfType<Button>().Where(b => Equals(b.Tag, TaskImageRow.WaitingTag));

    // A paste of a picture of this width: pictures of different widths are different bytes, so a test can tell which was opened.
    static DataObject BitmapOfWidth(int width) => new(DataFormats.Bitmap, Picture(width));

    // The lightbox can be built from bytes alone: the picture at its own size, and no "Open in viewer" button, since there is
    // no file to hand over. Bytes that are not a picture build nothing and throw nothing.
    [Fact]
    public void The_lightbox_builds_from_bytes_without_an_open_in_viewer_button() => StaThread.Run(() =>
    {
        var picture = TaskImageFiles.FromBitmap(Picture(300, 200)).Value;

        var window = PictureViewer.Build(picture.Bytes);
        Assert.NotNull(window);
        var image = Inside(window!).OfType<Image>().Single(i => Equals(i.Tag, PictureViewer.ImageTag));
        var source = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(image.Source);
        Assert.Equal((300, 200), (source.PixelWidth, source.PixelHeight));
        Assert.Empty(Inside(window!).OfType<Button>());
        window!.Close();

        Assert.Null(PictureViewer.Build([1, 2, 3, 4]));
        Assert.Null(PictureViewer.Build([]));
    });

    // The add box in the panel: a click on the thumbnail opens that picture and leaves the box as it was; the x still only removes.
    [Fact]
    public void A_click_on_a_picture_waiting_in_the_add_box_opens_it() => StaThread.Run(() =>
    {
        var opened = new List<byte[]>();
        using var t = Build(openPendingImage: opened.Add);
        t.Controller.Show();
        Click(ButtonNamed(t.Window, "Add"));
        t.Window.PasteIntoAdd(BitmapOfWidth(40));
        t.Window.PasteIntoAdd(BitmapOfWidth(50));

        var second = WaitingPictures(t.Window).ElementAt(1);
        Assert.Equal("Enlarge picture", System.Windows.Automation.AutomationProperties.GetName(second));
        Assert.Equal("Click to enlarge", second.ToolTip);
        Assert.False(second.Focusable);
        Click(second);

        Assert.Equal([t.Window.AddBoxImages[1].Bytes], opened);
        Assert.Equal(2, t.Window.AddBoxImages.Count);

        Click(RemoveButtons(t.Window).First());

        Assert.Single(t.Window.AddBoxImages);
        Assert.Single(opened);
    });

    // A comment box, the same; a comment draft's text and pictures are still there afterwards.
    [Fact]
    public void A_click_on_a_picture_waiting_in_a_comment_box_opens_it() => StaThread.Run(() =>
    {
        var opened = new List<byte[]>();
        using var t = Build(openPendingImage: opened.Add);
        var id = t.Tasks.AddNote("Draft", t.Gepha).Value.Id;
        t.Controller.Show();
        t.Controller.ToggleThread(id);
        t.Window.CommentBoxOf(id)!.Text = "half a thought";
        t.Window.PasteImages(id, BitmapOfWidth(40));
        t.Window.PasteImages(id, BitmapOfWidth(50));

        Click(WaitingPictures(t.Window).First());

        Assert.Equal([t.Window.PendingImages(id)[0].Bytes], opened);
        Assert.Equal(2, t.Window.PendingImages(id).Count);
        Assert.Equal("half a thought", t.Window.CommentBoxOf(id)!.Text);

        Click(RemoveButtons(t.Window).Last());

        Assert.Single(t.Window.PendingImages(id));
        Assert.Single(opened);
    });

    // The box in a thread that adds a subtask, the same.
    [Fact]
    public void A_click_on_a_picture_waiting_in_the_subtask_box_opens_it() => StaThread.Run(() =>
    {
        var opened = new List<byte[]>();
        using var t = Build(openPendingImage: opened.Add);
        var parent = t.Tasks.AddNote("Ship the release", t.Gepha).Value;
        t.Controller.Show();
        t.Window.BeginSubtaskAdd(parent.Id);
        t.Window.PasteIntoSubtaskBox(BitmapOfWidth(40));

        Click(WaitingPictures(t.Window).Single());

        Assert.Equal([t.Window.SubtaskBoxImages[0].Bytes], opened);
        Assert.Single(t.Window.SubtaskBoxImages);
    });

    // The description editor: a KEPT picture is a file, so a click opens it by its path; a new one has only bytes. Neither
    // closes the editor or drops anything it holds, and the x on a kept picture removes without opening.
    [Fact]
    public void A_click_on_a_picture_in_the_description_editor_opens_it_and_keeps_the_editor() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        var openedPaths = new List<string>();
        var openedBytes = new List<byte[]>();
        try
        {
            using var t = Build(stateDir: root, openImage: openedPaths.Add, openPendingImage: openedBytes.Add);
            var id = t.Tasks.AddNote("Brief", t.Gepha).Value.Id;
            var kept = Pictured(root, id);
            t.Tasks.Describe(id, TaskImages.Join("The plan", [kept]));
            t.Controller.Show();
            t.Window.BeginRename(id);
            t.Window.PasteIntoDescription(BitmapOfWidth(50));
            Assert.Equal(2, WaitingPictures(t.Window).Count());

            Click(WaitingPictures(t.Window).First());
            Assert.Equal([TaskImages.Resolve(kept, root).Value], openedPaths);
            Assert.Empty(openedBytes);

            Click(WaitingPictures(t.Window).Last());
            Assert.Single(openedBytes);
            Assert.NotNull(t.Window.DescriptionEditor);
            Assert.Equal("The plan", t.Window.DescriptionEditor!.Text);

            Click(RemoveButtons(t.Window).First());
            Assert.Single(WaitingPictures(t.Window));
            Assert.Single(openedPaths);
            Assert.Single(openedBytes);

            t.Window.SaveEditor();
            var parts = TaskImages.Split(t.Tasks.Board.Tasks.Single(x => x.Id == id).Description);
            Assert.Equal("The plan", parts.Text);
            Assert.Single(parts.Images);
        }
        finally { Directory.Delete(root, true); }
    });

    // A kept picture whose file is gone has no thumbnail, so there is nothing to click: a dim box with its x only.
    [Fact]
    public void A_kept_picture_whose_file_is_gone_has_no_click_target() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            var id = t.Tasks.AddNote("Brief", t.Gepha).Value.Id;
            t.Tasks.Describe(id, TaskImages.Join("The plan", [TaskImages.RelativeFor(id, Start, 0, jpeg: false)]));
            t.Controller.Show();
            t.Window.BeginRename(id);

            Assert.Empty(WaitingPictures(t.Window));
            Assert.Single(RemoveButtons(t.Window));
        }
        finally { Directory.Delete(root, true); }
    });
}
