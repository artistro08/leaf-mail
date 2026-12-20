using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices.WindowsRuntime;
using Mail.App.Core;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Mail.App.Views;

/// <summary>
/// Gives the photos of senders and accounts from the photo cache of the core, as images for the avatars.
/// </summary>
/// <remarks>
/// <para>
/// A row asks for its photo only when its container shows it, so a list of 1,000 rows asks for the rows on screen.
/// The class asks the core once for each address. The core replies with the cached file, or starts a lookup and sends
/// the event <c>photo</c> when it ends. The class then gives the image to each avatar that waits for it.
/// </para>
/// <para>
/// Bitmaps decode at a small size. An SVG (a BIMI logo) goes to <see cref="SvgImageSource"/>, which draws
/// it without a web view. All members run on the UI thread.
/// </para>
/// </remarks>
internal static partial class Photos
{
    // The decode size in logical pixels: a little more than the largest avatar of 32 px. The logical decode scales it
    // to the display, so a photo stays sharp at 200 %.
    private const int Size = 36;

    // A missing photo is asked again after 10 minutes. A lookup that does not end in 30 seconds frees its avatars,
    // and the next ask starts again.
    private static readonly TimeSpan RetryNone   = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WaitPending = TimeSpan.FromSeconds(30);

    // ponytail: the images stay for the life of the app. A 36 px image is a few KB; add a limit if memory matters.
    private static readonly Dictionary<(uint Account, string Email), (ImageSource? Image, DateTime At)> Loaded = [];
    private static readonly Dictionary<(uint Account, string Email), (List<Action<ImageSource?>> Callbacks, DateTime Since)> Waiting = [];
    private static readonly Dictionary<(uint Account, string Email), int> Deliveries = [];
    private static readonly Dictionary<(string Path, DateTime Changed), ImageSource> Files = [];
    private static bool s_listening;

    /// <summary>
    /// Gives the photo of an address. When the photo is not known yet, the method asks the core, and
    /// <paramref name="ready"/> gets the image later. <see cref="Release"/> drops the callback.
    /// </summary>
    /// <param name="account">The account that shows the address.</param>
    /// <param name="email">The address.</param>
    /// <param name="ready">Gets the image when it comes later, or null when the address has no photo.</param>
    /// <returns>The known image, or null when there is none or it is not known yet.</returns>
    public static ImageSource? Get(uint account, string email, Action<ImageSource?> ready)
    {
        (uint, string) key = (account, Key(email));
        DateTime now       = DateTime.UtcNow;
        if (Loaded.TryGetValue(key, out var loaded) && (loaded.Image is not null || now - loaded.At < RetryNone))
        {
            return loaded.Image;
        }

        if (Waiting.TryGetValue(key, out var waiting) && now - waiting.Since < WaitPending)
        {
            waiting.Callbacks.Add(ready);
            return loaded.Image;
        }

        Listen();
        Waiting[key] = ([ready], now);
        Request(key);
        return loaded.Image;
    }

    /// <summary>
    /// Drops a callback of <see cref="Get"/>, for an avatar that does not show any more.
    /// </summary>
    /// <param name="account">The account of the call.</param>
    /// <param name="email">The address of the call.</param>
    /// <param name="ready">The callback of the call.</param>
    public static void Release(uint account, string email, Action<ImageSource?> ready)
    {
        if (Waiting.TryGetValue((account, Key(email)), out var waiting))
        {
            _ = waiting.Callbacks.Remove(ready);
        }
    }

    private static string Key(string email) => email.Trim().ToLowerInvariant();

    /// <summary>
    /// Loads a cached photo file, such as the Google profile photo of an account.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The image, or null when the file cannot be read.</returns>
    public static async Task<ImageSource?> LoadAsync(string path)
    {
        DateTime changed;
        byte[] bytes;
        try
        {
            changed = File.GetLastWriteTimeUtc(path);
            if (Files.TryGetValue((path, changed), out ImageSource? known))
            {
                return known;
            }

            bytes = await File.ReadAllBytesAsync(path);
        }
        catch (IOException ex)
        {
            AppLog.Error(ex, handled: true);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            AppLog.Error(ex, handled: true);
            return null;
        }

        bool svgFile = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
        if (svgFile)
        {
            bytes = Encoding.UTF8.GetBytes(FitSvg(Encoding.UTF8.GetString(bytes)));
        }

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        ImageSource image;
        if (svgFile)
        {
            var svg = new SvgImageSource { RasterizePixelWidth = Size, RasterizePixelHeight = Size };
            if (await svg.SetSourceAsync(stream) != SvgImageSourceLoadStatus.Success)
            {
                return null;
            }

            image = svg;
        }
        else
        {
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = Size };
            try
            {
                await bitmap.SetSourceAsync(stream);
            }
            catch (Exception ex) when (ex is ArgumentException or COMException)
            {
                // A broken file shows the initials.
                AppLog.Error(ex, handled: true);
                return null;
            }

            image = bitmap;
        }

        // A file that was written again replaces its old image, so the old one does not stay for the life of the app.
        foreach ((string Path, DateTime Changed) old in Files.Keys.Where(key => key.Path == path).ToList())
        {
            _ = Files.Remove(old);
        }

