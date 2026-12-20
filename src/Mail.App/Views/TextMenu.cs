using System.Runtime.InteropServices.WindowsRuntime;
using Mail.App.Windowing;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// The menu of a message body: Copy image and Save image over an image, Open link and Copy link over a link, then Copy
/// and Select all. It also copies text.
/// </summary>
internal static class TextMenu
{
    /// <summary>
    /// Shows the menu at a point of the body.
    /// </summary>
    /// <param name="target">The body element.</param>
    /// <param name="at">The point in the coordinates of <paramref name="target"/>.</param>
    /// <param name="link">The web or mail link at the point, or null.</param>
    /// <param name="canCopy">True when text is selected. Else Copy shows disabled.</param>
    /// <param name="copy">Copies the selected text.</param>
    /// <param name="selectAll">Selects all the text of the message.</param>
    /// <param name="image">The PNG of the image at the point, or null.</param>
    public static void Show(UIElement target, Point at, Uri? link, bool canCopy, Action copy, Action selectAll, byte[]? image = null)
    {
        var menu = new MenuFlyout();
        if (image is not null)
        {
            menu.Items.Add(MailListView.MenuItem("MenuCopyImage", "Copy image", "\uE8C8", () => _ = CopyImageAsync(image)));
            menu.Items.Add(MailListView.MenuItem("MenuSaveImage", "Save image…", "\uE74E", () => _ = SaveImageAsync(target, image)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (link is not null)
        {
            menu.Items.Add(MailListView.MenuItem("MenuOpenLink", "Open link", "\uE8A7", () => _ = MailCanvas.OpenLinkAsync(link)));
            menu.Items.Add(MailListView.MenuItem("MenuCopyLink", "Copy link", "\uE71B", () => Copy(link.OriginalString)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        MenuFlyoutItem copyItem = MailListView.MenuItem("MenuCopy", "Copy", "\uE8C8", copy, "Ctrl+C");
        copyItem.IsEnabled      = canCopy;
        menu.Items.Add(copyItem);
        menu.Items.Add(MailListView.MenuItem("MenuSelectAll", "Select all", "\uE8B3", selectAll, "Ctrl+A"));
        menu.ShowAt(target, at);
    }

    /// <summary>
    /// Puts an image on the clipboard as a bitmap. A test run writes its PNG to <c>copied-image.png</c> in
    /// its data folder and does not touch the clipboard.
    /// </summary>
    /// <param name="png">The image as PNG.</param>
    /// <returns>A task that completes when the clipboard has the image.</returns>
    public static async Task CopyImageAsync(byte[] png)
    {
        if (TestHooks.DataDir is { } dataDir)
        {
            await File.WriteAllBytesAsync(Path.Combine(dataDir, "copied-image.png"), png);
            return;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));

            // The PNG format too, so apps that read it keep the transparency that the bitmap format loses.
            using var data = new InMemoryRandomAccessStream();
            await data.WriteAsync(png.AsBuffer());
            data.Seek(0);
            package.SetData("PNG", data);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            // Another app can hold the clipboard. The copy then does nothing.
            AppLog.Error(ex, handled: true);
        }
    }

    /// <summary>
    /// Asks where to save an image as a PNG file, then writes it. The file type list is a named List, as
    /// in the attachment Save, because Native AOT makes WinRT wrappers only for the conversions that it can see. A test
    /// run writes the PNG to <c>saved-image.png</c> in its data folder and shows no dialog.
    /// </summary>
    /// <param name="target">An element of the window that owns the dialog.</param>
    /// <param name="png">The image as PNG.</param>
    /// <returns>A task that completes when the file is written or the dialog closed.</returns>
    public static async Task SaveImageAsync(UIElement target, byte[] png)
    {
        if (TestHooks.DataDir is { } dataDir)
        {
            await File.WriteAllBytesAsync(Path.Combine(dataDir, "saved-image.png"), png);
            return;
        }

        nint owner = XamlWindow.HwndFor(target.XamlRoot);
        if (owner == 0)
        {
            return;
        }

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedFileName      = "image",
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            var choices = new List<string> { ".png" };
            picker.FileTypeChoices.Add("File", choices);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            if (await picker.PickSaveFileAsync() is { } file)
            {
                await FileIO.WriteBytesAsync(file, png);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failed dialog or write saves nothing, as a canceled one.
            AppLog.Error(ex, handled: true);
        }
    }

    /// <summary>
    /// Puts plain text on the clipboard, in the clipboard history like any copy. A test run writes it to
    /// <c>copied-text.txt</c> in its data folder and does not touch the clipboard. Empty text copies nothing.
    /// </summary>
    /// <param name="text">The text.</param>
    public static void Copy(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (TestHooks.DataDir is not null)
        {
            TestHooks.Record("copied-text.txt", text, append: false);
            return;
        }

        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            // Another app can hold the clipboard. The copy then does nothing.
            AppLog.Error(ex, handled: true);
        }
    }
}
