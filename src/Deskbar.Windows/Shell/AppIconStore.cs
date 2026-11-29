using CSharpFunctionalExtensions;

namespace Deskbar.Windows.Shell;

// The pictures App bookmark chips learnt from their apps' own windows, one PNG per app id, kept beside the favicons
// in %APPDATA%\Deskbar\bookmark-icons (the caller passes the folder, built from AppPaths.NewStateDir so
// DESKBAR_APPDATA is honoured).
//
// WHY A CHIP LEARNS FROM A WINDOW. The shell gives an app's icon from its package logo, and a packaged app is free to
// draw its window with a different one. WhatsApp's package carries only the green tile (every AppList size, plated
// and unplated alike), while its window sets Assets\logo.ico, the green outline on a clear background. So the chip
// showed the tile, the window that replaced it on the row showed the outline (task 99f335a6: "whatsapp icon changes
// radically for the bookmark"). The bar draws a window by its own icon, so the chip borrows that one once it has seen
// it, and this store keeps it across restarts, so the chip does not fall back to the tile after every update.
//
// No network and nothing about the user: only pixels Windows already drew on this machine.
public sealed class AppIconStore(string folder)
{
    // "app_" keeps these apart from the favicons, whose names start with the scheme. An app id is a package family
    // name plus "!" and the application id (5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App) or a browser's web app id;
    // anything a file name cannot hold becomes "_".
    string PathOf(string appId) =>
        Path.Combine(folder, "app_" + string.Concat(appId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".png");

    public Maybe<byte[]> Cached(string appId)
    {
        try
        {
            var path = PathOf(appId);
            return File.Exists(path) ? File.ReadAllBytes(path) : Maybe<byte[]>.None;
        }
        catch
        {
            return Maybe<byte[]>.None;
        }
    }

    // Through a temp file and a rename, as FaviconStore.Save, so a crash mid-write never leaves half a picture.
    public Result Save(string appId, byte[] png) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(folder);
            var path = PathOf(appId);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temp, png);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }, e => $"Could not store the app icon: {e.Message}");
}
