using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Windows.UI;
using Windows.UI.Text;

namespace Mail.App.Views;

/// <summary>
/// The rich editor of the compose body: the formatting commands of the format bar, and the HTML and the
/// plain text of the editor for the send and the save.
/// </summary>
/// <remarks>
/// <para>
/// The editor is a <c>RichEditBox</c>, the rich text control of Windows. Its document has no HTML, so
/// <see cref="ToHtml"/> walks it: each paragraph becomes a <c>div</c>, a list item or a line of a quote, and each run of
/// one character format becomes text in <c>b</c>, <c>i</c>, <c>u</c>, <c>s</c>, a colored <c>span</c> and a link. The
/// core puts the HTML through the signature allowlist, so only those tags reach the mail.
/// </para>
/// <para>
/// A quote is a paragraph with a left indent of <see cref="QuoteIndent"/> and no list. A text color is one of the
/// colors of the Text color menu, so text in the theme color, light or dark, has no color in the mail. The pictures
/// of a signature or a draft go out as <c>img</c> with their source (see <see cref="BodyImages"/>). Pictures that
/// were pasted in are left out.
/// </para>
/// </remarks>
internal static class RichBody
{
    /// <summary>
    /// The left indent of a quote paragraph, in points.
    /// </summary>
    internal const float QuoteIndent = 24;

    // A list item hangs its marker in one step; each level goes one step further in. Levels count from 0.
    private const float ListStep = 18;
    private const int MaxLevel   = 8;

    /// <summary>
    /// Gives the plain text of a part of the document, as the text part of the mail shows it: a list item starts with
    /// "- " or its number, two spaces in for each level, a quote line with "&gt; ", and a link is followed by its address in angle brackets when the
    /// text differs from it. Paragraphs end with <c>\r</c>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="end">The end position of the part, from the start of the document.</param>
    /// <param name="from">The start position of the part, at the start of a paragraph.</param>
    /// <returns>The text.</returns>
    internal static string Text(ITextDocument document, int end, int from = 0)
    {
        var text    = new StringBuilder();
        var numbers = new int[MaxLevel + 1];
        foreach ((int start, int stop, string? kind, bool quoted, int level) in Paragraphs(document, end, from))
        {
            // A number counts on at its level; the levels under it, and a level that is no numbered list, start over.
            for (int i = kind is null ? 0 : level + 1; i <= MaxLevel; i++)
            {
                numbers[i] = 0;
            }

            numbers[level] = kind == "ol" ? numbers[level] + 1 : 0;
            _ = text.Append(' ', kind is null ? 0 : level * 2);
            text.Append(kind switch
            {
                "ul"            => "- ",
                "ol"            => numbers[level].ToString(CultureInfo.InvariantCulture) + ". ",
                _ when quoted   => "> ",
                _               => "",
            });
            foreach ((string run, ITextRange range) in Runs(document, start, stop))
            {
                // A line break inside a paragraph (Shift+Enter) is a vertical tab in the document.
                text.Append(run.Replace('\v', '\r').Replace("\uFFFC", "", StringComparison.Ordinal));
                if (LinkOf(range) is { } href && href != run && href != "mailto:" + run)
                {
                    text.Append(CultureInfo.InvariantCulture, $" <{href}>");
                }
            }

            text.Append('\r');
        }

        return text.ToString().TrimEnd('\r');
    }

