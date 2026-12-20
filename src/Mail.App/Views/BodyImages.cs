using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.UI.Text;

namespace Mail.App.Views;

/// <summary>
/// Pictures in the compose body: the images of a signature, and of a reopened draft. They show
/// in the editor as pictures, and go out with their original source, a web address or a <c>data:</c> URL, so the
/// sent mail has the same images as the stored signature.
/// </summary>
/// <remarks>
/// <para>
/// A picture of the editor keeps no address, so each one carries a key: its kerning threshold is
/// <see cref="KeyBase"/> plus the number of its source here. Kerning only applies to text of at least that many
/// points, so the key changes nothing on screen, also for text typed after the picture, which takes its format. A
/// picture with no key (pasted in) is left out of the mail, as before.
/// </para>
/// <para>
/// The pictures load once per run of the app. Until a picture is in, a clear picture of its size holds its place.
/// A test run loads pictures only from 127.0.0.1 and localhost, the fake server of the UI tests.
/// </para>
/// </remarks>
internal static class BodyImages
{
    // ponytail: the kerning threshold carries the key, as the editor keeps no data on a picture. Replace it if the
    // editor ever gets a tag for an object. The editor keeps kerning in twips in 16 bits (at most 3276.75 points),
    // and its largest font is 1638 points, so keys from 1700 never kern and leave room for about 1500 pictures. The RTF
    // of the editor drops the pictures, so a pop out, Undo of a send and a hidden signature move the body as HTML.
    private const float KeyBase = 1700;
    private const int MaxKeys   = 1500;

    // The largest picture that loads, and the widest one that shows.
    private const int MaxBytes = 5 * 1024 * 1024;
    private const int MaxWidth = 600;

    // The most pixels a picture may decode to, so a small file cannot make a huge bitmap.
    private const long MaxPixels = 16_000_000;

    // A clear PNG of one pixel, to hold the place of a picture that is not in yet.
    private static readonly byte[] Clear = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    // The sources by key, and the keys by source.
    private static readonly List<RichBody.HtmlImage> Sources = [];
    private static readonly Dictionary<RichBody.HtmlImage, int> Keys = [];

    // The loaded pictures by address, with their size in pixels.
    private static readonly ConcurrentDictionary<string, (byte[] Bytes, int Width, int Height)> Loaded = new(StringComparer.Ordinal);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxBytes };

    /// <summary>
    /// Puts a picture in place of the one character at <paramref name="at"/>, with its key.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="at">The position of the character that holds the place of the picture.</param>
    /// <param name="image">The picture.</param>
    internal static void Put(ITextDocument document, int at, RichBody.HtmlImage image)
    {
        image = image with { At = 0 };
        if (!Keys.TryGetValue(image, out int key))
        {
            if (Sources.Count >= MaxKeys)
            {
                return;
            }

            key         = Sources.Count;
            Keys[image] = key;
            Sources.Add(image);
        }

        (byte[] bytes, int width, int height) = Picture(image);
        ITextRange range = document.GetRange(at, at + 1);
        range.SetText(TextSetOptions.None, "");
        using (var memory = new MemoryStream(bytes, writable: false))
        {
            range.InsertImage(width, height, height, VerticalCharacterAlignment.Baseline, image.Alt, memory.AsRandomAccessStream());
        }

        ITextRange picture          = document.GetRange(at, at + 1);
        ITextCharacterFormat format = picture.CharacterFormat;
        format.Kerning              = KeyBase + key;
        picture.CharacterFormat     = format;
        if (MathF.Abs(picture.CharacterFormat.Kerning - (KeyBase + key)) > 0.25f)
        {
            AppLog.Note("A body picture did not keep its key.");
        }
    }

    /// <summary>
    /// Gives the HTML of a picture of the editor by the kerning of its character, or an empty string for a picture
    /// with no key.
    /// </summary>
    /// <param name="kerning">The kerning threshold of the character.</param>
    /// <returns>The <c>img</c> tag.</returns>
    internal static string Html(float kerning)
    {
        int key = (int)MathF.Round(kerning - KeyBase);
        if (kerning < KeyBase - 0.5f || key < 0 || key >= Sources.Count)
        {
            return "";
        }

        RichBody.HtmlImage image = Sources[key];
        string size     = (image.Width > 0 ? $" width=\"{image.Width}\"" : "") + (image.Height > 0 ? $" height=\"{image.Height}\"" : "");
        return string.Create(CultureInfo.InvariantCulture,
            $"<img src=\"{WebUtility.HtmlEncode(image.Src)}\" alt=\"{WebUtility.HtmlEncode(image.Alt)}\"{size}>");
    }

    /// <summary>
    /// Loads the pictures of some HTML that are not in yet.
    /// </summary>
    /// <param name="htmls">The HTML.</param>
    /// <returns>True when a picture came in.</returns>
    internal static async Task<bool> LoadAsync(IEnumerable<string> htmls)
    {
        bool any = false;
        foreach (string src in htmls.SelectMany(html => RichBody.ParseHtml(html).Images).Select(image => image.Src).Distinct().ToList())
        {
            if (Loaded.ContainsKey(src) || await FetchAsync(src) is not { } bytes)
            {
                continue;
            }

            try
            {
                using var memory      = new MemoryStream(bytes, writable: false);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(memory.AsRandomAccessStream());
                if ((long)decoder.PixelWidth * decoder.PixelHeight > MaxPixels)
                {
                    continue;
                }

                Loaded[src]           = (bytes, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
                any                   = true;
            }
            catch (COMException ex)
            {
                AppLog.Error(ex, handled: true);
            }
        }

        return any;
    }

    // The bytes of a picture: a data: URL, or a web address. A test run loads only from the fake server.
    private static async Task<byte[]?> FetchAsync(string src)
    {
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = src.IndexOf(',', StringComparison.Ordinal);
            try
            {
                bool base64 = comma > 0 && src[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
                return base64 && src.Length - comma <= MaxBytes / 3 * 4 + 4 ? Convert.FromBase64String(src[(comma + 1)..]) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        if (!Uri.TryCreate(src, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        if (TestHooks.DataDir is not null && !uri.IsLoopback)
        {
            return null;
        }

        try
        {
            return await Http.GetByteArrayAsync(uri);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            AppLog.Note($"A body picture did not load: {ex.GetType().Name}.");
            return null;
        }
    }

    // The bytes and the size of a picture: the loaded one, else a clear one. The size of the HTML comes first, else
    // the size of the picture, at most MaxWidth wide.
    private static (byte[] Bytes, int Width, int Height) Picture(RichBody.HtmlImage image)
    {
        (byte[] bytes, int width, int height) = Loaded.TryGetValue(image.Src, out var loaded) ? loaded : (Clear, 1, 1);
        if (image.Width > 0 && image.Height > 0)
        {
            (width, height) = (image.Width, image.Height);
        }
        else if (image.Width > 0)
        {
            (width, height) = (image.Width, Math.Max(1, height * image.Width / Math.Max(1, width)));
        }
        else if (image.Height > 0)
        {
            (width, height) = (Math.Max(1, width * image.Height / Math.Max(1, height)), image.Height);
        }

        if (width > MaxWidth)
        {
            (width, height) = (MaxWidth, Math.Max(1, height * MaxWidth / width));
        }

        return (bytes, width, height);
    }
}
