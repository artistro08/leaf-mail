using Mail.App.Background;
using Mail.App.Core;
using Mail.App.Views;
using Mail.App.Windowing;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Hosting;

namespace Mail.App;

/// <summary>
/// Composes the app: the core on its data folder, the main window, the tray icon and the notifications.
/// </summary>
/// <remarks>
/// With "Run in the background" on, Close hides the window and the app keeps syncing and notifying. The app quits when
/// the window really closes: Close with the switch off, or Exit of the tray menu. The core then sends the waiting
/// changes, or keeps them for the next start (Review Focus 1). <c>--background</c> starts the app with its window
/// hidden, or minimized when the tray icon is off, so the user can still find it.
/// </remarks>
public sealed partial class App : Application
{
#if DEBUG
    private const string DataFolderName = "Mail.Debug";

    // A Debug build keeps its secrets apart from the Release app: Mail.Debug, Mail.Google.Debug, and so on.
    private const string? CredentialsNamespace = "Debug";

    /// <summary>
    /// The app identity of the process for the notifications. A Debug build has its own, so its notifications never
    /// mix with the Release app.
    /// </summary>
    internal const string AppUserModelId = "LeafMail.App.Debug";

    /// <summary>
    /// The name that Windows shows on the notifications.
    /// </summary>
    internal const string NotificationName = "Leaf Mail (Debug)";

    // A Debug build has its own URL scheme, so it never changes the link of the Release app.
    private const string UrlSchemeName = "leaf-mail-debug";
#else
    private const string DataFolderName = "Mail";

    private const string? CredentialsNamespace = null;

    /// <summary>
    /// The app identity of the process for the notifications.
    /// </summary>
    internal const string AppUserModelId = "LeafMail.App";

    /// <summary>
    /// The name that Windows shows on the notifications.
    /// </summary>
    internal const string NotificationName = "Leaf Mail";

    private const string UrlSchemeName = "leaf-mail";
#endif

    private MainWindow? _window;
    private TrayIcon? _tray;
    private Notifier? _notifier;
    private bool _launched;

    // Accounts whose sync runs now, and accounts that ended a sync. A button launch waits for them before it quits.
    private readonly HashSet<uint> _syncing = [];
    private readonly HashSet<uint> _synced  = [];

    /// <summary>
    /// Creates the app and starts XAML on the UI thread.
    /// </summary>
    public App()
    {
        // A desktop process has no UWP launch, so XAML starts here, before App.xaml loads.
        XamlManager = WindowsXamlManager.InitializeForCurrentThread();
        InitializeComponent();

        // These handlers get the errors that escape UI event handlers and awaits that resume on the UI thread.
        UnhandledException          += OnUnhandledException;
        XamlHost.UnhandledException  = OnEscapedException;
    }

    /// <summary>
    /// Gets the XAML core of the UI thread. The app holds it for its whole life.
    /// </summary>
    public WindowsXamlManager XamlManager { get; }