    /// <summary>
    /// Gives the HTML of a part of the document, from <paramref name="from"/> to <paramref name="end"/>. Compose also
    /// compares the HTML of the signature block with the one it put there, to see edits of format only.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="end">The end position of the part.</param>
    /// <param name="from">The start position of the part, at the start of a paragraph.</param>
    /// <returns>The HTML.</returns>
    /// <remarks>
    /// A quote and a list never overlap: a list paragraph is not a quote. So a quote closes before a list opens, and a
    /// list closes before a quote opens, and the tags always nest. A list item one level in opens a list inside the
    /// list, as Gmail writes it: <c>&lt;ul&gt;&lt;li&gt;a&lt;/li&gt;&lt;ul&gt;&lt;li&gt;b&lt;/li&gt;&lt;/ul&gt;&lt;/ul&gt;</c>.
    /// </remarks>
    internal static string ToHtml(ITextDocument document, int end, int from = 0)
    {
        var html   = new StringBuilder();
        var lists  = new Stack<string>();
        bool quote = false;
        foreach ((int start, int stop, string? kind, bool quoted, int level) in Paragraphs(document, end, from))
        {
            // Close what ends here first, the inner one before the outer one: the lists deeper than this paragraph,
            // and a list of the other kind at its level. Then open what starts here.
            int depth = kind is null ? 0 : level + 1;
            while (lists.Count > depth || (depth > 0 && lists.Count == depth && lists.Peek() != kind))
            {
                html.Append(CultureInfo.InvariantCulture, $"</{lists.Pop()}>");
            }

            if (quoted != quote && quote)
            {
                html.Append("</blockquote>");
            }

            if (quoted != quote && quoted)
            {
                html.Append("<blockquote style=\"margin:0 0 0 0.8ex;border-left:1px solid #ccc;padding-left:1ex\">");
            }

            while (kind is not null && lists.Count < depth)
            {
                html.Append(CultureInfo.InvariantCulture, $"<{kind}>");
                lists.Push(kind);
            }

            quote = quoted;
            var runs = new StringBuilder();
            foreach ((string run, ITextRange range) in Runs(document, start, stop))
            {
                runs.Append(RunHtml(run, range));
            }

            string tag = kind is null ? "div" : "li";
            html.Append(CultureInfo.InvariantCulture, $"<{tag}>{(runs.Length > 0 ? runs : "<br>")}</{tag}>");
        }

        while (lists.Count > 0)
        {
            html.Append(CultureInfo.InvariantCulture, $"</{lists.Pop()}>");
        }

        html.Append(quote ? "</blockquote>" : "");
        return html.ToString();
    }

    // The paragraphs of the document from `from` up to `end`: their range, their list ("ul", "ol" or null), whether
    // they are a quote, and their list level.
    private static IEnumerable<(int Start, int Stop, string? Kind, bool Quoted, int Level)> Paragraphs(ITextDocument document, int end, int from = 0)
    {
        int pos = from;
        while (pos < end)
        {
            ITextRange paragraph = document.GetRange(pos, pos);
            _ = paragraph.Expand(TextRangeUnit.Paragraph);
            int stop = Math.Min(paragraph.EndPosition, end);
            if (stop <= pos)
            {
                yield break;
            }

            ITextParagraphFormat format = paragraph.ParagraphFormat;
            string? kind = format.ListType switch
            {
                MarkerType.None or MarkerType.Undefined => null,
                MarkerType.Bullet                       => "ul",
                _                                       => "ol",
            };
            yield return (pos, stop, kind, kind is null && format.LeftIndent >= QuoteIndent - 0.5f, kind is null ? 0 : Level(format));
            pos = stop;
        }
    }

    // The runs of one character format in a paragraph, without its paragraph mark, with their range. A picture is the
    // character U+FFFC.
    private static IEnumerable<(string Text, ITextRange Range)> Runs(ITextDocument document, int start, int stop)
    {
        int pos = start;
        while (pos < stop)
        {
            ITextRange run = document.GetRange(pos, pos);
            _ = run.Expand(TextRangeUnit.CharacterFormat);
            int end = Math.Clamp(run.EndPosition, pos + 1, stop);
            run.SetRange(pos, end);
            pos = end;

            run.GetText(TextGetOptions.NoHidden, out string text);
            text = Pictures(run, text).Replace("\r", "", StringComparison.Ordinal);
            if (text.Length > 0)
            {
                yield return (text, run);
            }
        }
    }

