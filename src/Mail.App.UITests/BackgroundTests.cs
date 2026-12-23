using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using Mail.App.UITests.Driver;
using Microsoft.Win32;

namespace Mail.App.UITests;

/// <summary>
/// Run in background, the tray icon, Start with Windows, the single instance and the notifications, driven in the real
/// app on the seeded mailboxes.
/// </summary>
/// <remarks>
/// A second launch of the exe on the same data folder sends its flags to the running copy. The test commands
/// <c>--new-mail &lt;n&gt;</c>, <c>--toast &lt;arguments&gt;</c>, <c>--tray-menu</c> and <c>--exit</c> go that way. A test run
/// shows no Windows notification. It writes each one to <c>notifications.jsonl</c>, with the arguments that a click
/// on the notification or on its buttons gives.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class BackgroundTests
{
    private const string RealRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Removed    = "notifications-removed.jsonl";

    private static readonly string[] ToastButtons = ["Done", "Mark as read"];
    private static readonly string[] CodeButtons  = ["Copy code", "Done", "Mark as read"];
    private static readonly string[] TrayItems    = ["Open", "New email", "Settings", "Exit"];

    private AppDriver? _app;

    private AppDriver App => _app!;

    /// <summary>
    /// Quits the app and deletes its data folder, also after a failed test.
    /// </summary>
    /// <returns>A task that completes when the cleanup is done.</returns>
    [TestCleanup]
    public async Task StopApp()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// Without a stored choice the switches show their defaults: Run in the background, Show tray icon and Notifications
    /// on, Start with Windows off. The tray icon shows.
    /// </summary>
    [TestMethod]
    public void BackgroundSettingsDefaults()
    {
        StartApp(dir => File.WriteAllText(Path.Combine(dir, "app.json"), "{}"));
        App.Navigate("NavSettings");

        AssertSwitch("RunInBackground", ToggleState.On);
        AssertSwitch("StartWithWindows", ToggleState.Off);
        AssertSwitch("ShowTrayIcon", ToggleState.On);
        AssertSwitch("NotificationsEnabled", ToggleState.On);
        AppDriver.WaitUntil(() => App.TrayState() == "shown", AppDriver.DefaultTimeout, () => $"The tray is '{App.TrayState()}'.");

        // Screenshot of the section for the report, when MAIL_SCREENSHOT_DIR names a folder.
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is { Length: > 0 } shots)
        {
            App.Find("NotificationsEnabled").Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            App.WaitForSteadyBounds("NotificationsEnabled");
            Shot(App.MainWindow, Path.Combine(shots, "BackgroundTests-settings.png"));
        }
    }

    /// <summary>
    /// With Run in the background on, Close hides the window, and the app keeps running.
    /// </summary>
    [TestMethod]
    public void CloseHidesWhenRunInBackground()
    {
        StartApp();
        SetSwitch("RunInBackground", "run_in_background", on: true);
        nint window = App.WindowHandle;

        App.RequestClose();

        AppDriver.WaitUntil(() => !App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window still shows.");
        AppDriver.AssertHolds(() => !App.HasExited, TimeSpan.FromSeconds(1), () => "The app quit.");
        Assert.AreEqual(window, App.WindowHandle);
    }

    /// <summary>
    /// With Run in the background off, Close quits the app.
    /// </summary>
    [TestMethod]
    public void CloseQuitsWhenOff()
    {
        StartApp();
        SetSwitch("RunInBackground", "run_in_background", on: true);
        SetSwitch("RunInBackground", "run_in_background", on: false);

        App.RequestClose();

        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app still runs.");
    }

    /// <summary>
    /// A second launch shows the hidden window of the running copy and exits. That also works with the tray icon
    /// hidden.
    /// </summary>
    [TestMethod]
    public void SecondLaunchShowsWindow()
    {
        StartApp();
        SetSwitch("RunInBackground", "run_in_background", on: true);
        CloseToBackground();

        Assert.AreEqual(0, App.LaunchAgain());
        AppDriver.WaitUntil(() => App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window did not show.");

        SetSwitch("ShowTrayIcon", "show_tray_icon", on: false);
        AppDriver.WaitUntil(() => App.TrayState() == "hidden", AppDriver.DefaultTimeout, () => $"The tray is '{App.TrayState()}'.");
        CloseToBackground();

        Assert.AreEqual(0, App.LaunchAgain());
        AppDriver.WaitUntil(() => App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window did not show with the tray icon hidden.");
        Assert.AreEqual("hidden", App.TrayState());
    }

    /// <summary>
    /// A launch by the URL scheme of the sign-in page shows the hidden window in front and exits.
    /// </summary>
    [TestMethod]
    public void SchemeLaunchShowsWindow()
    {
        DateTime started = DateTime.Now;
        _app = AppDriver.Start(seed: true, null, "--background");
        AppDriver.WaitUntil(() => App.TrayState() == "shown", AppDriver.DefaultTimeout, () => $"The tray is '{App.TrayState()}'.");
        Assert.IsFalse(App.IsWindowShown, "The window shows after a start in the background.");

        Assert.AreEqual(0, App.LaunchAgain("leaf-mail-test:"));

        AppDriver.WaitUntil(() => App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window did not show.");
        AppDriver.WaitUntil(() => AppDriver.ForegroundProcessName().StartsWith("LeafMail ", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The foreground is {AppDriver.ForegroundProcessName()}.");
        int copies = 0;
        AppDriver.WaitUntil(() => (copies = System.Diagnostics.Process.GetProcessesByName("LeafMail").Count(process => Runs(process, started))) == 1, TimeSpan.FromSeconds(5),
            () => $"{copies} copies run: a second copy still runs.");
    }

    /// <summary>
    /// A launch by the URL scheme ignores every other flag, so a link cannot pass <c>--background</c> or a test command
    /// such as <c>--exit</c>: the hidden window shows and the app keeps running.
    /// </summary>
    [TestMethod]
    public void SchemeLaunchIgnoresOtherFlags()
    {
        _app = AppDriver.Start(seed: true, null, "--background");
        AppDriver.WaitUntil(() => App.TrayState() == "shown", AppDriver.DefaultTimeout, () => $"The tray is '{App.TrayState()}'.");

        Assert.AreEqual(0, App.LaunchAgain("leaf-mail-test:", "--background", "--exit"));

        AppDriver.WaitUntil(() => App.HasExited || App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window did not show.");
        Assert.IsFalse(App.HasExited, "The --exit after the link quit the app.");
        Assert.IsTrue(App.IsWindowShown, "The --background after the link kept the window hidden.");
    }

    /// <summary>
    /// Start with Windows writes the Run value to the test key that <c>--run-key</c> names, and off deletes it. The real
    /// Run key does not change.
    /// </summary>
    [TestMethod]
    public void StartWithWindowsWritesRunKey()
    {
        string key       = $@"Software\LeafMail.Test\{Guid.NewGuid():N}";
        object? realRun  = RealRunValue();
        try
        {
            StartApp(null, "--run-key", key);
            SetSwitch("StartWithWindows", "start_with_windows", on: true);
            string expected = $"\"{AppDriver.ExePath}\" --background";
            AppDriver.WaitUntil(() => RunValue(key) as string == expected, AppDriver.DefaultTimeout, () => $"The Run value is '{RunValue(key)}'.");

            SetSwitch("StartWithWindows", "start_with_windows", on: false);
            AppDriver.WaitUntil(() => RunValue(key) is null, AppDriver.DefaultTimeout, () => $"The Run value is still '{RunValue(key)}'.");
            Assert.AreEqual(realRun, RealRunValue(), "The real Run key changed.");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    /// <summary>
    /// New mail in the Smart Inbox shows a notification with the sender, the subject, the start of the text, and the
    /// buttons Done and Mark as read. Done marks the thread done.
    /// </summary>
    [TestMethod]
    public void NewMailShowsNotification()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "1");

        JsonElement shown = WaitForNotifications(1)[0];
        Assert.AreEqual("Carol White", shown.GetProperty("title").GetString());
        StringAssert.Contains(shown.GetProperty("body").GetString(), "Re: Trip photos");
        StringAssert.Contains(shown.GetProperty("body").GetString(), "One more photo.");
        CollectionAssert.AreEqual(ToastButtons, shown.GetProperty("buttons").EnumerateArray().Select(button => button.GetString()).ToArray());

        string row = $"Row_1_{shown.GetProperty("id").GetInt64()}";
        App.LaunchAgain("--toast", shown.GetProperty("actions")[0].GetString()!);
        App.Find(row);
        App.Navigate("NavSmart");
        App.WaitForGone(row);
    }

    /// <summary>
    /// Issue 4: mail that arrived while Leaf Mail was closed shows no notification at the start. The next new mail
    /// does.
    /// </summary>
    [TestMethod]
    public void LaunchMailShowsNoNotification()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "launch");
        App.LaunchAgain("--new-senders", "1");

        // The events come in order, so a notification of the first mail would be here before the second one.
        JsonElement[] shown = WaitForNotifications(1);
        Assert.AreEqual(1, shown.Length, "The mail of the start shows a notification.");
        Assert.AreNotEqual("Carol White", shown[0].GetProperty("title").GetString());
    }

    /// <summary>
    /// User request: new mail from a sender that Gatekeeper holds, neither accepted nor blocked, shows a notification
    /// too.
    /// </summary>
    [TestMethod]
    public void NewSenderMailShowsNotification()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-senders", "1");

        Assert.AreEqual(1, WaitForNotifications(1).Length, "The mail of the new sender shows no notification.");
    }

    /// <summary>
    /// A mail whose preheader is padded with invisible filler shows the sender, the subject and its words, without
    /// the filler.
    /// </summary>
    [TestMethod]
    public void ToastShowsCleanPreview()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail-kind", "preheader");

        JsonElement shown = WaitForNotifications(1)[0];
        string[] lines    = shown.GetProperty("body").GetString()!.Split('\n');
        Assert.AreEqual("Parcel Post", shown.GetProperty("title").GetString());
        Assert.AreEqual("Your package", lines[0]);
        StringAssert.StartsWith(lines[1], "Your package arrives today Track it here");
        Assert.IsFalse(lines[1].Any(c => c is '\u034F' or '\u200C' or '\u00AD' or '\uFEFF'), "The preview holds filler.");
    }

    /// <summary>
    /// A mail without a subject shows "No subject", an image-only mail "Sent you an image", and a mail with only a
    /// file "Attachment", as Spark does.
    /// </summary>
    [TestMethod]
    public void ToastFallbacks()
    {
        foreach ((string kind, int line, string text) in (ValueTuple<string, int, string>[])[("nosubject", 0, "No subject"), ("image", 1, "Sent you an image"), ("attachment", 1, "Attachment")])
        {
            StartApp();
            App.Navigate("NavDone");
            App.LaunchAgain("--new-mail-kind", kind);

            string[] lines = WaitForNotifications(1)[0].GetProperty("body").GetString()!.Split('\n');
            Assert.AreEqual(text, lines[line], $"{kind}: the toast reads '{string.Join(" | ", lines)}'.");
            App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _app = null;
        }
    }

    /// <summary>
    /// The notification of a thread goes when the thread is read in another client: the removal names the thread as tag
    /// and the account as group, as the notification had them.
    /// </summary>
    [TestMethod]
    public void ToastRemovedWhenReadElsewhere()
    {
        StartApp();
        App.Navigate("NavDone");
        App.LaunchAgain("--new-mail", "1");
        string thread = ThreadOf(WaitForNotifications(1)[0]);
        Assert.AreEqual(0, App.Notifications(Removed).Length, "A notification went before the read.");

        App.LaunchAgain("--read-elsewhere", $"1:{thread}");

        AssertRemoved(thread);
    }

    /// <summary>
    /// Done on the notification marks the thread done in Leaf Mail, and its notification goes.
    /// </summary>
    [TestMethod]
    public void ToastRemovedWhenDoneInLeafMail()
    {
        StartApp();
        App.Navigate("NavDone");
        App.LaunchAgain("--new-mail", "1");
        JsonElement shown = WaitForNotifications(1)[0];
        string thread     = ThreadOf(shown);

        App.LaunchAgain("--toast", shown.GetProperty("actions")[0].GetString()!);

        AssertRemoved(thread);
    }

    /// <summary>
    /// The summary notification names no thread, so a read elsewhere leaves it. The notification of the read thread
    /// goes.
    /// </summary>
    [TestMethod]
    public void SummaryToastNotRemoved()
    {
        StartApp();
        App.Navigate("NavDone");
        App.LaunchAgain("--new-mail", "1");
        string thread = ThreadOf(WaitForNotifications(1)[0]);
        App.LaunchAgain("--new-mail", "4");
        AppDriver.WaitUntil(() => App.Notifications().Any(shown => shown.GetProperty("title").GetString() == "5 new emails"), AppDriver.DefaultTimeout,
            () => "No summary notification showed.");

        App.LaunchAgain("--read-elsewhere", $"1:{thread}");

        // One removal only, and it names the thread, so the summary stays. A late second one (the summary) gets 1 s to
        // show.
        AssertRemoved(thread);
        AppDriver.AssertHolds(() => App.Notifications(Removed).Length == 1, TimeSpan.FromSeconds(1), () => "A second notification went.");
        AssertRemoved(thread);
    }

    /// <summary>
    /// Many new mails at once give one summary notification, never a flood.
    /// </summary>
    [TestMethod]
    public void ManyNewMailsOneSummary()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "5");

        WaitForNotifications(1);
        AppDriver.AssertHolds(() => App.Notifications().Length == 1, TimeSpan.FromSeconds(1), () => "More than one notification showed.");
        JsonElement[] shown = App.Notifications();
        Assert.AreEqual(1, shown.Length, "More than one notification showed.");
        Assert.AreEqual("5 new emails", shown[0].GetProperty("title").GetString());
        StringAssert.StartsWith(shown[0].GetProperty("body").GetString(), "From Sender");
    }

    /// <summary>
    /// With Notifications off, new mail shows none.
    /// </summary>
    [TestMethod]
    public void NotificationsOffShowsNone()
    {
        StartApp();
        SetSwitch("NotificationsEnabled", "notifications", on: false);
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "1");

        AppDriver.AssertHolds(() => App.Notifications().Length == 0, TimeSpan.FromSeconds(2), () => "A notification showed with notifications off.");
    }

    /// <summary>
    /// New mail shows no notification while the window is in front and shows the Smart Inbox.
    /// </summary>
    [TestMethod]
    public void NoNotificationWhileSmartInboxShows()
    {
        StartApp();
        App.EnsureForeground();

        App.LaunchAgain("--new-mail", "1");

        App.WaitForGone("Row_1_6");
        AppDriver.AssertHolds(() => App.Notifications().Length == 0, TimeSpan.FromSeconds(1), () => "A notification showed over the app in front.");
    }

    /// <summary>
    /// New mail with a one-time code puts the code on the clipboard. Its notification says "OTP copied to clipboard"
    /// and has the button Copy code, which copies the code again.
    /// </summary>
    [TestMethod]
    public void NewMailWithCodeCopiesIt()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "code");

        JsonElement shown = WaitForNotifications(1)[0];
        Assert.AreEqual("482913", WaitForCopiedCode());
        Assert.AreEqual("OTP copied to clipboard", shown.GetProperty("attribution").GetString());
        CollectionAssert.AreEqual(CodeButtons, Buttons(shown));

        File.Delete(CopiedCodeFile);
        App.LaunchAgain("--toast", shown.GetProperty("actions")[0].GetString()!);
        Assert.AreEqual("482913", WaitForCopiedCode());
    }

    /// <summary>
    /// While the window shows the Smart Inbox, new mail shows no notification, but its code is still copied.
    /// </summary>
    [TestMethod]
    public void CodeCopiedWhileShowingSmartInbox()
    {
        StartApp();
        App.EnsureForeground();

        App.LaunchAgain("--new-mail", "code");

        Assert.AreEqual("482913", WaitForCopiedCode());
        Assert.AreEqual(0, App.Notifications().Length);
    }

    /// <summary>
    /// With Notifications off, the code of new mail is still copied.
    /// </summary>
    [TestMethod]
    public void CodeCopiedWithNotificationsOff()
    {
        StartApp();
        SetSwitch("NotificationsEnabled", "notifications", on: false);
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "code");

        Assert.AreEqual("482913", WaitForCopiedCode());
        Assert.AreEqual(0, App.Notifications().Length);
    }

    /// <summary>
    /// With "Copy codes automatically" off, no code is copied, and the notification has no attribution and no Copy
    /// code button.
    /// </summary>
    [TestMethod]
    public void CopyCodesOffCopiesNothing()
    {
        StartApp();
        SetSwitch("Settings.CopyCodes", "copy_codes", on: false);
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "code");

        JsonElement shown = WaitForNotifications(1)[0];
        AppDriver.AssertHolds(() => !File.Exists(CopiedCodeFile), TimeSpan.FromSeconds(1), () => "A code was copied.");
        Assert.AreEqual(JsonValueKind.Null, shown.GetProperty("attribution").ValueKind);
        CollectionAssert.AreEqual(ToastButtons, Buttons(shown));
    }

    /// <summary>
    /// The code of mail sent 20 minutes ago is not copied, because it has likely run out. The notification has no
    /// attribution.
    /// </summary>
    [TestMethod]
    public void OldMailCodeIsNotCopied()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "old-code");

        JsonElement shown = WaitForNotifications(1)[0];
        AppDriver.AssertHolds(() => !File.Exists(CopiedCodeFile), TimeSpan.FromSeconds(1), () => "A code of old mail was copied.");
        Assert.AreEqual(JsonValueKind.Null, shown.GetProperty("attribution").ValueKind);
        CollectionAssert.AreEqual(ToastButtons, Buttons(shown));
    }

    /// <summary>
    /// New mail without a code copies nothing, and its notification has no attribution.
    /// </summary>
    [TestMethod]
    public void MailWithoutCodeCopiesNothing()
    {
        StartApp();
        App.Navigate("NavDone");

        App.LaunchAgain("--new-mail", "1");

        JsonElement shown = WaitForNotifications(1)[0];
        AppDriver.AssertHolds(() => !File.Exists(CopiedCodeFile), TimeSpan.FromSeconds(1), () => "A code was copied.");
        Assert.AreEqual(JsonValueKind.Null, shown.GetProperty("attribution").ValueKind);
        CollectionAssert.AreEqual(ToastButtons, Buttons(shown));
    }

    /// <summary>
    /// In list mode, a click on the notification of a thread that a closed Notifications bundle holds opens that thread
    /// as its own page: while the window is hidden, and again when the click starts the app. Back shows the Smart
    /// Inbox.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NotificationOpensBundledThread()
    {
        string launch = BundledThreadNotification(list: true);

        AppDriver.WaitUntil(() => App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window did not show.");
        AssertThreadPageThenBack(list: true);

        // The app is not running: the click starts it.
        SetSwitch("RunInBackground", "run_in_background", on: false);
        App.RequestClose();
        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app did not quit.");
        _app = await App.RestartAsync("--launch-toast", launch);
        AssertThreadPageThenBack(list: true);
    }

    /// <summary>
    /// In the split view, a click on a notification also opens the thread as a full page. Back shows the split Smart
    /// Inbox.
    /// </summary>
    [TestMethod]
    public void NotificationOpensThreadInSplitMode()
    {
        BundledThreadNotification(list: false);

        AppDriver.WaitUntil(() => App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window did not show.");
        AssertThreadPageThenBack(list: false);
    }

    // Puts Carol in Notifications, so her thread sits in the closed bundle, hides the window, brings new mail from her,
    // and clicks its notification. Gives the arguments of the click.
    private string BundledThreadNotification(bool list)
    {
        StartApp();
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuSender").Patterns.ExpandCollapse.Pattern.Expand();
        App.Find("MenuNotification").Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("Row_1_6");
        if (list)
        {
            App.EnsureForeground();
            FlaUI.Core.Input.Keyboard.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_K);
            App.Find("CommandBar.Input").AsTextBox().Text = "toggle view";
            App.Find("Command_ToggleView");
            App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
            App.WaitForGone("Main.ReaderColumn");
        }

        SetSwitch("RunInBackground", "run_in_background", on: true);
        CloseToBackground();

        App.LaunchAgain("--new-mail", "1");
        JsonElement shown = WaitForNotifications(1)[0];
        string launch     = shown.GetProperty("launch").GetString()!;
        App.LaunchAgain("--toast", launch);
        return launch;
    }

    // The thread page of Carol shows with her subject at the top of the reader. Back shows the Smart Inbox, in the mode
    // of the test.
    private void AssertThreadPageThenBack(bool list)
    {
        App.Find("Page.Thread");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name == "Trip photos", AppDriver.DefaultTimeout,
            () => $"The subject is '{App.TryFind("ReaderSubject")?.Name}'.");
        App.Find("ReaderMessage_6");

        // The keyboard focus is in the reader of the page, not on the menu button of the title bar.
        AutomationElement page = App.Find("Page.Thread");
        AppDriver.WaitUntil(() => App.Automation.FocusedElement() is { } focused && IsInside(focused, page), AppDriver.DefaultTimeout,
            () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}'.");

        App.GoBack();
        App.WaitForGone("Page.Thread");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
        if (list)
        {
            Assert.IsNull(App.TryFind("Main.ReaderColumn"), "Back showed the split view.");
        }
        else
        {
            App.Find("Main.ReaderColumn");
        }
    }

    // True when an element is the container or inside it.
    private bool IsInside(AutomationElement element, AutomationElement container)
    {
        for (AutomationElement? at = element; at is not null; at = App.Automation.TreeWalkerFactory.GetControlViewWalker().GetParent(at))
        {
            if (at.Equals(container))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The tray menu holds Open, New email, Settings and Exit. Exit quits, also with Run in the background on.
    /// </summary>
    [TestMethod]
    public void TrayMenuItems()
    {
        StartApp();
        SetSwitch("RunInBackground", "run_in_background", on: true);
        AppDriver.WaitUntil(() => App.TrayState() == "shown", AppDriver.DefaultTimeout, () => $"The tray is '{App.TrayState()}'.");

        App.LaunchAgain("--tray-menu");

        AutomationElement[] items = [];
        AppDriver.WaitUntil(() => (items = App.MenuItems()).Length > 0, AppDriver.DefaultTimeout, () => "No tray menu showed.");
        CollectionAssert.AreEqual(TrayItems, items.Select(item => item.Name).ToArray());

        // Screenshot of the menu for the report, when MAIL_SCREENSHOT_DIR names a folder.
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is { Length: > 0 } shots)
        {
            Shot(items[0].Parent, Path.Combine(shots, "BackgroundTests-tray-menu.png"));
        }

        items[3].Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "Exit did not quit the app.");
    }

    /// <summary>
    /// New email of the tray while Settings shows goes back to the last mail view and opens the dock in view.
    /// </summary>
    [TestMethod]
    public void TrayNewEmailFromSettingsShowsDock()
    {
        StartApp();
        SetSwitch("RunInBackground", "run_in_background", on: true);
        AppDriver.WaitUntil(() => App.TrayState() == "shown", AppDriver.DefaultTimeout, () => $"The tray is '{App.TrayState()}'.");
        App.Navigate("NavSettings");
        App.Find("RunInBackground");

        App.LaunchAgain("--tray-menu");
        AutomationElement[] items = [];
        AppDriver.WaitUntil(() => (items = App.MenuItems()).Length > 0, AppDriver.DefaultTimeout, () => "No tray menu showed.");
        items[1].Patterns.Invoke.Pattern.Invoke();

        AutomationElement dock = App.Find("ComposeDock");
        AppDriver.WaitUntil(() => !dock.IsOffscreen && dock.BoundingRectangle.Width > 0, AppDriver.DefaultTimeout, () => $"The dock is at {dock.BoundingRectangle}.");
        App.WaitForGone("RunInBackground");
        App.Find("ComposeTo");
    }

    // Captures an element at physical pixels: the thread reads the bounds per monitor DPI aware.
    private static void Shot(AutomationElement element, string file)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            Capture.Rectangle(element.BoundingRectangle).ToFile(file);
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    /// <summary>
    /// Windows ends the session: the app removes its tray icon, closes the core (the waiting change is kept for the
    /// next start) and exits. The next start still shows the change.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task EndSessionFlushesAndQuits()
    {
        StartApp();
        SetSwitch("RunInBackground", "run_in_background", on: true);
        App.DoneRow("Row_1_7");
        App.WaitForGone("Row_1_7");

        App.LaunchAgain("--end-session");

        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app did not exit at the session end.");
        Assert.AreEqual("hidden", App.TrayState());
        await AssertDoneAfterRestart("Row_1_7");
    }

    /// <summary>
    /// A click on Done of a notification that started the app, with Run in the background off, marks the thread done,
    /// then quits.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ToastDoneColdStartRunsActionAndQuits()
    {
        StartApp();
        App.RequestClose();
        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app did not quit.");

        Assert.AreEqual(0, App.LaunchAgain("--launch-toast", "action=done&account=1&thread=0&id=7"));

        await AssertDoneAfterRestart("Row_1_7");
    }

    private async Task AssertDoneAfterRestart(string row)
    {
        _app = await App.RestartAsync();
        App.Find("Row_1_6");
        Assert.IsNull(App.TryFind(row), $"{row} is still in the Smart Inbox.");
        App.Navigate("NavDone");
        App.Find(row);
    }

    private void InvokeRowButton(string rowId, string buttonId)
    {
        AutomationElement row = App.Find(rowId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = row.FindFirstDescendant(cf => cf.ByAutomationId(buttonId))) is not null, AppDriver.DefaultTimeout,
            () => $"{rowId} has no {buttonId}.");
        button!.Patterns.Invoke.Pattern.Invoke();
    }

    private static object? RunValue(string key)
    {
        using RegistryKey? run = Registry.CurrentUser.OpenSubKey(key);
        return run?.GetValue("Leaf Mail");
    }

    private static object? RealRunValue() => RunValue(RealRunKey);

    /// <summary>
    /// An elevated copy gets no Windows notifications: the Windows App SDK says they are not supported, and Show does
    /// nothing, with no error. A launch from an elevated terminal starts the app again as the user, so its
    /// notifications work. The app writes what the Windows App SDK says to <c>notifications-supported.txt</c>.
    /// </summary>
    [TestMethod]
    public void ElevatedLaunchStillGetsNotifications()
    {
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                Assert.Inconclusive("Needs an elevated test run, which starts the app elevated.");
            }
        }

        // With UAC off the token is not split, so the app runs as it is by design.
        using (RegistryKey? policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"))
        {
            if (policy?.GetValue("EnableLUA") is int lua && lua == 0)
            {
                Assert.Inconclusive("UAC is off, so an elevated launch runs as it is.");
            }
        }

        // Only copies started by this test count, so a Debug copy that a developer runs does not fail the test.
        DateTime started = DateTime.Now;

        string dataDir = Path.Combine(Path.GetTempPath(), "Mail-uitest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "app.json"), """{"run_in_background":false}""");
        string file = Path.Combine(dataDir, "notifications-supported.txt");
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(AppDriver.ExePath) { UseShellExecute = false };
            foreach (string arg in (string[])["--test-data-dir", dataDir, "--test-unelevate"])
            {
                start.ArgumentList.Add(arg);
            }

            using (System.Diagnostics.Process.Start(start))
            {
            }

            string supported = "";
            AppDriver.WaitUntil(() => File.Exists(file) && (supported = File.ReadAllText(file).Trim()).Length > 0, AppDriver.DefaultTimeout,
                () => "The app did not say if notifications are supported.");
            Assert.AreEqual("True", supported, "The app runs elevated, so Windows notifications do nothing.");
        }
        finally
        {
            // The relaunched copy is not a child of this test. An elevated --exit cannot reach it through the pipe, so
            // --exit starts again as the user too.
            var exit = new System.Diagnostics.ProcessStartInfo(AppDriver.ExePath) { UseShellExecute = false };
            foreach (string arg in (string[])["--test-data-dir", dataDir, "--test-unelevate", "--exit"])
            {
                exit.ArgumentList.Add(arg);
            }

            using (System.Diagnostics.Process.Start(exit))
            {
            }

            AppDriver.WaitUntil(() => !System.Diagnostics.Process.GetProcessesByName("LeafMail").Any(process => Runs(process, started)), AppDriver.DefaultTimeout,
                () => "The app did not quit.");
            Directory.Delete(dataDir, recursive: true);
        }
    }

    // True when the process runs the Debug exe of the tests and started after a time. A process that ended gives false.
    private static bool Runs(System.Diagnostics.Process process, DateTime after)
    {
        using (process)
        {
            try
            {
                return process.StartTime >= after.AddSeconds(-1)
                    && string.Equals(process.MainModule?.FileName, AppDriver.ExePath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }

    private void StartApp(Action<string>? prepare = null, params string[] args)
    {
        _app = AppDriver.Start(seed: true, prepare, args);
        App.Find("Row_1_6");
        Assert.AreNotEqual(0, App.WindowHandle, "The window has no handle.");
    }

    private void AssertSwitch(string automationId, ToggleState state)
    {
        AutomationElement toggle = App.Find(automationId);
        AppDriver.WaitUntil(() => toggle.IsEnabled, AppDriver.DefaultTimeout, () => "The switch did not load.");
        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == state, AppDriver.DefaultTimeout,
            () => $"{automationId} is {toggle.Patterns.Toggle.Pattern.ToggleState.Value}, not {state}.");
    }

    // Sets a switch in Settings, waits until the core stored it in app.json, then goes back to the Smart Inbox.
    private void SetSwitch(string automationId, string key, bool on)
    {
        App.Navigate("NavSettings");
        AutomationElement toggle = App.Find(automationId);
        ToggleState wanted       = on ? ToggleState.On : ToggleState.Off;
        AppDriver.WaitUntil(() => toggle.IsEnabled, AppDriver.DefaultTimeout, () => "The switch did not load.");
        if (toggle.Patterns.Toggle.Pattern.ToggleState.Value != wanted)
        {
            toggle.Patterns.Toggle.Pattern.Toggle();
        }

        string stored = $"\"{key}\":{(on ? "true" : "false")}";
        AppDriver.WaitUntil(() => ReadAppFile().Contains(stored, StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"app.json is '{ReadAppFile()}'.");
        App.Navigate("NavSmart");
    }

    private string ReadAppFile() => App.AppJson();

    private void CloseToBackground()
    {
        App.RequestClose();
        AppDriver.WaitUntil(() => !App.IsWindowShown, AppDriver.DefaultTimeout, () => "The window still shows.");
        Assert.IsFalse(App.HasExited, "The app quit.");
    }

    private string CopiedCodeFile => Path.Combine(App.DataDir, "copied-code.txt");

    private static string?[] Buttons(JsonElement shown) => [.. shown.GetProperty("buttons").EnumerateArray().Select(button => button.GetString())];

    // Waits for the code that the app put on the clipboard. A test run writes it to copied-code.txt.
    private string WaitForCopiedCode()
    {
        string code = "";
        AppDriver.WaitUntil(() =>
        {
            try
            {
                code = File.ReadAllText(CopiedCodeFile);
                return code.Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
        }, AppDriver.DefaultTimeout, () => "No code was copied.");
        return code;
    }

    // The thread ID in the open arguments of a notification: action=open&account=1&thread=<id>&id=<id>.
    private static string ThreadOf(JsonElement shown) =>
        shown.GetProperty("launch").GetString()!.Split('&').Single(pair => pair.StartsWith("thread=", StringComparison.Ordinal))["thread=".Length..];

    // Waits until exactly one removal shows, for the thread of account 1.
    private void AssertRemoved(string thread)
    {
        JsonElement[] removed = [];
        AppDriver.WaitUntil(() => (removed = App.Notifications(Removed)).Length > 0, AppDriver.DefaultTimeout, () => "No notification went.");
        Assert.AreEqual(1, removed.Length, $"Removed: {string.Join(", ", removed.Select(item => item.GetRawText()))}");
        Assert.AreEqual(thread, removed[0].GetProperty("tag").GetString());
        Assert.AreEqual("1", removed[0].GetProperty("group").GetString());
    }

    private JsonElement[] WaitForNotifications(int count)
    {
        JsonElement[] shown = [];
        AppDriver.WaitUntil(() => (shown = App.Notifications()).Length >= count, AppDriver.DefaultTimeout, () => $"{shown.Length} notifications showed, not {count}.");
        return shown;
    }
}
