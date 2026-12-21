using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Mail.App.UITests.Driver;

/// <summary>
/// Takes the place of Google sign-in, the People API, Gravatar and the icon service for a UI test. The app gets its
/// address with <c>--google</c>, so no test sends anything to a real server.
/// </summary>
/// <remarks>
/// <para>
/// A small HTTP/1.1 server on a free port of 127.0.0.1. Each request gets one reply, then the connection closes.
/// </para>
/// <list type="bullet">
/// <item><c>GET /auth</c>: a redirect to the loopback address of the core with a code, as Google does after the
/// consent.</item>
/// <item><c>POST /token</c>: tokens that end at once, so each contacts sync renews the access token. After
/// <see cref="Revoked"/> the renewal gets <c>invalid_grant</c>.</item>
/// <item><c>GET /userinfo</c>: <see cref="Email"/>, verified, with a profile photo.</item>
/// <item><c>GET /people/people/me/connections</c>: the contact Zed Contact &lt;zed@contacts.example&gt;.</item>
/// <item><c>GET /gmail/v1/users/me/settings/sendAs</c>: <see cref="SendAs"/>, or a 403 <c>insufficientPermissions</c>
/// while <see cref="GrantSettingsScope"/> is false.</item>
/// <item><c>GET /gravatar/&lt;hash&gt;</c>: an SVG for <c>bob@example.com</c>, a 404 for the addresses of
/// <see cref="NoPhoto"/>, a PNG for any other address.</item>
/// <item><c>GET /img/&lt;name&gt;</c>: a PNG, or <see cref="AnimatedGif"/> for a name that ends in <c>.gif</c>.</item>
/// <item>A TLS handshake: the log gets <c>TLS</c>, and the connection closes.</item>
/// </list>
/// </remarks>
public sealed class FakeGoogle : IDisposable
{
    /// <summary>The address of the contact that the People API gives.</summary>
    public const string ContactEmail = "zed@contacts.example";

    /// <summary>The name of the contact that the People API gives.</summary>
    public const string ContactName = "Zed Contact";