    // The text of a run with its pictures as U+FFFC. Without hidden text the editor gives a picture as a space; the
    // whole text marks it. A run with hidden text (the address of a link) has no place to match, and keeps its spaces.
    private static string Pictures(ITextRange run, string shown)
    {
        run.GetText(TextGetOptions.None, out string whole);
        if (whole.Length != shown.Length || !whole.Contains('\uFFFC'))
        {
            return shown;
        }

        char[] text = shown.ToCharArray();
        for (int i = 0; i < text.Length; i++)
        {
            text[i] = whole[i] == '\uFFFC' ? '\uFFFC' : text[i];
        }

        return new string(text);
    }

    // One run as HTML: its text in the tags of its format, and its link.
    private static string RunHtml(string text, ITextRange run)
    {
        ITextCharacterFormat format = run.CharacterFormat;
        string inner = Escape(text).Replace("\uFFFC", BodyImages.Html(format.Kerning), StringComparison.Ordinal);
        Color c      = format.ForegroundColor;
        if (Colors().Contains(c))
        {
            inner = $"<span style=\"color:#{c.R:x2}{c.G:x2}{c.B:x2}\">{inner}</span>";
        }

        inner = Wrap(inner, "s", format.Strikethrough == FormatEffect.On);
        inner = Wrap(inner, "u", format.Underline is not (UnderlineType.None or UnderlineType.Undefined));
        inner = Wrap(inner, "i", format.Italic == FormatEffect.On);
        inner = Wrap(inner, "b", format.Bold == FormatEffect.On);
        return LinkOf(run) is { } href ? $"<a href=\"{Escape(href)}\">{inner}</a>" : inner;
    }

    // The address of a link run: the link of the range comes in quotes.
    private static string? LinkOf(ITextRange run)
    {
        string link = run.Link.Trim().Trim('"');
        return Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" or "mailto" ? link : null;
    }

    private static string Wrap(string inner, string tag, bool on) => on ? $"<{tag}>{inner}</{tag}>" : inner;

    // Escapes text for HTML. A line break inside a paragraph (Shift+Enter) is a vertical tab in the document.
    private static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("\v", "<br>", StringComparison.Ordinal);

    /// <summary>
    /// Puts HTML in the document with the formats that <see cref="ToHtml"/> writes: paragraphs, lists, quotes, bold,
    /// italic, underline, strikethrough, palette colors, links and pictures. Other tags give their text only. A
    /// reopened draft uses it, so its formatting comes back.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="html">The HTML, which the core already put through its allowlist.</param>
    /// <remarks>
    /// The text goes in first, then the formats by position: the paragraph formats, then the character formats from
    /// the last run to the first, since a link adds hidden text that moves the positions after it.
    /// </remarks>
    internal static void SetHtml(ITextDocument document, string html)
    {
        document.SetText(TextSetOptions.None, "");
        ITextRange all      = document.GetRange(0, int.MaxValue);
        all.CharacterFormat = document.GetDefaultCharacterFormat();
        all.ParagraphFormat = document.GetDefaultParagraphFormat();
        InsertHtml(document, 0, html);
    }

    /// <summary>
    /// Puts HTML in the document at <paramref name="start"/>, as <see cref="SetHtml"/> does. The signature of compose
    /// uses it, so the signature shows with its links and pictures.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="start">The position.</param>
    /// <param name="html">The HTML, which the core already put through its allowlist.</param>
    internal static void InsertHtml(ITextDocument document, int start, string html)
    {
        HtmlParts parts = ParseHtml(html);
        ITextRange part = document.GetRange(start, start);
        part.SetText(TextSetOptions.None, parts.Text);
        part.CharacterFormat = document.GetDefaultCharacterFormat();
        part.ParagraphFormat = document.GetDefaultParagraphFormat();

        // A picture takes the place of one character, so no position moves.
        foreach (HtmlImage image in Enumerable.Reverse(parts.Images))
        {
            BodyImages.Put(document, start + image.At, image);
        }

        foreach ((int at, MarkerType list, bool quoted, int level) in parts.Paragraphs)
        {
            ITextRange paragraph        = document.GetRange(start + at, start + at);
            ITextParagraphFormat format = paragraph.ParagraphFormat;
            if (list != MarkerType.None)
            {
                format.ListStyle = MarkerStyle.Period;
                format.ListType  = list;
                ListIndent(format, level);
            }
            else if (quoted)
            {
                format.SetIndents(0, QuoteIndent, format.RightIndent);
            }

            paragraph.ParagraphFormat = format;
        }

        foreach (HtmlRun run in Enumerable.Reverse(parts.Runs))
        {
            ITextRange range            = document.GetRange(start + run.Start, start + run.End);
            ITextCharacterFormat format = range.CharacterFormat;
            format.Bold          = run.Bold ? FormatEffect.On : format.Bold;
            format.Italic        = run.Italic ? FormatEffect.On : format.Italic;
            format.Underline     = run.Underline ? UnderlineType.Single : format.Underline;
            format.Strikethrough = run.Strike ? FormatEffect.On : format.Strikethrough;
            if (run.Color is { } color)
            {
                format.ForegroundColor = color;
            }

            range.CharacterFormat = format;
            if (run.Link is { } link)
            {
                range.Link = $"\"{link}\"";
            }
        }
    }

