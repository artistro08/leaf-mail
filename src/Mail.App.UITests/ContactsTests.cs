using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Google contacts, photos and address suggestions, driven in the real app on the seeded mailbox. The app sends the
/// sign-in, the People API and the photo lookups to a <see cref="FakeGoogle"/> on 127.0.0.1, never to a real server.
/// </summary>
/// <remarks>
/// Row 6 is the thread of Carol White (<c>carol@example.com</c>). The seed has two accounts, so each row avatar has
/// the ring of its account.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ContactsTests : IDisposable
{
    private FakeGoogle? _google;
    private AppDriver? _app;

    private AppDriver App => _app!;

    private FakeGoogle Google => _google!;

    /// <summary>
    /// Starts the fake Google server. Each test then starts the app.
    /// </summary>
    [TestInitialize]
    public void StartServer() => _google = new FakeGoogle();

    /// <summary>
    /// Quits the app, also after a failed test.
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
    /// Stops the fake server after the app quit.
    /// </summary>
    public void Dispose() => _google?.Dispose();

    /// <summary>
    /// A row shows the photo of the sender in place of the initials, inside the ring of its account.
    /// </summary>
    [TestMethod]
    public void RowAvatarShowsPhoto()
    {
        StartApp(connect: false);
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        WaitForStatus("Avatar_1_6", "Photo");

        System.Drawing.Rectangle avatar = App.Find("Avatar_1_6").BoundingRectangle;
        System.Drawing.Rectangle ring   = App.Find("AvatarRing_1_6").BoundingRectangle;
        Assert.IsTrue(ring.Contains(avatar), $"The photo {avatar} is not inside the ring {ring}.");
        Assert.IsTrue(avatar.Width < ring.Width, $"The photo {avatar} covers the ring {ring}.");
    }

    /// <summary>
    /// A Gatekeeper new-sender card shows the photo of the sender in place of the initials.
    /// </summary>
    [TestMethod]
    public void GatekeeperCardShowsPhoto()
    {
        StartApp(connect: false);
        App.Find("GkCard_1_11");
        WaitForStatus("GkAvatar_1_11", "Photo");
        App.Screenshot("task-5-gatekeeper-photos.png");
    }

    /// <summary>
    /// A 512 x 512 photo fills the avatar centered, so the middle of the avatar shows the middle of the
    /// photo (magenta), on a row and on a bundle chip.
    /// </summary>
    [TestMethod]
    public void BigPhotoFillsAvatarCentered()
    {
        Google.BigPhoto.Add("carol@example.com");
        Google.BigPhoto.Add("no-reply@bank.example");
        StartApp(connect: false);
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        WaitForStatus("Avatar_1_6", "Photo");
        WaitForMagentaCenter("Avatar_1_6");

        App.Find("Bundle_notifications").Patterns.ScrollItem.Pattern.ScrollIntoView();
        WaitForMagentaCenter("BundleChipPhoto_no-reply@bank.example");
        App.Screenshot("task-5-avatars-centered.png");
    }

    /// <summary>
    /// A Gatekeeper card of a sender with no photo keeps the initials.
    /// </summary>
    [TestMethod]
    public void GatekeeperCardWithoutPhotoShowsInitials()
    {
        Google.NoPhoto.Add("sam@newcorp.example");
        StartApp(connect: false);
        App.Find("GkCard_1_11");
        string lookup = "GET /gravatar/" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("sam@newcorp.example"u8));
        AppDriver.WaitUntil(() => Google.Requests.Any(request => request.StartsWith(lookup, StringComparison.Ordinal)), AppDriver.DefaultTimeout,
            () => "The app did not look up Sam.");
        AppDriver.AssertHolds(() => App.Find("GkAvatar_1_11").Properties.ItemStatus.Value == "Initials", TimeSpan.FromSeconds(1),
            () => $"The avatar of Sam shows '{App.Find("GkAvatar_1_11").Properties.ItemStatus.Value}', not the initials.");
    }

    /// <summary>
    /// An SVG photo with a width and a height but no viewBox fills the avatar centered, as a PNG does.
    /// </summary>
    [TestMethod]
    public void SvgWithoutViewBoxFillsAvatar()
    {
        Google.BigSvg.Add("carol@example.com");
        StartApp(connect: false);
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        WaitForStatus("Avatar_1_6", "Photo");
        WaitForMagentaCenter("Avatar_1_6");
        App.Screenshot("task-5-avatar-svg-no-viewbox.png");
    }

    /// <summary>
    /// The resize sweep of the Smart Inbox (the freeze of the installed build) with photos on, so the chips of the cards
    /// and of the bundle change width while their photos come in.
    /// </summary>
    [TestMethod]
    public void SmartInboxResizeSweepWithPhotos()
    {
        _app = AppDriver.Start(true, null, "--google", Google.BaseUrl, "--seed-notifications", "12");
        LayoutTests.ResizeSweep(App);
    }

    // Waits until the pixel at the middle of an avatar is the magenta middle of the big photo.
    private void WaitForMagentaCenter(string automationId)
    {
        System.Drawing.Color middle = System.Drawing.Color.Empty;
        AppDriver.WaitUntil(() =>
        {
            middle = DpiAware(() =>
            {
                System.Drawing.Rectangle box = App.Find(automationId).BoundingRectangle;
                using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(box);
                return image.Bitmap.GetPixel(box.Width / 2, box.Height / 2);
            });
            return middle.R > 200 && middle.G < 60 && middle.B > 200;
        }, AppDriver.DefaultTimeout, () => $"The middle of {automationId} is {middle}, not magenta.");
    }

    /// <summary>
    /// The sender chips of the Notifications bundle row show the photo of each sender. Build Bot has no photo,
    /// so its chip keeps the initial.
    /// </summary>
    [TestMethod]
    public void BundleChipsShowPhotos()
    {
        Google.NoPhoto.Add("ci@build.example");
        StartApp(connect: false);
        App.Find("Bundle_notifications").Patterns.ScrollItem.Pattern.ScrollIntoView();
        const string bank = "BundleChipPhoto_no-reply@bank.example";
        AppDriver.WaitUntil(() => App.TryFind(bank) is not null, AppDriver.DefaultTimeout, () => "The chip of the Bank shows no photo.");
        string build = "GET /gravatar/" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("ci@build.example"u8));
        AppDriver.WaitUntil(() => Google.Requests.Any(request => request.StartsWith(build, StringComparison.Ordinal)), AppDriver.DefaultTimeout,
            () => "The app did not look up Build Bot.");

        // The fake photo is a blend from left to right. A flat avatar color has the same red on both sides.
        int red = 0;
        AppDriver.WaitUntil(() => (red = DpiAware(() =>
        {
            System.Drawing.Rectangle chip = App.Find(bank).BoundingRectangle;
            using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(chip);
            int y = chip.Height / 5;
            return Math.Abs(image.Bitmap.GetPixel(chip.Width * 7 / 10, y).R - image.Bitmap.GetPixel(chip.Width * 3 / 10, y).R);
        })) > 20, AppDriver.DefaultTimeout, () => $"The chip of the Bank is one flat color (red differs by {red}).");
        AppDriver.AssertHolds(() => App.TryFind("BundleChipPhoto_ci@build.example") is null, TimeSpan.FromSeconds(1), () => "Build Bot shows a photo, not its initial.");
        App.Screenshot("ContactsTests-bundle-photos.png");
    }

    /// <summary>
    /// After the contacts of the first account connect, the account avatar in Settings shows its Google profile photo.
    /// The second account has no photo, so it keeps its initials.
    /// </summary>
    [TestMethod]
    public void AccountAvatarShowsOwnPhoto()
    {
        StartApp(connect: true);
        App.Navigate("NavSettings");

        WaitForStatus("AccountAvatar_1", "Photo");
        Assert.AreEqual("Initials", App.Find("AccountAvatar_2").Properties.ItemStatus.ValueOrDefault);
    }

    /// <summary>
    /// To suggests the Google contacts while the user types. Enter takes the selected one, and Esc closes the list
    /// without a discard of the draft.
    /// </summary>
    [TestMethod]
    public void ComposeToAutocompletesContacts()
    {
        StartApp(connect: true);
        AppDriver.WaitUntil(() => Google.Requests.Contains("GET /people/otherContacts"), AppDriver.DefaultTimeout, () => "The contacts did not sync.");
        App.Find("TopBar.Compose").AsButton().Invoke();
        TextBox to = App.Find("ComposeTo").AsTextBox();
        to.Focus();

        App.Type("zed");
        AutomationElement list = App.Find("ToSuggestions");
        AppDriver.WaitUntil(() => list.FindFirstDescendant(cf => cf.ByName($"{FakeGoogle.ContactName} <{FakeGoogle.ContactEmail}>")) is not null,
            AppDriver.DefaultTimeout, () => "The list does not suggest the contact.");
        App.Type(VirtualKeyShort.RETURN);

        App.WaitForGone("ToSuggestions");
        Assert.AreEqual($"{FakeGoogle.ContactName} <{FakeGoogle.ContactEmail}>, ", to.Text);

        // Esc closes the list only. The draft stays open.
        App.Type("ali");
        App.Find("ToSuggestions");
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("ToSuggestions");
        Assert.IsNull(App.TryFind("DiscardDialog"), "Esc asked to discard the draft.");
        Assert.AreEqual($"{FakeGoogle.ContactName} <{FakeGoogle.ContactEmail}>, ali", App.Find("ComposeTo").AsTextBox().Text);

        // A comma takes what was typed and closes the list.
        App.Type("ce");
        App.Find("ToSuggestions");
        App.Type(",");
        App.WaitForGone("ToSuggestions");
        Assert.AreEqual($"{FakeGoogle.ContactName} <{FakeGoogle.ContactEmail}>, alice,", to.Text);
    }

    /// <summary>
    /// The fake Gravatar gives Bob an SVG. The row shows it as a photo.
    /// </summary>
    [TestMethod]
    public void RowAvatarShowsSvgPhoto()
    {
        StartApp(connect: false);
        App.Find("Row_1_3").Patterns.ScrollItem.Pattern.ScrollIntoView();
        WaitForStatus("Avatar_1_3", "Photo");
    }

    /// <summary>
    /// With the focus on a suggestion, a click in the body closes the list. Then no popup blocks the shortcuts, so
    /// Ctrl+K opens the command bar. Text that UI Automation sets while the field has the focus does not open the
    /// list.
    /// </summary>
    [TestMethod]
    public void SuggestionsCloseWhenFocusLeaves()
    {
        StartApp(connect: true);
        AppDriver.WaitUntil(() => Google.Requests.Contains("GET /people/otherContacts"), AppDriver.DefaultTimeout, () => "The contacts did not sync.");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Focus();
        App.Type("zed");
        AutomationElement list = App.Find("ToSuggestions");
        AutomationElement? row = null;
        AppDriver.WaitUntil(() => (row = list.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.ListItem))) is not null,
            AppDriver.DefaultTimeout, () => "The list shows no suggestion.");

        // The focus goes from the field into the list. The list stays open.
        row!.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.ControlType.ValueOrDefault == FlaUI.Core.Definitions.ControlType.ListItem,
            AppDriver.DefaultTimeout, () => "The suggestion did not get the focus.");
        AppDriver.AssertHolds(() => App.TryFind("ToSuggestions") is not null, TimeSpan.FromMilliseconds(300), () => "The list closed when the focus went into it.");

        App.Find("ComposeBody").Click();
        App.WaitForGone("ToSuggestions");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        App.Find("CommandBar");
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");

        // A text set by UI Automation is not typed by the user, also while the field has the focus.
        TextBox to = App.Find("ComposeTo").AsTextBox();
        to.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "ComposeTo",
            AppDriver.DefaultTimeout, () => "To did not get the focus.");
        to.Patterns.Value.Pattern.SetValue("zed");
        AppDriver.AssertHolds(() => App.TryFind("ToSuggestions") is null, TimeSpan.FromSeconds(1), () => "A text that was not typed opened the list.");
    }

    /// <summary>
    /// A reply in the dock suggests the contacts too.
    /// </summary>
    [TestMethod]
    public void ReplyAutocompletesContacts()
    {
        StartApp(connect: true);
        AppDriver.WaitUntil(() => Google.Requests.Contains("GET /people/otherContacts"), AppDriver.DefaultTimeout, () => "The contacts did not sync.");
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.Reply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout, () => "The reply did not open.");

        TextBox to = App.Find("ComposeTo").AsTextBox();
        to.Focus();
        App.Type(VirtualKeyShort.END);
        App.Type(", zed");
        AutomationElement list = App.Find("ToSuggestions");
        AppDriver.WaitUntil(() => list.FindFirstDescendant(cf => cf.ByName($"{FakeGoogle.ContactName} <{FakeGoogle.ContactEmail}>")) is not null,
            AppDriver.DefaultTimeout, () => "The list does not suggest the contact.");
        App.Type(VirtualKeyShort.TAB);

        App.WaitForGone("ToSuggestions");
        Assert.AreEqual($"carol@example.com, {FakeGoogle.ContactName} <{FakeGoogle.ContactEmail}>, ", to.Text);
    }

    // Starts the app with the fake server. With connect, a test hook saves a client and connects the contacts of the
    // first account, as Settings will do.
    private void StartApp(bool connect)
    {
        _app = connect ? AppDriver.Start(true, null, "--google", Google.BaseUrl, "--google-connect") : AppDriver.Start(true, null, "--google", Google.BaseUrl);
        App.Find("Row_1_6");
    }

    // Runs a pixel check per monitor DPI aware, so the bounds are the physical pixels of the capture.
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

    private void WaitForStatus(string automationId, string status) =>
        AppDriver.WaitUntil(() => App.TryFind(automationId)?.Properties.ItemStatus.ValueOrDefault == status, AppDriver.DefaultTimeout,
            () => $"'{automationId}' has the status '{App.TryFind(automationId)?.Properties.ItemStatus.ValueOrDefault}', not '{status}'.");
}