    private static readonly string SvgHash = Sha256("bob@example.com");

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    /// <summary>
    /// Starts the server.
    /// </summary>
    public FakeGoogle()
    {
        _listener.Start();
        BaseUrl = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>Gets the address for <c>--google</c>.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets or sets the Google account that signs in.</summary>
    public string Email { get; set; } = "me@example.com";

    /// <summary>The name of the default signature of <see cref="SendAs"/>.</summary>
    public const string SignatureName = "Me Example";

    /// <summary>The address of the second signature of <see cref="SendAs"/>.</summary>
    public const string AliasEmail = "alias@example.com";

    /// <summary>
    /// Gets or sets a value indicating whether the tokens have the <c>gmail.settings.basic</c> scope. Without it, the
    /// token replies leave it out of <c>scope</c> and the Gmail API answers 403, as for an account from before v4.
    /// </summary>
    public bool GrantSettingsScope { get; set; } = true;

    /// <summary>
    /// Gets the <c>sendAs</c> list of the Gmail API: the default signature of <c>me@example.com</c> with a remote image,
    /// and a plain one of <see cref="AliasEmail"/>.
    /// </summary>
    public string SendAs => $$"""
        [{"sendAsEmail":"me@example.com","displayName":"{{SignatureName}}","isDefault":true,
          "signature":"<div>{{HttpImageTag}}<b>{{SignatureName}}</b><br>Example Inc<br><img src=\"https://127.0.0.1:{{Port}}/img/signature.png\" alt=\"Logo\"></div>"},
         {"sendAsEmail":"{{AliasEmail}}","displayName":"Alias","isDefault":false,"signature":"<p>Alias team</p>"}]
        """;

    /// <summary>
    /// Gets or sets a value indicating whether the default signature starts with a 64 x 64 <c>http</c> image,
    /// <see cref="HttpImageUrl"/>.
    /// </summary>
    public bool SignatureHttpImage { get; set; }

    /// <summary>Gets the address of the <c>http</c> image of the default signature.</summary>
    public string HttpImageUrl => BaseUrl + "/img/signature-http.png";

    // The tag of the http image in the JSON of the sendAs list, or nothing.
    private string HttpImageTag => SignatureHttpImage ? $"<img src=\\\"{HttpImageUrl}\\\" width=\\\"64\\\" height=\\\"64\\\" alt=\\\"Badge\\\"><br>" : "";

    // The port of the server.
    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Gets or sets a value indicating whether the user took the access back. Token renewals then fail.</summary>
    public bool Revoked { get; set; }

    /// <summary>
    /// Gets the gate of the sign-in page. While it is closed, <c>GET /auth</c> waits, as a user who has not finished
    /// in the browser yet. It is open at the start.
    /// </summary>
    public ManualResetEventSlim AuthGate { get; } = new(true);

    /// <summary>Gets the addresses that have no Gravatar photo. Add them before the app starts.</summary>
    public HashSet<string> NoPhoto { get; } = [];

    /// <summary>
    /// Gets the addresses whose Gravatar is a 512 x 512 photo, dark gray with a magenta center square: an
    /// avatar that draws it at its own size, or pinned to a corner, shows gray in its middle.
    /// </summary>
    public HashSet<string> BigPhoto { get; } = [];

    /// <summary>
    /// Gets the addresses whose Gravatar is a 512 x 512 SVG with a width and a height but no viewBox, dark gray with a
    /// magenta center square (the Epic Games case).
    /// </summary>
    public HashSet<string> BigSvg { get; } = [];

    /// <summary>Gets the method and the path of each request, in order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <inheritdoc/>
    public void Dispose()
    {
        AuthGate.Set();
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // A 64 x 64 PNG with a diagonal blend, so a photo reads as a picture in a screenshot. A target is dark gray with a
    // magenta square over its middle half.
    // An 8 x 8 GIF of two frames, red then green, 200 ms a frame, looping.
    private const string AnimatedGif = "R0lGODlhCAAIAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQAFAAAACwAAAAACAAIAAAIDwABCBxIsKDBgwgTKkwYEAAh+QQBFAABACwAAAAACAAIAIEAoAAAAAAAAAAAAAAIDwABCBxIsKDBgwgTKkwYEAA7";

    private static byte[] Png(int size = 64, bool target = false)
    {
        using var raw  = new MemoryStream();
        for (int y = 0; y < size; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < size; x++)
            {
                bool middle = x >= size / 4 && x < size * 3 / 4 && y >= size / 4 && y < size * 3 / 4;
                if (target)
                {
                    raw.Write(middle ? [255, 0, 255] : [60, 60, 60]);
                    continue;
                }

                raw.WriteByte((byte)(80 + (x * 2)));
                raw.WriteByte((byte)(120 + y));
                raw.WriteByte((byte)(200 - x - y));
            }
        }

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw.ToArray());
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] side = [.. BitConverter.GetBytes(size).Reverse()];
        Chunk(png, "IHDR", [.. side, .. side, 8, 2, 0, 0, 0]);
        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        byte[] head = [.. BitConverter.GetBytes(data.Length).Reverse(), .. Encoding.ASCII.GetBytes(type)];
        png.Write(head);
        png.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in head.Skip(4).Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        png.Write(BitConverter.GetBytes(~crc).Reverse().ToArray());
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();

                // The server has no TLS. An https load starts with a TLS handshake record (0x16): the log keeps it, and
                // the connection closes, so the load fails at once.
                byte[] first = new byte[1];
                if (await stream.ReadAsync(first) == 0)
                {
                    return;
                }

                if (first[0] == 0x16)
                {
                    Requests.Enqueue("TLS");
                    return;
                }

                (string method, string target, string body) = await ReadAsync(stream, first[0]);
                Requests.Enqueue(method + " " + target.Split('?')[0]);
                if (target.StartsWith("/auth", StringComparison.Ordinal))
                {
                    _ = AuthGate.Wait(TimeSpan.FromSeconds(60));
                }

                // A slow image arrives after the mail opened.
                if (target.StartsWith("/img/slow/", StringComparison.Ordinal))
                {
                    await Task.Delay(1500);
                }