    /// <summary>
    /// Gets the data folder: the one of <c>--test-data-dir</c>, else <c>Mail</c> (Release) or <c>Mail.Debug</c> (Debug)
    /// under the local app data folder.
    /// </summary>
    internal static string DataDir => TestHooks.DataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataFolderName);

    /// <summary>
    /// Gets the URL scheme that brings the app forward: <c>leaf-mail</c> (Release), <c>leaf-mail-debug</c> (Debug) or
    /// <c>leaf-mail-test</c> (test runs). The page after the Google sign-in opens <c>&lt;scheme&gt;:</c>.
    /// </summary>
    internal static string AppScheme => TestHooks.DataDir is not null ? "leaf-mail-test" : UrlSchemeName;

    /// <summary>
    /// Gets whether the app runs from its MSIX package. The package manifest then declares the URL scheme, the start at
    /// sign-in and the notification activation, in place of the registry and the app identity of the process.
    /// </summary>
    internal static bool Packaged { get; } = IsPackaged();

    /// <summary>
    /// Gets the folder of the temp copies of opened attachments. The app deletes copies older than a day at startup.
    /// </summary>
    internal static string OpenedFolder => Path.Combine(Path.GetTempPath(), "Leaf Mail", "Attachments");

    // Deletes the temp copies of opened attachments older than a day, best effort: a file still open stays.
    private static void ClearOpenedAttachments()
    {
        DirectoryInfo root = new(OpenedFolder);
        try
        {
            if (!root.Exists)
            {
                return;
            }

            foreach (DirectoryInfo folder in root.EnumerateDirectories().Where(folder => folder.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)))
            {
                try
                {
                    folder.Delete(recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file still open keeps its folder; the next start tries again.
                    AppLog.Note($"Kept an opened attachment folder: {ex.GetType().Name}.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    /// <summary>
    /// Opens the core on its data folder. <see cref="Program"/> calls it once, before <see cref="Launch"/>.
    /// </summary>
    /// <remarks>
    /// When the core does not open, for example because the store is broken, the method logs the result code and tells
    /// the user in a message box. The app then exits.
    /// </remarks>
    /// <returns>True when the core is open. Then <see cref="Shutdown"/> must run on exit.</returns>
    internal static bool OpenCore()
    {
        // Test runs are offline and keep the password in memory, so they never touch the network or Credential Manager.
        bool testRun   = TestHooks.DataDir is not null;
        string dataDir = DataDir;
        Directory.CreateDirectory(dataDir);
        AppLog.Start(dataDir);
        _ = Task.Run(ClearOpenedAttachments);

        // A test run with a fake Google server sends the contacts and the photo lookups there, and syncs often.
        GoogleEndpoints? google = TestHooks.Google is { } fake ? GoogleEndpoints.At(fake) : null;
        var config              = new CoreConfig(dataDir, Offline: testRun, Credentials: testRun ? "memory" : "windows", google, google is null ? null : 1, CredentialsNamespace, AppScheme);
#if EnableTestHooks
        config = config with { SendHoldMs = TestHooks.SendHoldMs, OpenDelayMs = TestHooks.OpenDelayMs };
#endif
        int result              = CoreClient.Open(config);
        if (result == 0)
        {
            return true;
        }

        AppLog.Note($"The core did not open ({result}).");
        string reason = result switch
        {
            -1 => "its settings are not valid",
            -2 => "the mail store could not be opened",
            _  => "the mail core failed",
        };
        _ = NativeMethods.MessageBoxW(0, $"Leaf Mail can't start, because {reason} (error {result}).\n\nData folder: {dataDir}", "Leaf Mail", NativeMethods.MB_ICONERROR);
        return false;
    }

    /// <summary>
    /// Makes the main window, the tray icon and the notifier, and starts to listen for second launches.
    /// <see cref="Program"/> calls it once, after <see cref="OpenCore"/> and before the message loop.
    /// </summary>
    /// <param name="background">True for <c>--background</c>: the window starts hidden.</param>
    internal void Launch(bool background)
    {
        var window = new MainWindow();
        var notifier = new Notifier(window);
        var tray = new TrayIcon(window.Window, "Leaf Mail");
        (_window, _notifier, _tray) = (window, notifier, tray);

        // The tray icon needs the window, so it goes first.
        window.Closed += (_, _) =>
        {
            tray.Dispose();
            notifier.Dispose();
            XamlWindow.ExitMessageLoop();
        };
        window.Window.SessionEnding += (_, _) => EndSession(window, tray, notifier);
        window.SwitchesChanged += ApplySwitches;
        CoreClient.EventRaised += notifier.OnCoreEvent;
        CoreClient.EventRaised += OnSyncStatus;
        CoreClient.EventRaised += OnSignedIn;
        tray.Invoked           += window.Activate;
        tray.CommandInvoked    += OnTrayCommand;
        string? toast = notifier.Register();
        UrlScheme.Register(AppScheme, Environment.ProcessPath ?? "");

        Start(window, background || toast is not null, toast);
        Program.Instance?.Listen(args => XamlHost.Dispatcher.TryEnqueue(() => OnSecondLaunch(args)));
        _launched = true;
    }

    /// <summary>
    /// Closes the core. <see cref="Program"/> calls it on every exit after the core opened.
    /// </summary>
    internal static void Shutdown() => CoreClient.Close();

    private static unsafe bool IsPackaged()
    {
        uint length = 0;
        return BackgroundInterop.GetCurrentPackageFullName(ref length, null) != BackgroundInterop.APPMODEL_ERROR_NO_PACKAGE;
    }

    // Reads the switches, then shows the window: hidden for a start in the background, minimized when there is also no
    // tray icon. A click on a notification that started the app runs after the accounts load.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    // OnEscapedException then logs it.
    private async void Start(MainWindow window, bool hidden, string? toast)
    {
        Settings settings = new(Gatekeeper: false);
        try
        {
            settings = await CoreClient.CallAsync<Settings>(new SettingsRequest()) ?? settings;
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }

        ApplySwitches(settings);
        if (!hidden)
        {
            window.Activate();
        }
        else if (!settings.ShowTrayIcon && toast is null)
        {
            window.ShowMinimized();
        }

        await ShowFirstPage(window);
        if (toast is null || _notifier is null)
        {
            return;
        }

        // A button click that started the app needs no window. Without "Run in the background" the app quits after
        // the change, and the close sends it. The close cannot send it during a sync, so the app waits for the first
        // syncs first, for 15 s at most.
        Task change = _notifier.Activate(toast);
        if (Notifier.IsButton(toast) && !settings.RunInBackground)
        {
            await change;
            DateTime end = DateTime.UtcNow.AddSeconds(15);
            while (!FirstSyncsDone() && DateTime.UtcNow < end)
            {
                await Task.Delay(100);
            }

            window.Quit();
        }
    }

    // Keeps which accounts sync now, and which ended a sync.
    private void OnSyncStatus(CoreEvent e)
    {
        if (e.Event != "sync_status" || e.Account is not uint account)
        {
            return;
        }

        if (e.State == "syncing")
        {
            _ = _syncing.Add(account);
            return;
        }

        _ = _syncing.Remove(account);
        _ = _synced.Add(account);
    }

    // A Google sign-in that connected brings the window forward, so the user comes back from the browser to the mail.
    // A test run records it in activated.txt.
    private void OnSignedIn(CoreEvent e)
    {
        if (e.Event != "google_sign_in" || e.State != "connected")
        {
            return;
        }

        TestHooks.Record("activated.txt", "google_sign_in", append: true);
        _window?.Activate();
    }

    // True when no sync runs and each account ended its first sync. A test run is offline and does not sync.
    private bool FirstSyncsDone() => TestHooks.DataDir is not null
        || (_syncing.Count == 0 && AccountColors.Accounts.Where(account => !account.Broken).All(account => _synced.Contains(account.Number)));

    // Windows can stop the process when the window procedure returns, so the core closes here: it sends the waiting
    // changes, or keeps them for the next start. Then the message loop ends.
    private static void EndSession(MainWindow window, TrayIcon tray, Notifier notifier)
    {
        // Open drafts go to Gmail before the core closes, as Windows can stop the process after this handler.
        window.SaveDraftsNow();
        tray.Dispose();
        notifier.Dispose();
        Program.Instance?.StopListening();
        CoreClient.Close();
        XamlWindow.ExitMessageLoop();
    }

    // Applies the switches of the Background section.
    private void ApplySwitches(Settings settings)
    {
        if (_window is null || _tray is null || _notifier is null)
        {
            return;
        }

        _window.RunInBackground = settings.RunInBackground;
        _notifier.Enabled       = settings.Notifications;
        _notifier.CopyCodes     = settings.CopyCodes;
        MailCanvas.DarkMail     = settings.DarkMail;
        ReaderPane.Minimize     = settings.MinimizeOldEmails;
        if (settings.ShowTrayIcon)
        {
            _tray.Show();
        }
        else
        {
            _tray.Hide();
        }

        StartupKey.Apply(settings.StartWithWindows);
    }

    private void OnTrayCommand(TrayIcon.Command command)
    {
        switch (command)
        {
            case TrayIcon.Command.Open:
                _window?.Activate();
                break;

            case TrayIcon.Command.NewEmail:
                _window?.NewEmail();
                break;

            case TrayIcon.Command.Settings:
                _window?.OpenSettings();
                break;

            case TrayIcon.Command.Exit:
                _window?.Quit();
                break;
        }
    }

    // A second launch shows the window. A start at sign-in while the app runs does nothing.
    private void OnSecondLaunch(string[] args)
    {
#if EnableTestHooks
        if (RunTestCommand(args))
        {
            return;
        }
#endif
        if (!args.Contains(StartupKey.BackgroundFlag, StringComparer.OrdinalIgnoreCase))
        {
            _window?.Activate();
        }
    }

#if EnableTestHooks
    // Test commands of a second launch: --exit quits as Exit of the tray menu, --tray-menu opens the tray menu at the
    // pointer, --new-mail <n> brings new mail as a sync does (--new-mail code brings one mail with a one-time code, and
    // --new-mail old-code the same mail sent 20 minutes ago, --new-mail launch one mail as the first sync after the
    // start gets it, --new-mail-kind <kind> one mail of a shape for the
    // notification tests: preheader, image, attachment or nosubject), --new-senders <n> brings n threads from new senders for the
    // Gatekeeper strip, --read-elsewhere <account>:<thread> marks a thread read as
    // a sync does after a read in another client, --toast <arguments> clicks a notification, and
    // --end-session sends the messages of a Windows sign-out.
    private bool RunTestCommand(string[] args)
    {
        if (TestHooks.DataDir is null)
        {
            return false;
        }

        if (args.Contains("--exit", StringComparer.OrdinalIgnoreCase))
        {
            _window?.Quit();
            return true;
        }

        if (args.Contains("--tray-menu", StringComparer.OrdinalIgnoreCase))
        {
            _tray?.ShowMenuAtPointer();
            return true;
        }

        if (TestHooks.ValueOf(args, "--new-mail") == "code")
        {
            MainWindow.AddDemoMail(code: true);
            return true;
        }

        if (TestHooks.ValueOf(args, "--new-mail") == "launch")
        {
            MainWindow.AddDemoMail(launch: true);
            return true;
        }

        if (TestHooks.ValueOf(args, "--new-mail-kind") is { } kind)
        {
            MainWindow.AddDemoMail(kind: kind);
            return true;
        }

#if EnableTestHooks
        if (args.Contains("--layout-cycle", StringComparer.OrdinalIgnoreCase))
        {
            _window?.BreakLayout();
            return true;
        }
#endif

        if (TestHooks.ValueOf(args, "--new-mail") == "old-code")
        {
            MainWindow.AddDemoMail(code: true, age: TimeSpan.FromMinutes(20));
            return true;
        }

        if (TestHooks.ValueOf(args, "--new-senders") is { } senders && uint.TryParse(senders, out uint newSenders))
        {
            MainWindow.AddDemoMail(newSenders, newSenders: true);
            return true;
        }

        if (TestHooks.ValueOf(args, "--new-mail") is { } count && uint.TryParse(count, out uint mails))
        {
            MainWindow.AddDemoMail(mails);
            return true;
        }

        if (TestHooks.ValueOf(args, "--read-elsewhere")?.Split(':') is [{ } accountText, { } threadText]
            && uint.TryParse(accountText, out uint account) && long.TryParse(threadText, out long thread))
        {
            MainWindow.ReadElsewhere(account, thread);
            return true;
        }

        if (TestHooks.ValueOf(args, "--toast") is { } toast)
        {
            _ = _notifier?.Activate(toast);
            return true;
        }

        if (args.Contains("--end-session", StringComparer.OrdinalIgnoreCase) && _window is not null)
        {
            nint hwnd = _window.Window.Hwnd;
            _ = WindowInterop.SendMessageW(hwnd, WindowInterop.WM_QUERYENDSESSION, 0, 0);
            _ = WindowInterop.SendMessageW(hwnd, WindowInterop.WM_ENDSESSION, 1, 0);
            return true;
        }

        return false;
    }
#endif

    // Shows the sign-in page without an account, and the mail with one. A failed account read also shows sign-in.
    private static async Task ShowFirstPage(MainWindow window)
    {
        IReadOnlyList<Account> accounts = [];
        try
        {
            if (TestHooks.Seed)
            {
                await CoreClient.CallAsync(new DebugSeedRequest(TestHooks.SeedExtra, TestHooks.SeedLabels, TestHooks.Clock?.ToUnixTimeSeconds(), TestHooks.SeedNotifications, TestHooks.SeedReader, TestHooks.SeedRollup, TestHooks.SeedV7, TestHooks.SeedV8));
            }

            // Test hook: account 1 signs in with Google through the fake Google server, without Settings.
            if (TestHooks.GoogleConnect)
            {
                _ = await CoreClient.CallAsync<OauthConfigReply>(new OauthConfigRequest("test-client", "test-secret"));
                GoogleSignInReply? connect = await CoreClient.CallAsync<GoogleSignInReply>(new GoogleSignInRequest(1));
                await MailCanvas.OpenLinkAsync(new Uri(connect!.Url));
            }

            if (TestHooks.SendOk)
            {
                await CoreClient.CallAsync(new DebugSendOkRequest(true));
            }

            foreach (uint failing in TestHooks.AuthErrors)
            {
                await CoreClient.CallAsync(new DebugAuthErrorRequest(failing));
            }

            if (TestHooks.PhotoEvent is uint photo)
            {
                await CoreClient.CallAsync(new DebugEventRequest(photo, "photo"));
            }

            if (TestHooks.SyncIdle is uint synced)
            {
                await CoreClient.CallAsync(new DebugEventRequest(synced, "sync_status", "syncing"));
                await CoreClient.CallAsync(new DebugEventRequest(synced, "sync_status", "idle"));
            }

            AccountsReply? reply = await CoreClient.CallAsync<AccountsReply>(new AccountsRequest());
            accounts             = reply?.Accounts ?? [];
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }

        window.ShowAccounts(accounts);
    }

    // After the launch, the handler marks the error as handled, so a failed click does not end the app. Before the
    // launch, the error still ends the app, so a broken start-up is never hidden.
    private void OnUnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = _launched && e.Exception is not OutOfMemoryException;
        AppLog.Error(e.Exception, e.Handled);
        RestartAfterLayoutCycle(e.Exception);
    }

    // This handler does the same for an exception that escapes an await continuation on the UI thread.
    private bool OnEscapedException(Exception ex)
    {
        bool handled = _launched && ex is not OutOfMemoryException;
        AppLog.Error(ex, handled);
        RestartAfterLayoutCycle(ex);
        return handled;
    }

    // 0x802B0014: XAML stopped the layout after too many passes. It never lays out again, so the window stays on screen
    // but takes no clicks.
    private const int LayoutCycle = unchecked((int)0x802B0014);

    // After a layout cycle the app starts a fresh copy with the same flags, so a test profile stays a test profile,
    // and ends this one. This copy stops its pipe first, so the new copy waits for the mutex, which the exit frees.
    private static void RestartAfterLayoutCycle(Exception? error)
    {
        if (error?.HResult != LayoutCycle || Environment.ProcessPath is not { } exe)
        {
            return;
        }

        Program.Instance?.StopListening();
        Shutdown();
        var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (string arg in Environment.GetCommandLineArgs()[1..])
        {
            start.ArgumentList.Add(arg);
        }

        using (System.Diagnostics.Process.Start(start))
        {
        }

        Environment.Exit(3);
    }
}
