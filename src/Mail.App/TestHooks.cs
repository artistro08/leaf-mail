namespace Mail.App;

#if EnableTestHooks
/// <summary>
/// Holds the UI test hooks: an isolated data folder in offline mode, the fixture mailbox, and a fixed theme.
/// </summary>
/// <remarks>
/// Only Debug builds define <c>EnableTestHooks</c> and compile this class. Release builds get the stub below, which
/// ignores the flags. The flags are <c>--test-data-dir &lt;full path&gt;</c>, <c>--seed</c>,
/// <c>--seed-extra &lt;n&gt;</c>, <c>--seed-labels &lt;n&gt;</c>, <c>--seed-notifications &lt;n&gt;</c>, <c>--seed-reader</c>, <c>--seed-rollup</c>, <c>--seed-v7</c>, <c>--seed-v8</c>, <c>--open-delay &lt;ms&gt;</c>, <c>--action-delay &lt;ms&gt;</c>,
/// <c>--save-delay &lt;ms&gt;</c>, <c>--auth-error &lt;account&gt;</c>, <c>--sync-idle &lt;account&gt;</c>, <c>--photo-event &lt;account&gt;</c>,
/// <c>--google &lt;url&gt;</c>, <c>--google-connect</c>, <c>--print-to-file</c>,
/// <c>--run-key &lt;key&gt;</c>, <c>--test-unelevate</c> and <c>--theme light|dark</c>. <c>--seed</c> and <c>--google</c> need <c>--test-data-dir</c>, so they never touch a
/// real store. <c>--auth-error</c> and <c>--google-connect</c> need <c>--seed</c>. When a flag is not usable, the app
/// refuses to start.
/// </remarks>
internal static class TestHooks
{
    private static readonly string[] Args = Environment.GetCommandLineArgs();
    private static readonly (string? DataDir, bool Seed, bool Valid) Parsed = Parse(Args);
    private static readonly int ThemeAt = Array.FindIndex(Args, arg => arg.Equals("--theme", StringComparison.OrdinalIgnoreCase));
    private static readonly int AuthErrorAt = Array.FindIndex(Args, arg => arg.Equals("--auth-error", StringComparison.OrdinalIgnoreCase));
    private static readonly int GoogleAt    = Array.FindIndex(Args, arg => arg.Equals("--google", StringComparison.OrdinalIgnoreCase));
    private static readonly int RunKeyAt    = Array.FindIndex(Args, arg => arg.Equals("--run-key", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The start of every test Run key. A test can never name the real Run key.
    /// </summary>
    private const string RunKeyRoot = @"Software\LeafMail.Test\";

    /// <summary>
    /// Gets the registry key under HKEY_CURRENT_USER from <c>--run-key &lt;key&gt;</c>, or null. Start with Windows
    /// writes its value there in place of the Run key. The key must start with <c>Software\LeafMail.Test\</c> and
    /// needs <c>--test-data-dir</c>. Without it, a Debug build writes no Run value at all.
    /// </summary>
    public static string? RunKey => RunKeyAt >= 0 && RunKeyAt + 1 < Args.Length && DataDir is not null
        && Args[RunKeyAt + 1].StartsWith(RunKeyRoot, StringComparison.OrdinalIgnoreCase) && Args[RunKeyAt + 1].Length > RunKeyRoot.Length
        && !Args[RunKeyAt + 1].Contains("..", StringComparison.Ordinal)
            ? Args[RunKeyAt + 1] : null;

    /// <summary>
    /// Writes a line or a state to a file in the test data folder, so a UI test can read what the app did without
    /// Windows: <c>notifications.jsonl</c> takes one JSON line for each notification, <c>tray.txt</c> the state of the
    /// tray icon, <c>sync-now.txt</c> one line for each sync now that the user asked for, <c>copied-code.txt</c> the
    /// one-time code that a real run puts on the clipboard, <c>notifications-removed.jsonl</c> one JSON line (tag and
    /// group) for each notification that a real run removes, <c>render-open.txt</c> one line (message ID and
    /// <c>images</c> or <c>no-images</c>) for each mail document that opens, <c>notifications-supported.txt</c> whether
    /// the Windows App SDK can show notifications in this process, <c>protocol.txt</c> the URL scheme and its command
    /// (<c>&lt;scheme&gt;|&lt;command&gt;</c>) that a real run registers, <c>activated.txt</c> one line (<c>google_sign_in</c>)
    /// each time a Google sign-in brings the window forward. Outside a test run it does nothing.
    /// </summary>
    /// <param name="file">The file name.</param>
    /// <param name="text">The text.</param>
    /// <param name="append">True to add a line, false to replace the file.</param>
    public static void Record(string file, string text, bool append)
    {
        if (DataDir is null)
        {
            return;
        }

        try
        {
            string path = Path.Combine(DataDir, file);
            if (append)
            {
                File.AppendAllText(path, text + "\n");
            }
            else
            {
                File.WriteAllText(path, text);
            }
        }
        catch (IOException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    /// <summary>
    /// Gets the arguments from <c>--launch-toast &lt;arguments&gt;</c>, or null: the start acts as a start by a click
    /// on a notification after the app quit. It needs <c>--test-data-dir</c>.
    /// </summary>
    public static string? LaunchToast => DataDir is null ? null : ValueOf(Args, "--launch-toast");

    /// <summary>
    /// Shows the focus on the root of a window for UI tests: on each focus change, the item status of the root becomes
    /// <c>focus:&lt;AutomationId&gt;:&lt;FocusState&gt;</c>. The AutomationId is the one of the focused element, or of
    /// the nearest parent that has one, such as its row. Outside a test run it does nothing.
    /// </summary>
    /// <param name="root">The root of the window.</param>
    public static void ShowFocus(Windows.UI.Xaml.UIElement root)
    {
        if (DataDir is null)
        {
            return;
        }

        // GotFocus and LostFocus bubble and have no Handled flag, so the root gets them for each element. A focus move
        // to the element that has the focus already changes only its FocusState and raises no GotFocus, so the status
        // also follows FocusState of the focused control until it loses the focus.
        Windows.UI.Xaml.Controls.Control? watched = null;
        long token                               = 0;
        root.GotFocus += (_, e) =>
        {
            if (watched is not null)
            {
                watched.UnregisterPropertyChangedCallback(Windows.UI.Xaml.Controls.Control.FocusStateProperty, token);
                watched = null;
            }

            if (e.OriginalSource is Windows.UI.Xaml.Controls.Control control)
            {
                watched = control;
                token   = control.RegisterPropertyChangedCallback(Windows.UI.Xaml.Controls.Control.FocusStateProperty, (_, _) =>
                {
                    // The loss of the focus shows through the next GotFocus.
                    if (control.FocusState != Windows.UI.Xaml.FocusState.Unfocused)
                    {
                        Show(control);
                    }
                });
            }

            Show(e.OriginalSource as Windows.UI.Xaml.DependencyObject);
        };
        root.LostFocus += (_, e) =>
        {
            if (watched is not null && ReferenceEquals(e.OriginalSource, watched))
            {
                watched.UnregisterPropertyChangedCallback(Windows.UI.Xaml.Controls.Control.FocusStateProperty, token);
                watched = null;
            }
        };

        void Show(Windows.UI.Xaml.DependencyObject? focused)
        {
            // A link in text is not in the visual tree, so it has a fixed name.
            var link  = focused as Windows.UI.Xaml.Documents.Hyperlink;
            string id = link is null ? "" : "Hyperlink";
            for (var at = focused; link is null && at is not null && id.Length == 0; at = Windows.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
            {
                id = Windows.UI.Xaml.Automation.AutomationProperties.GetAutomationId(at);
            }

            // A switch, not Enum.ToString, so the names need no metadata.
            string state = (link?.FocusState ?? (focused as Windows.UI.Xaml.Controls.Control)?.FocusState) switch
            {
                Windows.UI.Xaml.FocusState.Keyboard     => "Keyboard",
                Windows.UI.Xaml.FocusState.Pointer      => "Pointer",
                Windows.UI.Xaml.FocusState.Programmatic => "Programmatic",
                _                                       => "Unfocused",
            };
            Windows.UI.Xaml.Automation.AutomationProperties.SetItemStatus(root, $"focus:{id}:{state}");
        }
    }

    /// <summary>
    /// Tells whether the flags hold a test command for a running copy: <c>--exit</c>, <c>--tray-menu</c>,
    /// <c>--new-mail</c>, <c>--new-mail-kind</c>, <c>--read-elsewhere</c>, <c>--toast</c>, <c>--end-session</c> or <c>--layout-cycle</c> (raises a real layout cycle). A launch with a command and no running copy exits at
    /// once.
    /// </summary>
    /// <param name="args">The flags.</param>
    /// <returns>True for a test command.</returns>
    public static bool IsCommand(string[] args) =>
        DataDir is not null && args.Any(arg => arg.ToLowerInvariant() is "--exit" or "--tray-menu" or "--new-mail" or "--new-mail-kind" or "--new-senders" or "--read-elsewhere" or "--toast" or "--end-session" or "--layout-cycle");

    /// <summary>
    /// Gives the value after a flag in the flags of a second launch, or null.
    /// </summary>
    /// <param name="args">The flags.</param>
    /// <param name="flag">The flag, such as <c>--toast</c>.</param>
    /// <returns>The value.</returns>
    public static string? ValueOf(string[] args, string flag)
    {
        int at = Array.FindIndex(args, arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>
    /// Gets the count from <c>--seed-extra &lt;n&gt;</c>: extra inbox threads and extra archived threads in the seed.
    /// </summary>
    public static uint SeedExtra => Count("--seed-extra");

    /// <summary>
    /// Gets the count from <c>--seed-labels &lt;n&gt;</c>: extra user labels in the seed.
    /// </summary>
    public static uint SeedLabels => Count("--seed-labels");

    /// <summary>
    /// Gets the count from <c>--seed-notifications &lt;n&gt;</c>: extra Notifications threads of the first account, so a
    /// bundle page scrolls. 0 without the flag.
    /// </summary>
    public static uint SeedNotifications => Count("--seed-notifications");

    /// <summary>
    /// Gets whether <c>--seed-reader</c> is set: the seed adds a thread with a 200-character subject and a thread of
    /// two light HTML messages.
    /// </summary>
    public static bool SeedReader => Seed && Args.Contains("--seed-reader", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether <c>--seed-rollup</c> is set: the seed adds threads of one to four messages, some unread, for the
    /// roll-up of the reader.
    /// </summary>
    public static bool SeedRollup => Seed && Args.Contains("--seed-rollup", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether <c>--seed-v7</c> is set: the seed adds the v7 mail, such as the XHTML mail "Your mail for today".
    /// </summary>
    public static bool SeedV7 => Seed && Args.Contains("--seed-v7", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether <c>--seed-v8</c> is set: the seed adds the v8 mail, such as the wide receipt and the reactions.
    /// </summary>
    public static bool SeedV8 => Seed && Args.Contains("--seed-v8", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether <c>--fail-bundle-load</c> is set: the first load of a bundle page fails as a core error does.
    /// </summary>
    public static bool FailBundleLoad => DataDir is not null && Args.Contains("--fail-bundle-load", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether <c>--fail-d3d</c> is set: the Direct2D presenter of the mail never starts, as on a PC where Direct3D
    /// fails, so the mail draws in tiles.
    /// </summary>
    public static bool FailD3d => DataDir is not null && Args.Contains("--fail-d3d", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the smallest width of the window in effective pixels from <c>--min-width &lt;epx&gt;</c>, so a test can make
    /// the window narrower than the app allows. 0 without the flag.
    /// </summary>
    public static uint MinWidth => DataDir is null ? 0 : Count("--min-width");

    /// <summary>
    /// Gets the milliseconds from <c>--action-delay &lt;ms&gt;</c>: each list action waits this long before its toast,
    /// and a send waits this long before its core call, as a slow core call does.
    /// </summary>
    public static uint ActionDelay => Count("--action-delay");

    /// <summary>
    /// Gets the milliseconds from <c>--save-delay &lt;ms&gt;</c>: each draft save waits this long before the core call,
    /// as a slow save does.
    /// </summary>
    public static uint SaveDelay => Count("--save-delay");

    /// <summary>
    /// Gets the time that a send waits for Undo in a test run, in milliseconds: <c>--send-hold-ms &lt;ms&gt;</c>, else 300,
    /// so a test does not wait for the Undo Send Timer. Null outside a test run.
    /// </summary>
    public static ulong? SendHoldMs => DataDir is null ? null : (ValueOf(Args, "--send-hold-ms") is { } ms && ulong.TryParse(ms, out ulong hold) ? hold : 300);

    /// <summary>
    /// Gets the time that the core waits before it answers a conversation or a mail body in a test run, in
    /// milliseconds: <c>--open-delay &lt;ms&gt;</c>, so a test sees the loading rings. Null without the flag.
    /// </summary>
    public static ulong? OpenDelayMs => DataDir is not null && ValueOf(Args, "--open-delay") is { } ms && ulong.TryParse(ms, out ulong delay) ? delay : null;

    /// <summary>
    /// Gets whether <c>--test-unelevate</c> lets an elevated test run start again as the user, as a real elevated
    /// launch does. Other test runs stay in the process that the test started. It needs <c>--test-data-dir</c>.
    /// </summary>
    public static bool Unelevate => DataDir is not null && Args.Contains("--test-unelevate", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the data folder from <c>--test-data-dir</c>, or null.
    /// </summary>
    public static string? DataDir => Parsed.DataDir;

    /// <summary>
    /// Gets whether <c>--seed</c> asks for the fixture mailbox.
    /// </summary>
    public static bool Seed => Parsed.Seed;

    /// <summary>
    /// Gets the theme from <c>--theme</c>: <c>light</c>, <c>dark</c>, or null to follow Windows.
    /// </summary>
    public static string? Theme => ThemeAt >= 0 && ThemeAt + 1 < Args.Length ? Args[ThemeAt + 1].ToLowerInvariant() : null;

    /// <summary>
    /// Gets the accounts from <c>--auth-error &lt;account&gt;[,&lt;account&gt;...]</c>, or none. After the seed, the core
    /// gives each of these accounts a sync <c>auth</c> error, as a refused login does.
    /// </summary>
    public static IReadOnlyList<uint> AuthErrors => AuthErrorAt >= 0 && AuthErrorAt + 1 < Args.Length
        ? (uint[])[.. Args[AuthErrorAt + 1].Split(',').Select(part => uint.TryParse(part, out uint account) ? account : 0).Where(account => account > 0)]
        : (uint[])[];

    /// <summary>
    /// Gets the account from <c>--sync-idle</c>, or null. After the seed, the core sends <c>sync_status</c>
    /// <c>syncing</c> and then <c>idle</c> for this account, as a sync does.
    /// </summary>
    public static uint? SyncIdle => AccountOf("--sync-idle");

    /// <summary>
    /// Gets the account from <c>--photo-event</c>, or null. After <c>--auth-error</c>, the core sends a <c>photo</c>
    /// event without an address for this account, as a photo lookup does.
    /// </summary>
    public static uint? PhotoEvent => AccountOf("--photo-event");

    /// <summary>
    /// Gets the fake Google server from <c>--google &lt;url&gt;</c>, such as <c>http://127.0.0.1:5000</c>, or null. The
    /// core then sends the contacts, the sign-in and the photo lookups to it, and syncs the contacts each second.
    /// </summary>
    public static string? Google => GoogleAt >= 0 && GoogleAt + 1 < Args.Length && DataDir is not null
        && Uri.TryCreate(Args[GoogleAt + 1], UriKind.Absolute, out Uri? url) && url.IsLoopback && url.Scheme == "http"
            ? Args[GoogleAt + 1].TrimEnd('/') : null;

    /// <summary>
    /// Gets whether <c>--google-connect</c> asks account 1 to sign in with Google after the seed, with a test
    /// client. It needs <c>--google</c> and <c>--seed</c>.
    /// </summary>
    public static bool GoogleConnect => Google is not null && Args.Contains("--google-connect", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets whether <c>--send-ok</c> makes a send succeed without SMTP after the seed. A test run is offline, so a
    /// send fails without it. It needs <c>--seed</c>.
    /// </summary>
    public static bool SendOk => Seed && Args.Contains("--send-ok", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the file that Print writes in place of the print dialog, with <c>--print-to-file</c>, or null. It needs
    /// <c>--test-data-dir</c>.
    /// </summary>
    public static string? PrintFile => DataDir is not null && Args.Contains("--print-to-file", StringComparer.OrdinalIgnoreCase) ? Path.Combine(DataDir, "printed.pdf") : null;

    /// <summary>
    /// Opens the PDF printer of Windows, for <see cref="PrintFile"/>.
    /// </summary>
    /// <returns>The device context, or 0.</returns>
    public static nint OpenPdfPrinter() => NativeMethods.CreateDCW(null, "Microsoft Print to PDF", null, 0);

    /// <summary>
    /// Opens a page of the fake Google server as a browser does, without a browser: it follows the redirect of the
    /// sign-in page to the loopback address of the core, which completes the sign-in.
    /// </summary>
    /// <param name="uri">The sign-in page that the core gave.</param>
    /// <returns>True when the page is on the fake server. The request then runs in the background.</returns>
    public static bool OpenInFakeBrowser(Uri uri)
    {
        if (Google is not { } google || !uri.OriginalString.StartsWith(google + "/", StringComparison.Ordinal))
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var http = new HttpClient();
                using HttpResponseMessage reply = await http.GetAsync(uri);
            }
            catch (HttpRequestException ex)
            {
                AppLog.Error(ex, handled: true);
            }
        });
        return true;
    }

    /// <summary>
    /// Gets the fixed time of the seeded mailbox, or null without <c>--seed</c>: the last noon at or before the start.
    /// The core puts the seed mail at fixed local times of this day and the days before it, so the date groups of the
    /// list do not change with the time of day or with daylight saving time. The newest seed mail is from before noon,
    /// so it is never in the future. The core sets the seeded snooze from the real time.
    /// </summary>
    public static DateTimeOffset? Clock => Seed ? SeedClock : null;

    /// <summary>
    /// Gets the local date that the list uses for Today: the date of <see cref="Clock"/>, else the date of Windows.
    /// </summary>
    public static DateTime Today => Seed ? SeedClock.Date : DateTime.Today;

    private static readonly DateTimeOffset SeedClock = new(SeedTime(DateTime.Now));

    /// <summary>
    /// Gives the last noon at or before a time.
    /// </summary>
    /// <param name="now">The local time.</param>
    /// <returns>Noon of the same day, or of the day before when <paramref name="now"/> is earlier.</returns>
    internal static DateTime SeedTime(DateTime now) => now.Date.AddHours(12) <= now ? now.Date.AddHours(12) : now.Date.AddDays(-1).AddHours(12);

    /// <summary>
    /// Gets whether the test flags are usable. When false, the app must not start.
    /// </summary>
    public static bool Valid => Parsed.Valid && (ThemeAt < 0 || Theme is "light" or "dark") && (AuthErrorAt < 0 || (AuthErrors.Count > 0 && Seed))
        && (GoogleAt < 0 || Google is not null) && (!Args.Contains("--google-connect", StringComparer.OrdinalIgnoreCase) || (GoogleConnect && Seed))
        && (RunKeyAt < 0 || RunKey is not null)
        && (!Args.Contains("--sync-idle", StringComparer.OrdinalIgnoreCase) || (SyncIdle is not null && Seed))
        && (!Args.Contains("--photo-event", StringComparer.OrdinalIgnoreCase) || (PhotoEvent is not null && Seed));

    private static uint? AccountOf(string flag)
    {
        int at = Array.FindIndex(Args, arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < Args.Length && uint.TryParse(Args[at + 1], out uint account) ? account : null;
    }

    private static uint Count(string flag)
    {
        int at = Array.FindIndex(Args, arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < Args.Length && uint.TryParse(Args[at + 1], out uint count) ? count : 0;
    }

    private static (string? DataDir, bool Seed, bool Valid) Parse(string[] args)
    {
        int at          = Array.FindIndex(args, arg => arg.Equals("--test-data-dir", StringComparison.OrdinalIgnoreCase));
        bool seed       = args.Contains("--seed", StringComparer.OrdinalIgnoreCase);
        string? dataDir = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        bool valid      = (at < 0 && !seed) || (dataDir is not null && Path.IsPathFullyQualified(dataDir));
        return (valid ? dataDir : null, valid && seed, valid);
    }
}
#else
/// <summary>
/// Takes the place of the test hooks in Release. The hooks do not exist there, so Release ignores every flag.
/// </summary>
internal static class TestHooks
{
    /// <summary>Gets null in Release.</summary>
    public static string? DataDir => null;

    /// <summary>Gets false in Release.</summary>
    public static bool Unelevate => false;

    /// <summary>Gets false in Release.</summary>
    public static bool Seed => false;

    /// <summary>Gets no accounts in Release.</summary>
    public static IReadOnlyList<uint> AuthErrors => (uint[])[];

    /// <summary>Gets null in Release.</summary>
    public static uint? SyncIdle => null;

    /// <summary>Gets null in Release.</summary>
    public static uint? PhotoEvent => null;

    /// <summary>Gets null in Release.</summary>
    public static string? LaunchToast => null;

    /// <summary>Does nothing in Release.</summary>
    /// <param name="root">The root of the window.</param>
    public static void ShowFocus(Windows.UI.Xaml.UIElement root)
    {
    }

    /// <summary>Gives false in Release, which has no test commands.</summary>
    /// <param name="args">The flags.</param>
    /// <returns>False.</returns>
    public static bool IsCommand(string[] args) => false;

    /// <summary>Gets null in Release: the core uses the real services.</summary>
    public static string? Google => null;

    /// <summary>Gets false in Release.</summary>
    public static bool GoogleConnect => false;

    /// <summary>Gets false in Release.</summary>
    public static bool SendOk => false;

    /// <summary>Gets null in Release: Print shows the print dialog.</summary>
    public static string? PrintFile => null;

    /// <summary>Gives no printer in Release.</summary>
    /// <returns>0.</returns>
    public static nint OpenPdfPrinter() => 0;

    /// <summary>Gives false in Release: the browser opens every page.</summary>
    /// <param name="uri">The page.</param>
    /// <returns>False.</returns>
    public static bool OpenInFakeBrowser(Uri uri) => false;

    /// <summary>Gets 0 in Release.</summary>
    public static uint SeedExtra => 0;

    /// <summary>Gets 0 in Release.</summary>
    public static uint SeedLabels => 0;

    /// <summary>Gets 0 in Release.</summary>
    public static uint SeedNotifications => 0;

    /// <summary>Gets false in Release.</summary>
    public static bool SeedReader => false;

    /// <summary>Gets false in Release.</summary>
    public static bool SeedRollup => false;

    /// <summary>Gets false in Release.</summary>
    public static bool SeedV7 => false;

    /// <summary>Gets false in Release.</summary>
    public static bool SeedV8 => false;

    /// <summary>Gets false in Release: the Direct2D presenter starts when Direct3D does.</summary>
    public static bool FailD3d => false;

    /// <summary>Gets 0 in Release.</summary>
    public static uint MinWidth => 0;

    /// <summary>Gets 0 in Release.</summary>
    public static uint ActionDelay => 0;

    /// <summary>Gets 0 in Release.</summary>
    public static uint SaveDelay => 0;

    /// <summary>Gets null in Release, so the app follows Windows.</summary>
    public static string? Theme => null;

    /// <summary>Gets null in Release: the seed does not exist.</summary>
    public static DateTimeOffset? Clock => null;

    /// <summary>Gets the date of Windows in Release.</summary>
    public static DateTime Today => DateTime.Today;

    /// <summary>Does nothing in Release.</summary>
    /// <param name="file">The file name.</param>
    /// <param name="text">The text.</param>
    /// <param name="append">True to add a line.</param>
    public static void Record(string file, string text, bool append)
    {
    }

    /// <summary>Gets true in Release, which has no test flags to refuse.</summary>
    public static bool Valid => true;
}
#endif