                (int status, string type, byte[] content, string? location) = Reply(method, target, body);
                string head = $"HTTP/1.1 {status} X\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n"
                    + (location is null ? "" : $"Location: {location}\r\n") + "\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(content);
            }
            catch (IOException)
            {
                Requests.Enqueue("closed by the client");
            }
        }
    }

    private static async Task<(string Method, string Target, string Body)> ReadAsync(NetworkStream stream, byte start)
    {
        var bytes  = new List<byte> { start };
        byte[] one = new byte[1];
        while (!(bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0)
            {
                throw new IOException("The request ended early.");
            }

            bytes.Add(one[0]);
        }

        string[] lines = Encoding.ASCII.GetString([.. bytes]).Split("\r\n");
        string[] first = lines[0].Split(' ');
        int length     = lines.Where(line => line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line[15..].Trim(), CultureInfo.InvariantCulture)).FirstOrDefault();
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return (first[0], first[1], Encoding.UTF8.GetString(body));
    }

    private (int Status, string Type, byte[] Content, string? Location) Reply(string method, string target, string body)
    {
        string path = target.Split('?')[0];
        Dictionary<string, string> query = Form(target.Contains('?', StringComparison.Ordinal) ? target[(target.IndexOf('?', StringComparison.Ordinal) + 1)..] : "");
        Dictionary<string, string> form  = Form(body);
        return (method, path) switch
        {
            ("GET", "/auth") => (302, "text/plain", [], $"{query["redirect_uri"]}/?code=fake-code&state={Uri.EscapeDataString(query["state"])}"),
            ("POST", "/token") when form.GetValueOrDefault("grant_type") == "authorization_code" =>
                Json($$"""{"access_token":"A1","expires_in":60,"refresh_token":"R1","token_type":"Bearer","scope":"{{Scope}}"}"""),
            ("POST", "/token") when Revoked => Json("""{"error":"invalid_grant"}""", 400),
            ("POST", "/token") => Json($$"""{"access_token":"A2","expires_in":60,"token_type":"Bearer","scope":"{{Scope}}"}"""),
            ("GET", "/gmail/v1/users/me/settings/sendAs") when !GrantSettingsScope =>
                Json("""{"error":{"code":403,"status":"PERMISSION_DENIED","errors":[{"reason":"insufficientPermissions"}]}}""", 403),
            ("GET", "/gmail/v1/users/me/settings/sendAs") => Json($$"""{"sendAs":{{SendAs}}}"""),
            ("GET", "/userinfo") => Json($$"""{"email":"{{Email}}","email_verified":true,"picture":"{{BaseUrl}}/img/me.png"}"""),
            ("GET", "/people/people/me/connections") => Json($$"""
                {"connections":[{"resourceName":"people/c1","names":[{"displayName":"{{ContactName}}"}],
                "emailAddresses":[{"value":"{{ContactEmail}}"}],"photos":[{"url":"{{BaseUrl}}/img/zed.png"}]}],"nextSyncToken":"s1"}
                """),
            ("GET", "/people/otherContacts") => Json("""{"otherContacts":[],"nextSyncToken":"o1"}"""),
            ("POST", "/revoke") => Json("{}"),
            ("GET", _) when path == "/gravatar/" + SvgHash => (200, "image/svg+xml", Encoding.UTF8.GetBytes(
                """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" fill="#2b8cb0"/><circle cx="32" cy="32" r="14" fill="#ffffff"/></svg>"""), null),
            ("GET", _) when NoPhoto.Any(email => path == "/gravatar/" + Sha256(email)) => (404, "text/plain", [], null),
            ("GET", _) when BigSvg.Any(email => path == "/gravatar/" + Sha256(email)) => (200, "image/svg+xml", Encoding.UTF8.GetBytes(
                """<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512"><rect width="512" height="512" fill="#3c3c3c"/><rect x="128" y="128" width="256" height="256" fill="#ff00ff"/></svg>"""), null),
            ("GET", _) when BigPhoto.Any(email => path == "/gravatar/" + Sha256(email)) => (200, "image/png", Png(512, target: true), null),
            ("GET", _) when path.StartsWith("/img/", StringComparison.Ordinal) && path.EndsWith(".gif", StringComparison.Ordinal) => (200, "image/gif", Convert.FromBase64String(AnimatedGif), null),
            ("GET", _) when path.StartsWith("/gravatar/", StringComparison.Ordinal) || path.StartsWith("/img/", StringComparison.Ordinal) => (200, "image/png", Png(), null),
            _ => (404, "text/plain", [], null),
        };
    }

    // The scopes of the tokens.
    private string Scope => "https://mail.google.com/ openid https://www.googleapis.com/auth/contacts.readonly https://www.googleapis.com/auth/contacts.other.readonly"
        + " https://www.googleapis.com/auth/userinfo.profile https://www.googleapis.com/auth/userinfo.email"
        + (GrantSettingsScope ? " https://www.googleapis.com/auth/gmail.settings.basic" : "");

    private static (int, string, byte[], string?) Json(string json, int status = 200) => (status, "application/json", Encoding.UTF8.GetBytes(json), null);

    private static Dictionary<string, string> Form(string text) => text.Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split('=', 2))
        .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "");
}