        Files[(path, changed)] = image;
        return image;
    }

    /// <summary>
    /// Gives the brush that fills an avatar circle with a photo, centered: a square photo fills the circle, any other
    /// shape shows whole.
    /// </summary>
    /// <param name="image">The photo from <see cref="Get"/>.</param>
    /// <returns>The brush.</returns>
    public static ImageBrush Brush(ImageSource image) => new()
    {
        ImageSource = image,
        Stretch     = image is BitmapImage { PixelWidth: > 0 } bitmap && bitmap.PixelWidth != bitmap.PixelHeight ? Stretch.Uniform : Stretch.UniformToFill,
        AlignmentX  = AlignmentX.Center,
        AlignmentY  = AlignmentY.Center,
    };

    // Makes an SVG draw whole in the square raster of an avatar: an SVG with a width and a height but no
    // viewBox draws at its own size, so a 36 px raster showed only its top-left corner. The viewBox comes from that
    // size, and the size becomes the raster, so the art scales and centers (preserveAspectRatio meet).
    internal static string FitSvg(string svg)
    {
        Match tag = SvgTag().Match(svg);
        if (!tag.Success)
        {
            return svg;
        }

        string attributes = tag.Groups[1].Value;
        static double? Number(Match m) =>
            m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : null;

        string fitted = SvgSize().Replace(attributes, "");
        if (!SvgViewBox().IsMatch(attributes))
        {
            if (Number(SvgWidth().Match(attributes)) is not double width || Number(SvgHeight().Match(attributes)) is not double height)
            {
                return svg;
            }

            fitted += string.Create(CultureInfo.InvariantCulture, $" viewBox=\"0 0 {width} {height}\"");
        }

        fitted += string.Create(CultureInfo.InvariantCulture, $" width=\"{Size}\" height=\"{Size}\"");
        return string.Concat(svg.AsSpan(0, tag.Groups[1].Index), fitted, svg.AsSpan(tag.Groups[1].Index + tag.Groups[1].Length));
    }

    [GeneratedRegex(@"<svg\b([^>]*?)/?>", RegexOptions.IgnoreCase)]
    private static partial Regex SvgTag();

    [GeneratedRegex(@"(?<![\w-])(?:width|height)\s*=\s*(?:""[^""]*""|'[^']*')", RegexOptions.IgnoreCase)]
    private static partial Regex SvgSize();

    [GeneratedRegex(@"(?<![\w-])viewBox\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex SvgViewBox();

    [GeneratedRegex(@"(?<![\w-])width\s*=\s*[""']\s*([0-9.]+)\s*(?:px)?\s*[""']", RegexOptions.IgnoreCase)]
    private static partial Regex SvgWidth();

    [GeneratedRegex(@"(?<![\w-])height\s*=\s*[""']\s*([0-9.]+)\s*(?:px)?\s*[""']", RegexOptions.IgnoreCase)]
    private static partial Regex SvgHeight();

    // A UI entry point is async void. A failed call shows the initials.
    private static async void Request((uint Account, string Email) key)
    {
        int asked = Deliveries.GetValueOrDefault(key);
        PhotoReply? reply;
        try
        {
            reply = await CoreClient.CallAsync<PhotoReply>(new PhotoRequest(key.Account, key.Email));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            reply = null;
        }

        // A pending lookup ends with the event. An old photo shows until then. A fast lookup can end before the reply.
        if (reply is { Pending: true, Path: null } || !Waiting.ContainsKey(key))
        {
            return;
        }

        await DeliverAsync(key, reply?.Path, reply?.Pending == true ? asked : null);
    }

    private static void Listen()
    {
        if (s_listening)
        {
            return;
        }

        s_listening              = true;
        CoreClient.EventRaised += async coreEvent =>
        {
            if (coreEvent is { Event: "photo", Account: uint account, Email: { } email })
            {
                await DeliverAsync((account, email), coreEvent.Path, pendingSince: null);
            }
        };
    }

    // Loads the file and gives it to the avatars that wait. A final delivery (the event, or a reply that is not
    // pending) gets a new number, and a load that ends after a newer final delivery started is dropped. The stale
    // photo of a pending reply (pendingSince: the number when the request started) keeps the avatars waiting for the
    // event. It is dropped when a final delivery started since the request, so it never takes the place of the
    // photo of the event.
    private static async Task DeliverAsync((uint Account, string Email) key, string? path, int? pendingSince)
    {
        key          = (key.Account, Key(key.Email));
        bool done    = pendingSince is null;
        int delivery = pendingSince ?? (Deliveries[key] = Deliveries.GetValueOrDefault(key) + 1);
        if (Deliveries.GetValueOrDefault(key) != delivery)
        {
            return;
        }

        ImageSource? image = path is null ? null : await LoadAsync(path);
        if (Deliveries.GetValueOrDefault(key) != delivery)
        {
            return;
        }

        Loaded[key] = (image, DateTime.UtcNow);
        if (!Waiting.TryGetValue(key, out var waiting))
        {
            return;
        }

        if (done)
        {
            _ = Waiting.Remove(key);
        }

        foreach (Action<ImageSource?> callback in waiting.Callbacks.ToList())
        {
            callback(image);
        }
    }
}
