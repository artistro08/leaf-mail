using System.Runtime.InteropServices.WindowsRuntime;
using Mail.App.Background;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Mail.App.Views;

/// <summary>
/// Gives the Windows file icon of a file name, by its extension, for the attachment chips.
/// </summary>
/// <remarks>
/// SHGetFileInfoW with SHGFI_USEFILEATTRIBUTES asks the shell for the icon of the extension without touching a file.
/// DrawIconEx draws it at the asked size into a 32-bpp DIB section, whose premultiplied BGRA pixels fill a
/// <see cref="WriteableBitmap"/>, as <see cref="MailCanvas"/> fills its tiles. Every handle is freed. The icons are
/// cached by extension and pixel size. UI thread only.
/// </remarks>
internal static unsafe class FileIcons
{
    private static readonly Dictionary<(string Extension, int Pixels), ImageSource?> Cache = [];

    /// <summary>
    /// Gives the icon of a file name.
    /// </summary>
    /// <param name="fileName">The file name, such as <c>report.pdf</c>.</param>
    /// <param name="sizeEpx">The size of the icon in effective pixels.</param>
    /// <param name="scale">The display scale, so the icon is sharp.</param>
    /// <returns>The icon, or null when the name has no extension or the shell gives none.</returns>
    public static ImageSource? For(string fileName, int sizeEpx, double scale)
    {
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension.Length < 2)
        {
            return null;
        }

        int pixels = Math.Max(1, (int)Math.Round(sizeEpx * scale));
        if (Cache.TryGetValue((extension, pixels), out ImageSource? known))
        {
            return known;
        }

        ImageSource? icon          = Load(extension, pixels);
        Cache[(extension, pixels)] = icon;
        return icon;
    }

    // Draws the shell icon of an extension into a bitmap of pixels × pixels, or null when the shell gives none.
    private static WriteableBitmap? Load(string extension, int pixels)
    {
        BackgroundInterop.SHFILEINFOW info = default;
        // ponytail: the large shell icon is 32 px, so DrawIconEx scales it up above 160 % (a 20 epx chip). Use
        // SHGetImageList(SHIL_EXTRALARGE) if that blur shows.
        uint flags = BackgroundInterop.SHGFI_ICON | BackgroundInterop.SHGFI_LARGEICON | BackgroundInterop.SHGFI_USEFILEATTRIBUTES;
        if (BackgroundInterop.SHGetFileInfoW(extension, BackgroundInterop.FILE_ATTRIBUTE_NORMAL, &info, (uint)sizeof(BackgroundInterop.SHFILEINFOW), flags) == 0
            || info.HIcon == 0)
        {
            return null;
        }

        nint dc      = BackgroundInterop.CreateCompatibleDC(0);
        nint section = 0;
        try
        {
            // A negative height makes the DIB top-down, as WriteableBitmap is.
            var header = new BackgroundInterop.BITMAPINFOHEADER
            {
                Size     = (uint)sizeof(BackgroundInterop.BITMAPINFOHEADER),
                Width    = pixels,
                Height   = -pixels,
                Planes   = 1,
                BitCount = 32,
            };
            void* bits = null;
            if (dc != 0)
            {
                section = BackgroundInterop.CreateDIBSection(dc, &header, 0, &bits, 0, 0);
            }

            if (section == 0 || bits is null)
            {
                return null;
            }

            nint old  = BackgroundInterop.SelectObject(dc, section);
            bool done = BackgroundInterop.DrawIconEx(dc, 0, 0, info.HIcon, pixels, pixels, 0, 0, BackgroundInterop.DI_NORMAL);
            _         = BackgroundInterop.SelectObject(dc, old);
            if (!done)
            {
                return null;
            }

            // ponytail: an old icon with no alpha channel draws transparent; shell icons of today all have alpha.
            byte[] data = new Span<byte>(bits, pixels * pixels * 4).ToArray();
            var bitmap  = new WriteableBitmap(pixels, pixels);
            data.CopyTo(0, bitmap.PixelBuffer, 0, data.Length);
            bitmap.Invalidate();
            return bitmap;
        }
        finally
        {
            if (section != 0)
            {
                _ = BackgroundInterop.DeleteObject(section);
            }

            if (dc != 0)
            {
                _ = BackgroundInterop.DeleteDC(dc);
            }

            _ = BackgroundInterop.DestroyIcon(info.HIcon);
        }
    }
}