    /// <summary>
    /// A run of HTML text with one format, by its position in the text of <see cref="HtmlParts"/>.
    /// </summary>
    /// <param name="Start">The first position.</param>
    /// <param name="End">The position after the run.</param>
    /// <param name="Bold">True for bold.</param>
    /// <param name="Italic">True for italic.</param>
    /// <param name="Underline">True for underline.</param>
    /// <param name="Strike">True for strikethrough.</param>
    /// <param name="Color">A palette color, or null.</param>
    /// <param name="Link">A web or mail link, or null.</param>
    internal sealed record HtmlRun(int Start, int End, bool Bold, bool Italic, bool Underline, bool Strike, Color? Color, string? Link);

    /// <summary>
    /// HTML split for the editor: the text with CR between paragraphs, its formatted runs, and the paragraphs that are
    /// list items or quote lines.
    /// </summary>
    /// <param name="Text">The text.</param>
    /// <param name="Runs">The runs that have a format.</param>
    /// <param name="Paragraphs">
    /// The start of each list or quote paragraph, its list type, whether it is a quote, and its list level from 0.
    /// </param>
    /// <param name="Images">The pictures. A space holds the place of each one in the text.</param>
    internal sealed record HtmlParts(string Text, List<HtmlRun> Runs, List<(int At, MarkerType List, bool Quoted, int Level)> Paragraphs, List<HtmlImage> Images);

    /// <summary>
    /// A picture of HTML. Two pictures with the same source, size and text are equal.
    /// </summary>
    /// <param name="At">Its position in the text of <see cref="HtmlParts"/>; 0 once it is in the editor.</param>
    /// <param name="Src">The source: a web address or a <c>data:</c> URL.</param>
    /// <param name="Width">The width of the HTML, or 0.</param>
    /// <param name="Height">The height of the HTML, or 0.</param>
    /// <param name="Alt">The text of the picture.</param>
    internal sealed record HtmlImage(int At, string Src, int Width, int Height, string Alt);

