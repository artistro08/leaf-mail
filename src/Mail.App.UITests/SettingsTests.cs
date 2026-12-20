using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The settings page, driven in the real app on the seeded mailbox. The seed signs in <c>me@example.com</c> with the
/// Gatekeeper on.
/// </summary>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class SettingsTests
{
    private const string SignOutText = "Your mail stays in Gmail. Snoozes, VIPs, blocked senders and other choices you made in Leaf Mail are removed from this PC.";

    private AppDriver? _app;
    private double _scale;

    private AppDriver App => _app!;

    /// <summary>
    /// Starts the app on the seeded mailbox and opens Settings.
    /// </summary>
    [TestInitialize]
    public void StartApp()
    {
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");

        // The display scale: New message is 40 px wide.
        _scale                 = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        AutomationElement item = App.Find("NavSettings");
        if (item.Patterns.Invoke.IsSupported)
        {
            item.Patterns.Invoke.Pattern.Invoke();
        }
        else
        {
            item.Patterns.SelectionItem.Pattern.Select();
        }
    }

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
    /// The page shows the account. The Gatekeeper switch off takes the new senders strip off the Smart Inbox, and the
    /// mail of Sam shows there. The sidebar has no New Senders item, with the Gatekeeper on or off.
    /// </summary>
    /// <remarks>
    /// The core counts senders of mail from before the Gatekeeper went on as known, so Sam does not come back to the
    /// strip when the switch goes on again.
    /// </remarks>
    [TestMethod]
    public void GatekeeperToggleHidesNewSendersStrip()
    {
        Assert.AreEqual("me@example.com", App.WaitForText("AccountEmail_1"));
        Assert.IsNull(App.TryFind("NavNewSenders"), "The sidebar has a New Senders item.");
        AutomationElement toggle = App.Find("GatekeeperToggle");
        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On, AppDriver.DefaultTimeout,
            () => "The switch does not show the Gatekeeper as on.");

        toggle.Patterns.Toggle.Pattern.Toggle();
        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.Off, AppDriver.DefaultTimeout,
            () => "The switch did not turn off.");
        App.Navigate("NavSmart");

        App.Find("Row_1_11");
        Assert.IsNull(App.TryFind("Gatekeeper.Strip"), "The strip shows with the Gatekeeper off.");
        Assert.IsNull(App.TryFind("NavNewSenders"), "The sidebar has a New Senders item.");
    }

    /// <summary>
    /// "Copy codes automatically" is on by default and comes after Gatekeeper, in the light and the dark theme. Takes the
    /// screenshots at 1280 x 820. Off is kept in <c>app.json</c>.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task CopyCodesSwitchDefaultsOn()
    {
        AutomationElement? toggle = null;
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            App.ResizeWindow((int)(1280 * _scale), (int)(820 * _scale));
            App.Navigate("NavSettings");

            AutomationElement copy = App.Find("Settings.CopyCodes");
            toggle                 = copy;
            AppDriver.WaitUntil(() => copy.IsEnabled, AppDriver.DefaultTimeout, () => "The switch did not load.");
            Assert.AreEqual(ToggleState.On, copy.Patterns.Toggle.Pattern.ToggleState.Value);
            Assert.AreEqual("Copy codes automatically", copy.Name);

            // The row comes right after Gatekeeper in the Mail group. Off-screen rows have empty bounds, so both scroll in.
            AutomationElement gatekeeper = App.Find("GatekeeperToggle");
            gatekeeper.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            copy.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            AppDriver.WaitUntil(() => !gatekeeper.BoundingRectangle.IsEmpty && !copy.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
                () => $"Gatekeeper {gatekeeper.BoundingRectangle} or the switch {copy.BoundingRectangle} is not on screen.");
            Assert.IsTrue(gatekeeper.BoundingRectangle.Top < copy.BoundingRectangle.Top, $"The switch {copy.BoundingRectangle} is not below Gatekeeper {gatekeeper.BoundingRectangle}.");
            // The next row scrolls in, so the whole Copy codes row shows in the screenshot.
            App.Find("NotificationsEnabled").Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            App.Screenshot($"SettingsTests-settings-{theme}.png");
        }

        toggle!.Patterns.Toggle.Pattern.Toggle();
        AppDriver.WaitUntil(() => App.AppJson().Contains("\"copy_codes\":false", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => "app.json does not keep copy_codes off.");
    }

    /// <summary>
    /// The Mail group has "Minimize old emails in thread view" after "Dark mode for emails", with its description, on
    /// by default.
    /// </summary>
    [TestMethod]
    public void MinimizeOldEmailsSetting()
    {
        App.Navigate("NavSettings");

        AutomationElement toggle = App.Find("MinimizeOldEmails");
        AppDriver.WaitUntil(() => toggle.IsEnabled, AppDriver.DefaultTimeout, () => "The switch did not load.");
        Assert.AreEqual(ToggleState.On, toggle.Patterns.Toggle.Pattern.ToggleState.Value);
        Assert.AreEqual("Minimize old emails in thread view", toggle.Name);
        Assert.AreEqual("Minimize old emails in thread view", App.Find("MinimizeOldEmails.Header").Name);
        Assert.AreEqual("Shows older emails in a conversation as one line each. Click one to open it.", App.Find("MinimizeOldEmails.Description").Name);

        // The row comes right after Dark mode for emails. Off-screen rows have empty bounds, so both scroll in.
        AutomationElement dark = App.Find("Settings.DarkMail");
        dark.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        toggle.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        AppDriver.WaitUntil(() => !dark.BoundingRectangle.IsEmpty && !toggle.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
            () => $"Dark mode {dark.BoundingRectangle} or the switch {toggle.BoundingRectangle} is not on screen.");
        Assert.IsTrue(dark.BoundingRectangle.Top < toggle.BoundingRectangle.Top, $"The switch {toggle.BoundingRectangle} is not below Dark mode for emails {dark.BoundingRectangle}.");
    }

    /// <summary>
    /// The Composer group comes after the Mail group, before Notifications and background. Its row "Undo Send Timer"
    /// shows 5 seconds by default, and a new pick is kept in <c>app.json</c> and shows after a restart.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task UndoSendTimerSetting()
    {
        App.Navigate("NavSettings");
        AutomationElement timer = App.Find("UndoSendTimer");
        AppDriver.WaitUntil(() => timer.IsEnabled, AppDriver.DefaultTimeout, () => "The timer did not load.");
        Assert.AreEqual("Undo Send Timer", timer.Name);
        Assert.AreEqual("5 seconds", timer.AsComboBox().SelectedItem?.Text);
        CollectionAssert.AreEqual(
            (string[])["5 seconds", "10 seconds", "15 seconds", "30 seconds", "60 seconds"],
            timer.AsComboBox().Items.Select(item => item.Text).ToArray());
        timer.AsComboBox().Collapse();

        // Copy codes (the last row of Mail), the Composer header, then Notifications. Off-screen rows have empty bounds.
        AutomationElement copy   = App.Find("Settings.CopyCodes");
        AutomationElement header = App.Find("SettingsGroup_Composer");
        AutomationElement notify = App.Find("NotificationsEnabled");
        Assert.AreEqual("Composer", header.Name);
        // One scroll at a time: Copy codes scrolls only after Notifications is on screen (see DefaultFromSetting).
        notify.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        AppDriver.WaitUntil(() => !notify.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => $"Notifications {notify.BoundingRectangle} did not scroll into view.");
        copy.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        AppDriver.WaitUntil(() => !copy.BoundingRectangle.IsEmpty && !header.BoundingRectangle.IsEmpty && !notify.BoundingRectangle.IsEmpty,
            AppDriver.DefaultTimeout, () => $"Copy codes {copy.BoundingRectangle}, Composer {header.BoundingRectangle} or Notifications {notify.BoundingRectangle} is not on screen.");
        Assert.IsTrue(copy.BoundingRectangle.Top < header.BoundingRectangle.Top && header.BoundingRectangle.Top < timer.BoundingRectangle.Top
            && timer.BoundingRectangle.Top < notify.BoundingRectangle.Top,
            $"Copy codes {copy.BoundingRectangle}, Composer {header.BoundingRectangle}, timer {timer.BoundingRectangle}, Notifications {notify.BoundingRectangle}.");
        Assert.IsNotNull(App.MainWindow.FindFirstDescendant(cf => cf.ByName("Allows you to adjust the time to cancel emails before they’re sent.")),
            "The row has no description.");

        timer.AsComboBox().Select("30 seconds");
        AppDriver.WaitUntil(() => App.AppJson().Contains("\"undo_send_secs\":30", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => "app.json does not keep the timer.");

        _app = await App.RestartAsync();
        App.Find("Row_1_6");
        App.Navigate("NavSettings");
        timer = App.Find("UndoSendTimer");
        AppDriver.WaitUntil(() => timer.IsEnabled, AppDriver.DefaultTimeout, () => "The timer did not load.");
        Assert.AreEqual("30 seconds", timer.AsComboBox().SelectedItem?.Text);
    }

    /// <summary>
    /// The first row of Composer is "Send emails by default from", with its description, above "Undo Send Timer". Its
    /// items are "Last used", then each account by address (the seed accounts have no name), and "Last used" is picked
    /// by default. A pick is kept in <c>app.json</c>. Takes the screenshot at 1280 x 820.
    /// </summary>
    [TestMethod]
    public void DefaultFromSetting()
    {
        App.ResizeWindow((int)(1280 * _scale), (int)(820 * _scale));
        App.Navigate("NavSettings");
        AutomationElement from = App.Find("DefaultFrom");
        AppDriver.WaitUntil(() => from.IsEnabled, AppDriver.DefaultTimeout, () => "The setting did not load.");
        Assert.AreEqual("Send emails by default from", from.Name);
        Assert.AreEqual("Send emails by default from", App.Find("DefaultFrom.Header").Name);
        Assert.AreEqual("New emails come from this account. Replies come from the account that got the email.", App.Find("DefaultFrom.Description").Name);
        Assert.AreEqual("Last used", from.AsComboBox().SelectedItem?.Text);
        CollectionAssert.AreEqual(
            (string[])["Last used", "me@example.com", "work@example.com"],
            from.AsComboBox().Items.Select(item => item.Text).ToArray());
        from.AsComboBox().Collapse();

        // The Composer header, this row, then the timer. Off-screen rows have empty bounds.
        AutomationElement header = App.Find("SettingsGroup_Composer");
        AutomationElement timer  = App.Find("UndoSendTimer");
        // The timer scrolls into view first, and the header only after the timer is on screen: a second scroll that
        // starts before the first one ends brings the header in from below, so it lands at the bottom edge with the
        // rows under it out of view.
        timer.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        AppDriver.WaitUntil(() => !timer.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => $"The timer {timer.BoundingRectangle} did not scroll into view.");
        header.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        AppDriver.WaitUntil(() => !header.BoundingRectangle.IsEmpty && !from.BoundingRectangle.IsEmpty && !timer.BoundingRectangle.IsEmpty,
            AppDriver.DefaultTimeout, () => $"Composer {header.BoundingRectangle}, the row {from.BoundingRectangle} or the timer {timer.BoundingRectangle} is not on screen.");
        Assert.IsTrue(header.BoundingRectangle.Top < from.BoundingRectangle.Top && from.BoundingRectangle.Top < timer.BoundingRectangle.Top,
            $"Composer {header.BoundingRectangle}, the row {from.BoundingRectangle}, the timer {timer.BoundingRectangle}.");
        App.Screenshot("SettingsTests-default-from.png");

        from.AsComboBox().Select("work@example.com");
        AppDriver.WaitUntil(() => App.AppJson().Contains("\"default_from\":\"work@example.com\"", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => "app.json does not keep the account.");
    }

    /// <summary>
    /// Sign out asks first. Cancel keeps the account. Sign out of the last account shows the sign-in page.
    /// </summary>
    [TestMethod]
    public void SignOutReturnsToSignIn()
    {
        App.ExpandSetting("AccountExpander_1");
        App.ExpandSetting("AccountExpander_2");
        App.Find("SignOutButton_2").AsButton().Invoke();
        DialogButton("Sign out").Invoke();
        App.WaitForGone("AccountEmail_2");

        App.Find("SignOutButton_1").AsButton().Invoke();
        AutomationElement dialog = App.Find("SignOutDialog");
        AppDriver.WaitUntil(() => dialog.FindFirstDescendant(cf => cf.ByName(SignOutText)) is not null, AppDriver.DefaultTimeout,
            () => "The dialog does not say what Sign out removes.");
        DialogButton("Cancel").Invoke();
        App.WaitForGone("SignOutDialog");
        Assert.IsNull(App.TryFind("SignInButton"), "Cancel signed out.");

        // The button stays off until the dialog flow ends, which is a little after the dialog closes.
        Button signOut = App.Find("SignOutButton_1").AsButton();
        AppDriver.WaitUntil(() => signOut.IsEnabled, AppDriver.DefaultTimeout, () => "Sign out stays off after Cancel.");
        signOut.Invoke();
        DialogButton("Sign out").Invoke();

        App.Find("SignInButton");
        Assert.AreEqual("", App.Find("SignInEmail").AsTextBox().Text);
    }

    /// <summary>
    /// After a sign-out of the last account from Settings, the next sign-in shows the Smart Inbox, not Settings.
    /// </summary>
    [TestMethod]
    public void SignInAfterLastSignOutShowsSmartInbox()
    {
        foreach (uint account in (uint[])[2, 1])
        {
            App.ExpandSetting($"AccountExpander_{account}");
            Button signOut = App.Find($"SignOutButton_{account}").AsButton();
            AppDriver.WaitUntil(() => signOut.IsEnabled, AppDriver.DefaultTimeout, () => "Sign out is off.");
            signOut.Invoke();
            DialogButton("Sign out").Invoke();
            App.WaitForGone($"AccountEmail_{account}");
        }

        App.Find("SignInEmail").AsTextBox().Text = "me@example.com";
        App.Find("SignInPassword").Patterns.Value.Pattern.SetValue("abcdefghijklmnop");
        App.Find("SignInButton").AsButton().Invoke();

        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
        App.Find("SmartInboxList");
        Assert.IsNull(App.TryFind("GatekeeperToggle"), "Settings still shows.");
    }

    /// <summary>
    /// Settings has the side room of the list. In a wide and in a 1280 x 820 window the cards start 16 epx in from
    /// the scroller and end 16 epx before its right edge, and the title "Settings" starts on the edge of the list title
    /// ("Smart Inbox"). Takes the light and dark screenshots of Settings.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SettingsSpacingMatchesList()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            App.ResizeWindow((int)(1280 * _scale), (int)(820 * _scale));
            int island = App.WaitForSteadyBounds("Main.Island").Left;
            int list   = App.WaitForSteadyBounds("TopBar.Title").Left;
            App.Navigate("NavSettings");
            App.Find("GoogleSignInExpander");

            foreach (int width in (int[])[1800, 1280])
            {
                App.ResizeWindow((int)(width * _scale), (int)(820 * _scale));
                App.WaitForSteadyBounds("GoogleSignInExpander");
                Rectangle scroller = App.Find("Settings.Scroller").BoundingRectangle;
                Rectangle title    = App.Find("Settings.Title").BoundingRectangle;
                Rectangle header   = App.Find("Settings.Scroller").FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName("Google sign-in")))!.BoundingRectangle;
                Assert.AreEqual(title.Left, header.Left, _scale, $"{theme} {width}: the section header {header} is off the title edge {title}.");
                Assert.AreEqual(36, (title.Left - island) / _scale, 1.5, $"{theme} {width}: the title {title} is not 36 epx into the island at {island}.");
                foreach (string id in (string[])["AccountExpander_1", "GoogleSignInExpander"])
                {
                    Rectangle card = App.Find(id).BoundingRectangle;
                    string all     = $"{theme} {width}: {id} {card}, scroller {scroller}, title {title}, list title at {list}";
                    Assert.AreEqual(16, (card.Left - scroller.Left) / _scale, 1, $"The card does not start 16 epx in: {all}.");
                    Assert.AreEqual(16, (scroller.Right - card.Right) / _scale, 1, $"The card does not end 16 epx before the right edge: {all}.");
                    Assert.AreEqual(list, title.Left, _scale, $"The title is not on the edge of the list title: {all}.");
                }
            }

            App.Screenshot($"SettingsTests-r35-settings-{theme}.png");
        }
    }

    /// <summary>
    /// The settings scroller fills the island from border to border, so its scroll bar is at the island's right edge.
    /// </summary>
    [TestMethod]
    public void SettingsFillsIsland()
    {
        Rectangle island   = App.Find("Main.Island").BoundingRectangle;
        Rectangle scroller = App.Find("Settings.Scroller").BoundingRectangle;
        Assert.AreEqual(island.Width - (2 * _scale), scroller.Width, 1, $"The scroller {scroller} does not fill the island {island}.");
        Assert.AreEqual(island.Bottom - _scale, scroller.Bottom, 1, $"The scroller {scroller} does not reach the bottom of the island {island}.");
    }

    /// <summary>
    /// The chevron of an account expander has no hover fill of its own: with the pointer on the header away from the
    /// chevron and on the chevron, the header shows its hover fill, and a corner of the chevron box has the fill of the
    /// header left of the chevron. In light and dark.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ExpanderChevronHasNoOwnHover()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            double scale = DpiAware(() => App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0);
            App.Navigate("NavSettings");
            App.Find("AccountExpander_1");
            App.WaitForSteadyBounds("AccountExpander_1");
            App.EnsureForeground();

            string failure = DpiAware(() =>
            {
                Rectangle header = App.Find("AccountExpander_1").BoundingRectangle;
                int middle       = header.Top + (header.Height / 2);
                AppDriver.Hover(new Point(header.Left + (header.Width / 3), header.Top - (int)(40 * scale)));
                AppDriver.WaitForSteadyPixels(() => header);

                // The glyph: the strong ink in the right 80 DIPs of the header, on its middle line.
                int glyph = Glyph();
                if (glyph < 0)
                {
                    return "no chevron glyph in the header.";
                }

                // The fill of the header with the pointer away. A hovered header must differ from it.
                Color away;
                using (Bitmap still = Capture.Rectangle(header).Bitmap)
                {
                    away = still.GetPixel(glyph - (int)(40 * scale) - header.Left, middle - header.Top);
                }

                string result = "";
                foreach ((string place, Point point) in (ValueTuple<string, Point>[])[("the header", new Point(header.Left + (header.Width / 3), middle)), ("the chevron", new Point(glyph, middle))])
                {
                    AppDriver.Hover(point);
                    AppDriver.WaitForSteadyPixels(() => header);
                    if (place == "the chevron")
                    {
                        App.Screenshot($"SettingsTests-expander-hover-{theme}.png");
                    }

                    using Bitmap shot = Capture.Rectangle(header).Bitmap;
                    Color fill        = shot.GetPixel(glyph - (int)(40 * scale) - header.Left, middle - header.Top);
                    if (fill.ToArgb() == away.ToArgb())
                    {
                        result += $" Pointer on {place}: the header shows no hover fill ({fill}).";
                    }

                    int cornerX       = glyph - (int)(13 * scale) - header.Left;
                    int cornerY       = middle - (int)(13 * scale) - header.Top;
                    Color[] corner    = [.. Enumerable.Range(cornerX, 6).SelectMany(x => Enumerable.Range(cornerY, 6).Select(y => shot.GetPixel(x, y)))];
                    if (corner.FirstOrDefault(pixel => Math.Abs(pixel.R - fill.R) > 6 || Math.Abs(pixel.G - fill.G) > 6 || Math.Abs(pixel.B - fill.B) > 6) is { IsEmpty: false } other)
                    {
                        result += $" Pointer on {place}: the chevron box is {other}, the header is {fill}.";
                    }
                }

                return result;

                int Glyph()
                {
                    using Bitmap shot = Capture.Rectangle(header).Bitmap;
                    int y             = middle - header.Top;
                    int from          = shot.Width - (int)(80 * scale);
                    Color back        = shot.GetPixel(from, y);
                    var ink           = Enumerable.Range(from, shot.Width - from).Where(x =>
                    {
                        Color pixel = shot.GetPixel(x, y);
                        return Math.Abs(pixel.R - back.R) + Math.Abs(pixel.G - back.G) + Math.Abs(pixel.B - back.B) > 90;
                    }).ToList();
                    return ink.Count == 0 ? -1 : header.Left + (int)ink.Average();
                }
            });
            Assert.AreEqual("", failure, $"{theme}:{failure}");
        }
    }

    // Runs a check on a DPI-aware thread, so the bounds from UI Automation, the pointer and the screen capture all use
    // physical pixels.
    private static T DpiAware<T>(Func<T> check)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            return check();
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    /// <summary>
    /// The expander of an account holds its color and Sign out. Closed, they are not shown. Its header shows the
    /// address and the avatar.
    /// </summary>
    [TestMethod]
    public void AccountExpanderHoldsAccountOptions()
    {
        Assert.AreEqual("me@example.com", App.WaitForText("AccountEmail_1"));
        App.Find("AccountAvatar_1");
        Assert.IsNull(App.TryFind("AccountColor_1_0"), "The color shows in a closed expander.");
        Assert.IsNull(App.TryFind("SignOutButton_1"), "Sign out shows in a closed expander.");

        App.ExpandSetting("AccountExpander_1");
        WaitOnScreen("AccountColor_1_0");
        WaitOnScreen("SignOutButton_1");
        Assert.IsNull(App.TryFind("SignOutButton_2"), "The other account opened too.");

        App.Find("AccountExpander_1").Patterns.ExpandCollapse.Pattern.Collapse();
        App.WaitForGone("AccountColor_1_0");
        App.WaitForGone("SignOutButton_1");
    }

    /// <summary>
    /// A color change reads the accounts again. The expander of the account stays open.
    /// </summary>
    [TestMethod]
    public void ColorChangeKeepsExpanderOpen()
    {
        App.ExpandSetting("AccountExpander_1");
        App.Find("AccountColor_1_5").AsButton().Invoke();

        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_5")?.Properties.ItemStatus.ValueOrDefault == "Selected", AppDriver.DefaultTimeout,
            () => "The color did not change, or the expander closed.");
        Assert.AreEqual(ExpandCollapseState.Expanded, App.Find("AccountExpander_1").Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value);
    }

    /// <summary>
    /// A real click on a color plays no animation. For 600 ms after the click the open expander is the same
    /// element and keeps its height, and the check mark moves to the new color.
    /// </summary>
    [TestMethod]
    public void ColorPickDoesNotAnimate()
    {
        App.ExpandSetting("AccountExpander_1");
        WaitOnScreen("AccountColor_1_2");

        App.WaitForSteadyBounds("AccountExpander_1");
        AutomationElement expander = App.Find("AccountExpander_1");
        int[] runtimeId            = expander.Properties.RuntimeId.Value;
        int height                 = expander.BoundingRectangle.Height;
        Rectangle swatch           = App.Find("AccountColor_1_2").BoundingRectangle;

        App.Click(new Point(swatch.Left + (swatch.Width / 2), swatch.Top + (swatch.Height / 2)));
        List<string> series = Sample(600, () =>
        {
            AutomationElement? now = App.TryFind("AccountExpander_1");
            return now is null ? "gone" : $"{now.BoundingRectangle.Height}:{string.Join('.', now.Properties.RuntimeId.Value)}";
        });

        string first = $"{height}:{string.Join('.', runtimeId)}";
        Assert.IsTrue(series.All(sample => SameHeight(sample, first) && sample.EndsWith(first[first.IndexOf(':')..], StringComparison.Ordinal)),
            $"The expander changed after the color click. Before {first}; samples: {string.Join(", ", series)}.");
        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_2")?.Properties.ItemStatus.ValueOrDefault == "Selected", AppDriver.DefaultTimeout,
            () => "The 3rd color is not selected.");
        // A reload that is slower than the samples shows "Selected" only on a new card, so this check cannot miss it.
        Assert.AreEqual(string.Join('.', runtimeId), string.Join('.', App.Find("AccountExpander_1").Properties.RuntimeId.Value),
            "The card was made again after the color click.");
        Assert.IsTrue(string.IsNullOrEmpty(App.Find("AccountColor_1_0").Properties.ItemStatus.ValueOrDefault), "The old color is still selected.");
    }

    /// <summary>
    /// A color pick in one account card leaves a closed card closed, with the same height.
    /// </summary>
    [TestMethod]
    public void ColorPickKeepsOtherCardsClosed()
    {
        App.ExpandSetting("AccountExpander_1");
        WaitOnScreen("AccountColor_1_2");
        App.WaitForSteadyBounds("AccountExpander_2");
        AutomationElement other = App.Find("AccountExpander_2");
        Assert.AreEqual(ExpandCollapseState.Collapsed, other.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value);
        int height       = other.BoundingRectangle.Height;
        Rectangle swatch = App.Find("AccountColor_1_2").BoundingRectangle;

        App.Click(new Point(swatch.Left + (swatch.Width / 2), swatch.Top + (swatch.Height / 2)));
        List<string> series = Sample(600, () => App.TryFind("AccountExpander_2")?.BoundingRectangle.Height.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "gone");

        Assert.IsTrue(series.All(sample => int.TryParse(sample[(sample.IndexOf('=') + 1)..], out int now) && Math.Abs(now - height) <= 1),
            $"The closed card changed height. Before {height}; samples: {string.Join(", ", series)}.");
        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_2")?.Properties.ItemStatus.ValueOrDefault == "Selected", AppDriver.DefaultTimeout,
            () => "The 3rd color is not selected.");
        Assert.AreEqual(ExpandCollapseState.Collapsed, App.Find("AccountExpander_2").Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value,
            "The other card opened.");
    }

    // Reads a value about every 16 ms (a UIA read can take longer) for the given time. Each entry has the time in ms after the start.
    private static List<string> Sample(int milliseconds, Func<string> read)
    {
        List<string> series = [];
        var clock           = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            series.Add($"{clock.ElapsedMilliseconds}ms={read()}");

            // slopwatch-ignore: SW004 The samples are a time series about one frame apart; the time between them is the measurement.
            Thread.Sleep(16);
        }

        return series;
    }

    // True when a sample "<ms>ms=<height>:<id>" has the height of "<height>:<id>", ±1.
    private static bool SameHeight(string sample, string first)
    {
        string value = sample[(sample.IndexOf('=') + 1)..];
        return int.TryParse(value.Split(':')[0], out int now) && Math.Abs(now - int.Parse(first.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture)) <= 1;
    }

    /// <summary>
    /// The Google client is in the Google sign-in expander.
    /// </summary>
    [TestMethod]
    public void GoogleSignInInExpander()
    {
        App.Find("GoogleSignInExpander");
        Assert.IsNull(App.TryFind("GoogleClientId"), "The client ID shows in a closed expander.");

        App.ExpandSetting("GoogleSignInExpander");

        WaitOnScreen("GoogleClientId");
        App.Find("GoogleSave");
    }

    /// <summary>
    /// A switch is only its track: no On or Off text, and its right edge 16 px in from the right edge of its card, as
    /// the other controls. Takes the light and dark screenshots of Settings.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SwitchesHaveNoOnOffText()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            App.ResizeWindow((int)(1280 * _scale), (int)(820 * _scale));
            App.Navigate("NavSettings");

            AutomationElement toggle = App.Find("GatekeeperToggle");
            AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On, AppDriver.DefaultTimeout,
                () => "The switch does not show the Gatekeeper as on.");
            string[] texts = [.. toggle.FindAllDescendants().Select(element => element.Name)];
            Assert.IsFalse(texts.Contains("On") || texts.Contains("Off"), $"The switch has On/Off text: {string.Join(", ", texts)}.");

            // The card has a 1 px border inside its bounds, then 16 px of padding. The switch can be under the fold.
            toggle.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            AppDriver.WaitUntil(() => !toggle.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => "The Gatekeeper switch is not on screen.");
            Rectangle card = App.Find("GoogleSignInExpander").BoundingRectangle;
            Assert.AreEqual(card.Right - (17 * _scale), toggle.BoundingRectangle.Right, 1, $"The switch {toggle.BoundingRectangle} is not 16 px in from the card {card}.");
            Assert.AreEqual(40 * _scale, toggle.BoundingRectangle.Width, 1, $"The switch {toggle.BoundingRectangle} is not 40 px wide.");

            App.ExpandSetting("AccountExpander_1");
            App.Screenshot($"SettingsTests-switches-{theme}.png");
            App.Find("Settings.Scroller").Patterns.Scroll.Pattern.SetScrollPercent(-1, 100);
            App.Screenshot($"SettingsTests-settings-{theme}-end.png");
        }
    }

    // Waits until the control is on screen: an expander opens with an animation.
    private void WaitOnScreen(string automationId) =>
        AppDriver.WaitUntil(() => App.TryFind(automationId)?.Properties.IsOffscreen.ValueOrDefault == false, AppDriver.DefaultTimeout,
            () => $"{automationId} is not on screen.");

    // Finds a button of the sign-out dialog by its text.
    private Button DialogButton(string name)
    {
        AutomationElement dialog  = App.Find("SignOutDialog");
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name)))) is not null,
            AppDriver.DefaultTimeout, () => $"The dialog has no '{name}' button.");
        return button!.AsButton();
    }
}
