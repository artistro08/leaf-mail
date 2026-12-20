using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Two Gmail accounts in one window, driven in the real app on the seeded mailboxes.
/// </summary>
/// <remarks>
/// <para>
/// The seed signs in account 1 <c>me@example.com</c> and account 2 <c>work@example.com</c>. A row has the AutomationId
/// <c>Row_&lt;account&gt;_&lt;id&gt;</c>, because the ids of the two accounts collide.
/// </para>
/// <para>
/// Account 2 has message 1 "Budget draft" (People, thread 101), message 2 "Build failed" (Notifications, thread 102)
/// and message 3 "Site launch" (archived, label Work/Clients, thread 103). Account 1 has the same thread ids: thread 101
/// is the pinned "Lunch plans" of Alice, with row 2.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class AccountTests
{
    private const string Work = "work@example.com";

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
    /// The Smart Inbox merges both accounts. Each row has the ring of its account around the avatar, with the address
    /// as its name and the color as its status.
    /// </summary>
    [TestMethod]
    public void UnifiedInboxShowsBothAccounts()
    {
        Start();

        App.Find("Row_2_1");
        Assert.AreEqual("me@example.com", App.Find("AvatarRing_1_6").Properties.Name.ValueOrDefault);
        Assert.AreEqual(Work, App.Find("AvatarRing_2_1").Properties.Name.ValueOrDefault);
        Assert.AreEqual("Blue", App.Find("AvatarRing_1_6").Properties.ItemStatus.ValueOrDefault);
        Assert.AreEqual("Teal", App.Find("AvatarRing_2_1").Properties.ItemStatus.ValueOrDefault);
    }

    /// <summary>
    /// The open email shows the ring of its account around the sender avatar, as its list row does: the
    /// address as its name, the color as its status, and the avatar stays on the text edge inside it.
    /// </summary>
    [TestMethod]
    public void MessageViewShowsAccountRing()
    {
        Start();
        foreach ((string row, string message, string email, string color) in (ValueTuple<string, string, string, string>[])[
            ("Row_1_6", "6", "me@example.com", "Blue"), ("Row_2_1", "1", Work, "Teal")])
        {
            App.Find(row).Patterns.SelectionItem.Pattern.Select();
            App.Find("ReaderMessage_" + message);
            AutomationElement ring = App.Find("MessageRing_" + message);
            Assert.AreEqual(email, ring.Properties.Name.ValueOrDefault, $"{row}: the ring does not name the account.");
            Assert.AreEqual(color, ring.Properties.ItemStatus.ValueOrDefault, $"{row}: the ring has not the color of the account.");
            System.Drawing.Rectangle avatar = App.Find("MessageAvatar_" + message).BoundingRectangle;
            System.Drawing.Rectangle box    = ring.BoundingRectangle;
            Assert.AreEqual(avatar.Left + (avatar.Width / 2.0), box.Left + (box.Width / 2.0), 1.5, $"{row}: the ring {box} is not around the avatar {avatar}.");
            Assert.AreEqual(avatar.Top + (avatar.Height / 2.0), box.Top + (box.Height / 2.0), 1.5, $"{row}: the ring {box} is not around the avatar {avatar}.");
            Assert.IsTrue(box.Width > avatar.Width, $"{row}: the ring {box} is not outside the avatar {avatar}.");
        }
    }

    /// <summary>
    /// A color picked in Settings is the new ring color of the rows of the account.
    /// </summary>
    [TestMethod]
    public void AvatarRingUsesAccountColor()
    {
        Start();
        Assert.AreEqual("Blue", App.Find("AvatarRing_1_6").Properties.ItemStatus.ValueOrDefault);

        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        AutomationElement green = App.Find("AccountColor_1_5");
        Assert.AreEqual("Green", green.Properties.Name.ValueOrDefault);
        green.Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_5")?.Properties.ItemStatus.ValueOrDefault == "Selected", AppDriver.DefaultTimeout,
            () => "The swatch is not selected.");
        App.Navigate("NavSmart");

        AppDriver.WaitUntil(() => App.TryFind("AvatarRing_1_6")?.Properties.ItemStatus.ValueOrDefault == "Green", AppDriver.DefaultTimeout,
            () => "The ring did not take the new color.");
        Assert.AreEqual("Teal", App.Find("AvatarRing_2_1").Properties.ItemStatus.ValueOrDefault);
    }

    /// <summary>
    /// A color picked with the real mouse, without the reload of the settings cards, still paints the ring of
    /// the account in the sidebar and in the list (pixel ±12 per channel). Row 1_2 (Alice, Pinned) is in view at the
    /// start size; 1_6 is under the fold.
    /// </summary>
    [TestMethod]
    public void ColorPickStillUpdatesRings()
    {
        Start();

        // Baseline: no purple in the row or the sidebar item before the pick (the ring is Blue), so a ring that does
        // not change fails the checks at the end.
        System.Drawing.Color purple = System.Drawing.Color.FromArgb(0x93, 0x33, 0xEA);
        App.OpenPane();
        App.WaitForSteadyBounds("NavAccount_1");
        Assert.AreNotEqual("", HasColor(() => App.Find("Row_1_2"), purple), "The row shows purple before the pick.");
        Assert.AreNotEqual("", HasColor(() => App.FindNav("NavAccount_1"), purple), "The sidebar item shows purple before the pick.");

        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_2")?.Properties.IsOffscreen.ValueOrDefault == false, AppDriver.DefaultTimeout,
            () => "The colors are not on screen.");
        System.Drawing.Rectangle swatch = App.WaitForSteadyBounds("AccountColor_1_2");
        App.Click(new System.Drawing.Point(swatch.Left + (swatch.Width / 2), swatch.Top + (swatch.Height / 2)));
        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_2")?.Properties.ItemStatus.ValueOrDefault == "Selected", AppDriver.DefaultTimeout,
            () => "The swatch is not selected.");

        App.Navigate("NavSmart");
        AppDriver.WaitUntil(() => App.TryFind("AvatarRing_1_6")?.Properties.ItemStatus.ValueOrDefault == "Purple", AppDriver.DefaultTimeout,
            () => "The list ring did not take the new color.");

        string miss = "";
        AppDriver.WaitUntil(() => (miss = HasColor(() => App.Find("Row_1_2"), purple)) == "", AppDriver.DefaultTimeout, () => $"The list ring is not purple on screen. {miss}");
        App.OpenPane();
        AppDriver.WaitUntil(() => (miss = HasColor(() => App.FindNav("NavAccount_1"), purple)) == "", AppDriver.DefaultTimeout, () => $"The sidebar ring is not purple on screen. {miss}");
    }

    // Purple of the palette is #9333EA. Gives "" when a pixel in the area is within 12 per channel of the color, else
    // the nearest pixel. The bounds are read per monitor DPI aware, so they match the capture.
    private static string HasColor(Func<AutomationElement> element, System.Drawing.Color color) => AppDriver.DpiAware(() =>
    {
        System.Drawing.Rectangle area                 = element().BoundingRectangle;
        using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(area);
        System.Drawing.Bitmap pixels                  = image.Bitmap;
        (int distance, System.Drawing.Color pixel) nearest = (int.MaxValue, System.Drawing.Color.Empty);
        for (int x = 0; x < pixels.Width; x++)
        {
            for (int y = 0; y < pixels.Height; y++)
            {
                System.Drawing.Color pixel = pixels.GetPixel(x, y);
                int distance               = Math.Max(Math.Abs(pixel.R - color.R), Math.Max(Math.Abs(pixel.G - color.G), Math.Abs(pixel.B - color.B)));
                if (distance < nearest.distance)
                {
                    nearest = (distance, pixel);
                }
            }
        }

        return nearest.distance <= 12 ? "" : $"In {area}, the nearest pixel is {nearest.pixel}.";
    });

    /// <summary>
    /// A real click on All accounts shows the mail of both accounts again after a filter.
    /// </summary>
    [TestMethod]
    public void AllAccountsButtonShowsAllAccounts()
    {
        Start();

        Click("NavAccount_2");
        App.WaitForGone("Row_1_6");
        App.Find("Row_2_1");

        Click("NavAccountAll");

        App.Find("Row_1_6");
        App.Find("Row_2_1");
    }

    /// <summary>
    /// The closed rail shows only the views and an account button. Its menu lists All accounts and each account, and
    /// an account filters the list.
    /// </summary>
    [TestMethod]
    public void AccountMenuOnRailFiltersList()
    {
        Start();
        App.ClosePane();
        Assert.IsNull(App.TryFind("NavAccount_2"), "The closed rail shows the account items.");
        Assert.IsNull(App.TryFind("NavLabel_Blocked"), "The closed rail shows the label items.");

        Click("NavAccountMenu");
        App.Find("AccountMenu_2").Patterns.Toggle.Pattern.Toggle();
        App.WaitForGone("Row_1_6");
        App.Find("Row_2_1");

        // The menu closes with an animation. A click before it is gone can close it instead of open it again.
        App.WaitForGone("AccountMenu_2");
        Click("NavAccountMenu");
        AppDriver.WaitUntil(() => App.TryFind("AccountMenu_2")?.Patterns.Toggle.Pattern.ToggleState.Value == FlaUI.Core.Definitions.ToggleState.On,
            AppDriver.DefaultTimeout, () => "The menu does not mark the filter.");
        App.Find("AccountMenu_All").Patterns.Toggle.Pattern.Toggle();
        App.Find("Row_1_6");
        App.Find("Row_2_1");
    }

    /// <summary>
    /// At the size of a new window, every account item shows in the sidebar without a scroll.
    /// </summary>
    [TestMethod]
    public void SidebarShowsEveryAccountWithoutScroll()
    {
        Start();
        App.FindNav("NavLabel_Work/Clients");

        AutomationElement last     = App.FindNav("NavAccount_2");
        AutomationElement settings = App.Find("NavSettings");
        Assert.IsFalse(last.Properties.IsOffscreen.ValueOrDefault, "The last account is off screen.");
        Assert.IsTrue(last.BoundingRectangle.Bottom <= settings.BoundingRectangle.Top, $"The last account {last.BoundingRectangle} is below Settings {settings.BoundingRectangle}.");
    }

    /// <summary>
    /// With 25 more labels at the size of a new window, the Accounts section shows above Labels, on screen.
    /// </summary>
    [TestMethod]
    public void SidebarShowsAccountsAboveManyLabels()
    {
        Start("--seed-labels", "25");
        App.FindNav("NavLabel_Extra 25");

        AutomationElement settings = App.Find("NavSettings");
        foreach (string id in (string[])["NavAccountAll", "NavAccount_1", "NavAccount_2"])
        {
            AutomationElement item = App.Find(id);
            Assert.IsFalse(item.Properties.IsOffscreen.ValueOrDefault, $"{id} is off screen.");
            Assert.IsTrue(item.BoundingRectangle.Bottom <= settings.BoundingRectangle.Top, $"{id} {item.BoundingRectangle} is below Settings.");
        }

        Assert.IsTrue(App.FindNav("NavAccount_2").BoundingRectangle.Top < App.FindNav("NavLabel_Extra 01").BoundingRectangle.Top, "Accounts is not above Labels.");
    }

    /// <summary>
    /// All accounts shows as the active filter until an account is picked, and again after a click on it.
    /// </summary>
    [TestMethod]
    public void AllAccountsShowsAsActiveFilter()
    {
        Start();
        WaitForStatus("NavAccountAll", "Selected filter");
        Assert.AreEqual("", App.FindNav("NavAccount_2").Properties.ItemStatus.ValueOrDefault ?? "");

        Click("NavAccount_2");
        WaitForStatus("NavAccount_2", "Selected filter");
        WaitForStatus("NavAccountAll", "");

        Click("NavAccountAll");
        WaitForStatus("NavAccountAll", "Selected filter");
        WaitForStatus("NavAccount_2", "");
    }

    private void WaitForStatus(string id, string status)
    {
        App.OpenPane();
        AppDriver.WaitUntil(() => (App.TryFind(id)?.Properties.ItemStatus.ValueOrDefault ?? "") == status, AppDriver.DefaultTimeout,
            () => $"{id} does not have the status '{status}'.");
    }

    /// <summary>
    /// An account in the sidebar filters the list and the labels. The filter stays while the view changes. All
    /// accounts shows both again.
    /// </summary>
    [TestMethod]
    public void AccountNavFiltersList()
    {
        Start();

        // The rail shows the headers only while the pane is open.
        App.OpenPane();
        App.Find("HeaderText", "Accounts");
        App.FindNav("NavAccountAll");
        Assert.AreEqual("me@example.com", App.FindNav("NavAccount_1").Properties.Name.ValueOrDefault);

        App.Navigate("NavAccount_2");

        App.WaitForGone("Row_1_6");
        App.Find("Row_2_1");
        App.OpenPane();
        App.WaitForGone("NavLabel_Blocked");

        App.Navigate("NavLabel_Work/Clients");
        WaitForTitle("Work/Clients");
        App.Find("Row_2_3");
        Assert.IsNull(App.TryFind("Row_1_14"), "The label view shows mail of account 1.");

        App.Navigate("NavAccountAll");

        App.Find("Row_1_14");
        App.Find("Row_2_3");
        App.FindNav("NavLabel_Blocked");
    }

    /// <summary>
    /// Add account shows sign-in with Cancel. Cancel goes back to Settings. A sign-in adds the account to Settings and
    /// to the sidebar.
    /// </summary>
    [TestMethod]
    public void AddAccountShowsSignInThenReturns()
    {
        Start();
        App.Navigate("NavSettings");

        App.Find("AddAccountButton").AsButton().Invoke();
        Assert.AreEqual("", App.Find("SignInEmail").AsTextBox().Text);
        App.Find("SignInCancel").AsButton().Invoke();

        App.WaitForGone("SignInButton");
        Assert.AreEqual(Work, App.WaitForText("AccountEmail_2"));

        App.Find("AddAccountButton").AsButton().Invoke();
        SignIn("third@example.com");

        Assert.AreEqual("third@example.com", App.WaitForText("AccountEmail_3"));
        App.FindNav("NavAccount_3");
    }

    /// <summary>
    /// A reply goes out from the account that got the mail. A new message comes from the selected account, or from
    /// the first account in All accounts.
    /// </summary>
    [TestMethod]
    public void ReplyPicksReceivingAccount()
    {
        Start();

        Open("Row_2_1");
        App.Find("TopBar.Reply").AsButton().Invoke();
        AutomationElement from = App.Find("ComposeFrom");
        WaitForFrom(Work);
        Assert.IsFalse(from.IsEnabled, "A reply can change its account.");
        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeFrom");

        // Compose shows in the top bar while no thread is open.
        App.Navigate("NavDone");
        App.WaitForGone("ReaderSubject");
        App.Find("TopBar.Compose").AsButton().Invoke();
        WaitForFrom("me@example.com");
        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeFrom");

        App.Navigate("NavAccount_2");
        App.WaitForGone("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        WaitForFrom(Work);
        Assert.IsTrue(App.Find("ComposeFrom").IsEnabled, "A new message cannot change its account.");
    }

    /// <summary>
    /// A new message sends from the account picked in From: <c>--send-ok</c> writes the message to the folder of the
    /// account that sent it.
    /// </summary>
    [TestMethod]
    public void NewMessageSendsFromPickedAccount()
    {
        Start("--send-ok");

        App.Find("TopBar.Compose").AsButton().Invoke();
        WaitForFrom("me@example.com");
        App.Find("ComposeFrom").AsComboBox().Select(Work);
        WaitForFrom(Work);

        App.Find("ComposeTo").AsTextBox().Text = "carol@example.com";
        App.Find("SendButton").AsButton().Invoke();

        WaitForSentFrom(2);
    }

    /// <summary>
    /// Signing out account 1 while a draft from account 2 is open does not move the draft to another account.
    /// </summary>
    [TestMethod]
    public void DraftKeepsAccountWhenLowerAccountSignsOut()
    {
        Start("--send-ok");

        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeFrom").AsComboBox().Select(Work);
        WaitForFrom(Work);
        App.Find("ComposeTo").AsTextBox().Text = "carol@example.com";

        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        App.Find("SignOutButton_1").AsButton().Invoke();
        DialogButton("Sign out").Invoke();
        App.WaitForGone("AccountEmail_1");
        App.Navigate("NavSmart");

        App.Find("SendButton").AsButton().Invoke();

        WaitForSentFrom(2);
    }

    // Waits until account `account` sent the message (sent.eml in its folder), and checks that account 1 sent nothing
    // when another account sent it.
    private void WaitForSentFrom(uint account)
    {
        string file = Path.Combine(App.DataDir, "accounts", account.ToString(System.Globalization.CultureInfo.InvariantCulture), "sent.eml");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => $"Account {account} sent nothing.");
        Assert.IsFalse(account != 1 && File.Exists(Path.Combine(App.DataDir, "accounts", "1", "sent.eml")), "Account 1 sent the message.");
    }

    /// <summary>
    /// Sign out of account 2 asks with its address, then removes only its mail. The rings go with the second account.
    /// </summary>
    [TestMethod]
    public void SignOutOneAccountKeepsOther()
    {
        Start();
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_2");

        App.Find("SignOutButton_2").AsButton().Invoke();
        AutomationElement dialog = App.Find("SignOutDialog");
        AppDriver.WaitUntil(() => dialog.FindFirstDescendant(cf => cf.ByName($"Sign out of {Work}?")) is not null, AppDriver.DefaultTimeout,
            () => "The dialog does not name the address.");
        DialogButton("Sign out").Invoke();

        App.WaitForGone("AccountEmail_2");
        Assert.AreEqual("me@example.com", App.WaitForText("AccountEmail_1"));
        App.OpenPane();
        App.WaitForGone("NavAccount_2");

        App.Navigate("NavSmart");
        App.Find("Row_1_6");
        Assert.IsNull(App.TryFind("Row_2_1"), "The mail of account 2 still shows.");
        Assert.IsNull(App.TryFind("AvatarRing_1_6"), "A row shows the account ring with one account.");
    }

    /// <summary>
    /// A sync error shows only as the error InfoBar at the top of the list, with the existing text and Sign in again.
    /// </summary>
    [TestMethod]
    public void SyncErrorShowsInfoBar()
    {
        Start("--auth-error", "2");

        AutomationElement bar = App.Find("SyncErrorBar");
        Assert.IsFalse(bar.IsOffscreen, "The error bar is not open.");
        Assert.AreEqual($"{Work}: That app password didn't work.", App.WaitForText("SyncErrorBar"));
        Assert.AreEqual("Sign in again", bar.FindFirstDescendant(cf => cf.ByAutomationId("SignInAgainButton_2"))?.Name);
        Assert.IsNull(App.TryFind("SyncStatus"), "The status line still shows.");
    }

    /// <summary>
    /// Two failing accounts: the first line is the message of the error bar, and each account has its own Sign in again.
    /// </summary>
    [TestMethod]
    public void EachFailingAccountHasSignInAgain()
    {
        Start("--auth-error", "1,2");

        AppDriver.WaitUntil(() => App.TryFind("SyncError_2") is not null, AppDriver.DefaultTimeout, () => "The second error does not show.");
        Assert.AreEqual($"{Work}: That app password didn't work.", App.Find("SyncError_2").Name);
        StringAssert.StartsWith(App.Find("SyncErrorBar").Name, "me@example.com: That app password didn't work.");
        Assert.AreEqual("Sign in again", App.Find("SignInAgainButton_1").Name);
        Assert.AreEqual("Sign in again", App.Find("SignInAgainButton_2").Name);
        App.EnsureForeground();
        App.Screenshot("AccountTests-sync-error.png");

        App.Find("SignInAgainButton_2").AsButton().Invoke();
        Assert.AreEqual(Work, App.Find("SignInEmail").AsTextBox().Text);
    }

    /// <summary>
    /// An event of account 2 that is not a sync state, such as a photo, keeps its sync error in the error bar.
    /// </summary>
    [TestMethod]
    public void OtherEventKeepsSyncError()
    {
        Start("--auth-error", "2", "--photo-event", "2");

        Assert.AreEqual($"{Work}: That app password didn't work.", App.WaitForText("SyncErrorBar"));
        AppDriver.AssertHolds(() => App.TryFind("SyncErrorBar")?.Name == $"{Work}: That app password didn't work.", TimeSpan.FromSeconds(1.5), () => "The photo event cleared the error.");
    }

    /// <summary>
    /// A failed login of account 2 names the account in the status. Its Sign in again fills its address and refuses
    /// another address.
    /// </summary>
    [TestMethod]
    public void AuthErrorNamesAccount()
    {
        Start("--auth-error", "2");

        string error = App.WaitForText("SyncErrorBar");
        Assert.AreEqual($"{Work}: That app password didn't work.", error);
        Assert.IsFalse(error.Contains("me@example.com", StringComparison.Ordinal), "Account 1 shows an error.");

        App.Find("SignInAgainButton_2").AsButton().Invoke();
        Assert.AreEqual(Work, App.Find("SignInEmail").AsTextBox().Text);

        App.Find("SignInEmail").AsTextBox().Text = "other@example.com";
        App.Find("SignInPassword").Patterns.Value.Pattern.SetValue("abcdefghijklmnop");
        App.Find("SignInButton").AsButton().Invoke();
        Assert.AreEqual("To add another account, use Add account in Settings.", App.WaitForText("SignInError"));

        App.Find("SignInCancel").AsButton().Invoke();
        App.Find("Row_2_1");
    }

    /// <summary>
    /// Rows of two accounts with the same ids open and change only their own mail.
    /// </summary>
    [TestMethod]
    public void CollidingIdsOpenAndActOnTheirOwnAccount()
    {
        Start();

        // Both rows are thread 101 of their account.
        Open("Row_1_2");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault == "Lunch plans", AppDriver.DefaultTimeout,
            () => "The reader does not show Lunch plans.");
        Open("Row_2_1");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault == "Budget draft", AppDriver.DefaultTimeout,
            () => "The reader does not show the Budget draft of account 2.");

        App.Find("TopBar.Done").AsButton().Invoke();

        App.WaitForGone("Row_2_1");
        App.Find("Row_1_2");
        App.Navigate("NavDone");
        WaitForTitle("Done");
        App.Find("Row_2_1");
        Assert.IsNull(App.TryFind("Row_1_2"), "Done shows Lunch plans of account 1.");
    }

    /// <summary>
    /// An account folder whose store does not open shows its error and Remove in Settings. Remove deletes it, and the
    /// working account stays.
    /// </summary>
    [TestMethod]
    public void BrokenAccountShowsErrorAndRemove()
    {
        _app = AppDriver.Start(prepare: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, "accounts", "1"));
            File.WriteAllText(Path.Combine(dir, "accounts", "1", "mail.db"), "not a database");
        });

        // The broken folder is not an account, so the first sign-in shows, and the new account gets number 2.
        SignIn("me@example.com");
        App.Find("SmartInboxList");
        App.Navigate("NavSettings");

        Assert.AreEqual("me@example.com", App.WaitForText("AccountEmail_2"));
        App.WaitForText("AccountError_1");
        App.ExpandSetting("AccountExpander_1");
        Assert.AreEqual("Remove", App.Find("SignOutButton_1").Properties.Name.ValueOrDefault);
        App.OpenPane();
        Assert.IsNull(App.TryFind("NavAccount_1"), "The broken account shows in the sidebar.");

        App.Find("SignOutButton_1").AsButton().Invoke();
        DialogButton("Remove").Invoke();

        App.WaitForGone("AccountError_1");
        Assert.AreEqual("me@example.com", App.WaitForText("AccountEmail_2"));
        AppDriver.WaitUntil(() => !Directory.Exists(Path.Combine(App.DataDir, "accounts", "1")), AppDriver.DefaultTimeout,
            () => "Remove kept the folder.");
    }

    private void Start(params string[] args)
    {
        _app = AppDriver.Start(seed: true, args: args);
        App.Find("Row_1_6");
    }

    private void Open(string rowId) => App.Find(rowId).Patterns.SelectionItem.Pattern.Select();

    private void WaitForTitle(string title) =>
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Properties.Name.ValueOrDefault == title, AppDriver.DefaultTimeout,
            () => $"The list title is not '{title}'.");

    // The selected item of the From picker.
    private void WaitForFrom(string email, string fromId = "ComposeFrom")
    {
        string shown = "";
        AppDriver.WaitUntil(() =>
        {
            AutomationElement[] selected = App.Find(fromId).Patterns.Selection.Pattern.Selection.ValueOrDefault ?? [];
            shown = selected.Length > 0 ? selected[0].Name : "";
            return shown == email;
        }, AppDriver.DefaultTimeout, () => $"From shows '{shown}', not '{email}'.");
    }

    private void SignIn(string email)
    {
        App.Find("SignInEmail").AsTextBox().Text = email;
        App.Find("SignInPassword").Patterns.Value.Pattern.SetValue("abcdefghijklmnop");
        App.Find("SignInButton").AsButton().Invoke();
    }

    // Clicks the middle of a navigation item with the real mouse, as a person does.
    private void Click(string navId)
    {
        System.Drawing.Rectangle bounds = App.FindNav(navId).BoundingRectangle;
        FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)));
    }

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