    /// <summary>
    /// Splits HTML into text and formats for <see cref="SetHtml"/>. It needs no document.
    /// </summary>
    /// <param name="html">The HTML.</param>
    /// <returns>The text and its formats.</returns>
    internal static HtmlParts ParseHtml(string html)
    {
        // ponytail: a tag scanner, not an HTML parser. It reads the allowlisted HTML of the core; broken nesting in
        // other mail only loses formats, never text.
        var text        = new StringBuilder();
        var runs        = new List<HtmlRun>();
        var paragraphs  = new List<(int, MarkerType, bool, int)>();
        var images      = new List<HtmlImage>();
        var lists       = new Stack<MarkerType>();
        var colors      = new Stack<Color?>();
        var links       = new Stack<string?>();
        var open        = new Dictionary<string, int>(StringComparer.Ordinal);
        Color[] palette = Colors();
        int quote       = 0;
        int skip        = 0;
        int item        = 0;
        int marked      = -1;
        int line        = 0;

        int Count(string tag) => open.GetValueOrDefault(tag);

        // A block starts a new paragraph, unless the text is at the start of one.
        void Break()
        {
            if (text.Length > 0 && text[^1] != '\r')
            {
                text.Append('\r');
                line = text.Length;
            }
        }

        // Notes the list or quote of the paragraph that text goes in, once per paragraph.
        void Mark()
        {
            int at = line;
            if (at == marked)
            {
                return;
            }

            marked          = at;
            MarkerType list = item > 0 && lists.Count > 0 ? lists.Peek() : MarkerType.None;
            if (list != MarkerType.None || quote > 0)
            {
                paragraphs.Add((at, list, list == MarkerType.None, Math.Clamp(lists.Count - 1, 0, MaxLevel)));
            }
        }

        foreach (Match token in Regex.Matches(html, "<(/?)([a-zA-Z][a-zA-Z0-9]*)([^>]*)>|<!--.*?-->|([^<]+)", RegexOptions.Singleline))
        {
            if (token.Groups[4].Success)
            {
                // HTML white space collapses before the entities decode, so &nbsp; stays a no-break space.
                string chunk = System.Net.WebUtility.HtmlDecode(Regex.Replace(token.Groups[4].Value, "[ \\t\\r\\n\\f]+", " "));
                chunk        = text.Length == 0 || text[^1] == '\r' ? chunk.TrimStart(' ') : chunk;
                if (skip > 0 || chunk.Length == 0)
                {
                    continue;
                }

                Mark();
                int start   = text.Length;
                text.Append(chunk);
                bool bold   = Count("b") + Count("strong") > 0;
                bool italic = Count("i") + Count("em") > 0;
                bool under  = Count("u") > 0;
                bool strike = Count("s") + Count("strike") + Count("del") > 0;
                Color? tint = colors.Count > 0 ? colors.Peek() : null;
                string? url = links.Count > 0 ? links.Peek() : null;
                if (bold || italic || under || strike || tint is not null || url is not null)
                {
                    runs.Add(new HtmlRun(start, text.Length, bold, italic, under, strike, tint, url));
                }

                continue;
            }

            if (!token.Groups[2].Success)
            {
                continue;
            }

            bool close        = token.Groups[1].Value == "/";
            string tag        = token.Groups[2].Value.ToLowerInvariant();
            string attributes = token.Groups[3].Value;
            int step          = close ? -1 : 1;
            switch (tag)
            {
                case "style" or "script" or "head" or "title":
                    skip = Math.Max(0, skip + step);
                    break;
                case "img" when !close && skip == 0 && ImageOf(attributes) is { } image:
                    Mark();
                    images.Add(image with { At = text.Length });
                    text.Append(' ');
                    if (links.Count > 0 && links.Peek() is { } target)
                    {
                        runs.Add(new HtmlRun(text.Length - 1, text.Length, false, false, false, false, null, target));
                    }

                    break;
                case "br":
                    Mark();
                    text.Append('\r');
                    line = text.Length;
                    break;
                case "div" or "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "tr" or "table":
                    Break();
                    break;
                case "ul" or "ol":
                    Break();
                    if (close)
                    {
                        _ = lists.TryPop(out _);
                    }
                    else
                    {
                        lists.Push(tag == "ul" ? MarkerType.Bullet : MarkerType.Arabic);
                    }

                    break;
                case "li":
                    Break();
                    item = Math.Max(0, item + step);
                    break;
                case "blockquote":
                    Break();
                    quote = Math.Max(0, quote + step);
                    break;
                case "span" or "font":
                    if (close)
                    {
                        _ = colors.TryPop(out _);
                    }
                    else
                    {
                        Color? color = ColorOf(attributes);
                        colors.Push(color is { } c && palette.Contains(c) ? c : colors.Count > 0 ? colors.Peek() : null);
                    }

                    break;
                case "a":
                    if (close)
                    {
                        _ = links.TryPop(out _);
                    }
                    else
                    {
                        Match href  = Regex.Match(attributes, "href\\s*=\\s*\"([^\"]*)\"");
                        string link = href.Success ? System.Net.WebUtility.HtmlDecode(href.Groups[1].Value) : "";
                        links.Push(Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" or "mailto" ? link : null);
                    }

                    break;
                case "b" or "strong" or "i" or "em" or "u" or "s" or "strike" or "del":
                    open[tag] = Math.Max(0, Count(tag) + step);
                    break;
            }
        }

        // The text ends where the last paragraph ends: the document adds its own last paragraph mark.
        return new HtmlParts(text.ToString().TrimEnd('\r'), runs, paragraphs, images);
    }

    // The picture of the attributes of an img tag: a web or data: source, its size and its text. Null for another
    // source.
    private static HtmlImage? ImageOf(string attributes)
    {
        string Value(string name)
        {
            Match match = Regex.Match(attributes, $"\\b{name}\\s*=\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return match.Success ? System.Net.WebUtility.HtmlDecode(match.Groups[1].Value) : "";
        }

        int Size(string name) => int.TryParse(Value(name), NumberStyles.None, CultureInfo.InvariantCulture, out int size) ? size : 0;

        string src = Value("src");
        bool web   = Uri.TryCreate(src, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https";
        return web || src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? new HtmlImage(0, src, Size("width"), Size("height"), Value("alt")) : null;
    }

    // The color of a style="color:..." attribute: #rrggbb, #rgb or rgb(r, g, b).
    private static Color? ColorOf(string attributes)
    {
        Match hex = Regex.Match(attributes, "color\\s*:\\s*#([0-9a-fA-F]{6}|[0-9a-fA-F]{3})\\b");
        if (hex.Success)
        {
            string h = hex.Groups[1].Value;
            h        = h.Length == 3 ? string.Concat(h.Select(c => $"{c}{c}")) : h;
            return Color.FromArgb(255, Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..], 16));
        }

        Match rgb = Regex.Match(attributes, "color\\s*:\\s*rgb\\(\\s*(\\d{1,3})\\s*,\\s*(\\d{1,3})\\s*,\\s*(\\d{1,3})\\s*\\)");
        byte Part(int group) => (byte)Math.Min(255, int.Parse(rgb.Groups[group].Value, CultureInfo.InvariantCulture));
        return rgb.Success ? Color.FromArgb(255, Part(1), Part(2), Part(3)) : null;
    }

    /// <summary>
    /// Runs a command of the format bar on the selection of the editor: <c>bold</c>, <c>italic</c>,
    /// <c>underline</c>, <c>strikethrough</c>, <c>bullets</c>, <c>numbers</c>, <c>quote</c> or <c>clear</c>. Each one
    /// turns its format on, or off where it is on.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="command">The command.</param>
    internal static void Run(ITextDocument document, string command)
    {
        ITextSelection selection = document.Selection;
        ITextCharacterFormat text = selection.CharacterFormat;
        ITextParagraphFormat paragraph = selection.ParagraphFormat;
        switch (command)
        {
            case "bold":
                text.Bold = FormatEffect.Toggle;
                break;
            case "italic":
                text.Italic = FormatEffect.Toggle;
                break;
            case "underline":
                text.Underline = text.Underline == UnderlineType.Single ? UnderlineType.None : UnderlineType.Single;
                break;
            case "strikethrough":
                text.Strikethrough = FormatEffect.Toggle;
                break;
            // A list and a quote never overlap: a list takes the indent of a quote off, both ways.
            case "bullets":
                paragraph.ListType = paragraph.ListType == MarkerType.Bullet ? MarkerType.None : MarkerType.Bullet;
                ListIndent(paragraph, Level(paragraph));
                break;
            case "numbers":
                paragraph.ListStyle = MarkerStyle.Period;
                paragraph.ListType  = paragraph.ListType == MarkerType.Arabic ? MarkerType.None : MarkerType.Arabic;
                ListIndent(paragraph, Level(paragraph));
                break;
            case "quote":
                paragraph.ListType = MarkerType.None;
                paragraph.SetIndents(0, paragraph.LeftIndent >= QuoteIndent - 0.5f ? 0 : QuoteIndent, paragraph.RightIndent);
                break;
            case "clear":
                selection.Link = "";
                text.SetClone(document.GetDefaultCharacterFormat());
                paragraph.SetClone(document.GetDefaultParagraphFormat());
                break;
        }

        // The formats go back to the selection, in case the control gave copies.
        selection.CharacterFormat = text;
        selection.ParagraphFormat = paragraph;
    }

    // A list item hangs its marker in one step of 18 points, one more step in for each level; a paragraph that is no
    // list item anymore has no indent. Either way the indent of a quote goes.
    private static void ListIndent(ITextParagraphFormat paragraph, int level = 0)
    {
        bool list = paragraph.ListType is not (MarkerType.None or MarkerType.Undefined);
        level     = list ? Math.Clamp(level, 0, MaxLevel) : 0;
        paragraph.SetIndents(list ? -ListStep : 0, list ? ListStep * (level + 1) : 0, paragraph.RightIndent);
        paragraph.ListLevelIndex = level;
    }

    // The list level of a paragraph, from its indent: 0 for the first level, and for a paragraph that is no list item.
    private static int Level(ITextParagraphFormat paragraph) =>
        Math.Clamp((int)MathF.Round(paragraph.LeftIndent / ListStep) - 1, 0, MaxLevel);

    /// <summary>
    /// Moves the list items of the selection one level in, as Tab does, or one level out, as Shift+Tab does. Out of the
    /// first level, they leave the list.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="outdent">True for one level out.</param>
    /// <returns>True when the selection is in a list, so the key was used.</returns>
    internal static bool Indent(ITextDocument document, bool outdent)
    {
        ITextSelection selection       = document.Selection;
        ITextParagraphFormat paragraph = selection.ParagraphFormat;
        if (paragraph.ListType is MarkerType.None or MarkerType.Undefined)
        {
            return false;
        }

        int level = Level(paragraph) + (outdent ? -1 : 1);
        if (level < 0)
        {
            paragraph.ListType = MarkerType.None;
        }

        ListIndent(paragraph, level);
        selection.ParagraphFormat = paragraph;
        return true;
    }

    /// <summary>
    /// Enter in an empty list item ends the list there, as in Gmail: the item goes one level out, or out of the list
    /// from the first level.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>True when the caret is in an empty list item, so the key was used.</returns>
    internal static bool EndList(ITextDocument document)
    {
        ITextSelection selection = document.Selection;
        if (selection.Length != 0)
        {
            return false;
        }

        ITextRange item = document.GetRange(selection.StartPosition, selection.StartPosition);
        _ = item.Expand(TextRangeUnit.Paragraph);
        item.GetText(TextGetOptions.None, out string text);
        return text.TrimEnd('\r').Length == 0 && Indent(document, outdent: true);
    }

    /// <summary>
    /// Makes the selection a link to <paramref name="address"/>. With no selection, the address itself goes in as the
    /// link text. Only web and mail links are made.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="address">The address that the user typed.</param>
    /// <returns>True when the link was made.</returns>
    internal static bool Link(ITextDocument document, string address)
    {
        address = address.Trim();
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            return false;
        }

        ITextSelection selection = document.Selection;
        if (selection.Length == 0)
        {
            selection.SetText(TextSetOptions.None, address);
        }

        selection.Link = $"\"{address}\"";
        return true;
    }

    /// <summary>
    /// Gives the colors of the Text color menu: the account palette, in the order of
    /// <see cref="SummaryItem.ColorNames"/>.
    /// </summary>
    /// <returns>The colors.</returns>
    internal static Color[] Colors() =>
        [.. Enumerable.Range(0, SummaryItem.ColorNames.Length).Select(i => SummaryItem.PaletteBrush((uint)i).Color)];

    /// <summary>
    /// Gives the selection a text color.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="color">The color.</param>
    internal static void SetColor(ITextDocument document, Color color)
    {
        ITextCharacterFormat format = document.Selection.CharacterFormat;
        format.ForegroundColor      = color;
        document.Selection.CharacterFormat = format;
    }
}
