using FlaUI.Core.AutomationElements;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Google sign-in: the app-wide client in Settings, Sign in with Google on the first sign-in, the switch of an
/// app-password account, and Reconnect. The app sends the sign-in to a <see cref="FakeGoogle"/> on 127.0.0.1, and the
/// test hook of the app opens the sign-in page there in place of a browser.
/// </summary>
/// <remarks>
/// The fake Google account is <c>me@example.com</c>, which is account 1 of the seed. Account 2 is
/// <c>work@example.com</c> and keeps its app password.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class GoogleSignInTests : IDisposable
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
    /// Settings saves the client. The state then says Ready, Clear turns on, and the app-password account offers Sign in
    /// with Google.
    /// </summary>
    [TestMethod]
    public void SaveClientIdEnablesGoogleSignIn()
    {
        StartSeeded(connect: false);
        OpenSettings(1);
        Assert.AreEqual("Not set up", App.WaitForText("GoogleState"));
        Assert.IsFalse(App.Find("GoogleSignIn_1").IsEnabled, "Sign in with Google is on without a client.");
        Assert.IsFalse(App.Find("GoogleClear").IsEnabled, "Clear is on without a client.");

        SaveClient();

        WaitForName("GoogleState", "Ready");
        AppDriver.WaitUntil(() => App.Find("GoogleSignIn_1").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google did not turn on.");
        Assert.IsTrue(App.Find("GoogleClear").IsEnabled, "Clear is off with a client.");
        Assert.AreEqual("test-client", App.Find("GoogleClientId").AsTextBox().Text);
    }

    /// <summary>
    /// "Set up Google sign-in in Settings" on the Add account page opens the Google sign-in expander of Settings and puts
    /// the focus on the client ID.
    /// </summary>
    [TestMethod]
    public void SetUpGoogleLinkOpensExpanderAndFocusesClientId()
    {
        StartSeeded(connect: false);
        App.Navigate("NavSettings");
        App.Find("AddAccountButton").AsButton().Invoke();
        App.Find("SignInGoogleSettings").Patterns.Invoke.Pattern.Invoke();

        AutomationElement expander = App.Find("GoogleSignInExpander");
        AppDriver.WaitUntil(() => expander.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == FlaUI.Core.Definitions.ExpandCollapseState.Expanded,
            AppDriver.DefaultTimeout, () => "The Google sign-in expander did not open.");
        AppDriver.WaitUntil(() => App.TryFind("GoogleClientId")?.Properties.HasKeyboardFocus.Value == true, AppDriver.DefaultTimeout,
            () => "The client ID does not have the focus.");
    }

    /// <summary>
    /// The first sign-in: Sign in with Google is off until the client is set up in the Expander under it. Then it adds
    /// the account, and the mail shows.
    /// </summary>
    [TestMethod]
    public void SignInWithGoogleAddsAccount()
    {
        _app = AppDriver.Start(false, null, "--google", Google.BaseUrl);
        Assert.IsFalse(App.Find("SignInGoogle").IsEnabled, "Sign in with Google is on without a client.");

        App.Find("SignInGoogleSetup").Patterns.ExpandCollapse.Pattern.Expand();
        SaveClient();
        AppDriver.WaitUntil(() => App.Find("SignInGoogle").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google did not turn on.");

        App.Find("SignInGoogle").AsButton().Invoke();

        App.Find("SmartInboxList");
        Assert.IsTrue(Google.Requests.Contains("POST /token"), "The sign-in did not get a token.");
        App.Navigate("NavSettings");
        Assert.AreEqual("me@example.com", App.WaitForText("AccountEmail_1"));
        AppDriver.WaitUntil(() => App.TryFind("AccountStatus_1")?.Name.StartsWith("Google", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => $"The account does not sign in with Google: '{App.TryFind("AccountStatus_1")?.Name}'.");
    }

    /// <summary>
    /// An app-password account switches to Google sign-in from its row in Settings. A notice says once that its app
    /// password was removed. The other account keeps its app password.
    /// </summary>
    [TestMethod]
    public void UpgradeAccountToGoogle()
    {
        StartSeeded(connect: false);
        OpenSettings(1, 2);
        Assert.AreEqual("App password", App.WaitForText("AccountStatus_1"));
        SaveClient();
        AppDriver.WaitUntil(() => App.Find("GoogleSignIn_1").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google did not turn on.");

        App.Find("GoogleSignIn_1").AsButton().Invoke();

        Assert.AreEqual("This account now signs in with Google. Its app password was removed.", App.Find("GoogleUpgradedBar").Name);
        AppDriver.WaitUntil(() => App.TryFind("AccountStatus_1")?.Name.StartsWith("Google", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => $"The account does not sign in with Google: '{App.TryFind("AccountStatus_1")?.Name}'.");
        App.WaitForGone("GoogleSignIn_1");
        Assert.AreEqual("App password", App.Find("AccountStatus_2").Name);
        Assert.IsNotNull(App.TryFind("GoogleSignIn_2"), "The other account lost Sign in with Google.");
    }

    /// <summary>
    /// When Google takes the access back, account 1 needs a new sign-in: a notice over the mail, a badge in the account
    /// menu, and Reconnect in Settings. Account 2 keeps working. Reconnect signs in again, and the notice goes.
    /// </summary>
    [TestMethod]
    public void ReconnectShownAfterRevoke()
    {
        StartSeeded(connect: true);
        AppDriver.WaitUntil(() => Google.Requests.Contains("GET /people/otherContacts"), AppDriver.DefaultTimeout, () => "The contacts did not sync.");

        Google.Revoked = true;

        WaitForName("ReconnectBar", "me@example.com needs you to sign in again.");
        App.Find("Row_2_1");
        App.ClosePane();
        System.Drawing.Rectangle menu = App.Find("NavAccountMenu").BoundingRectangle;
        FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(menu.X + (menu.Width / 2), menu.Y + (menu.Height / 2)));
        Assert.AreEqual("Needs sign-in", App.Find("AccountMenu_1").Properties.ItemStatus.ValueOrDefault);
        Assert.AreEqual("", App.Find("AccountMenu_2").Properties.ItemStatus.ValueOrDefault ?? "");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
        App.WaitForGone("AccountMenu_1");

        OpenSettings(1);
        Assert.AreEqual("Google · Needs sign-in", App.WaitForText("AccountStatus_1"));
        App.Find("ReconnectBadge");

        Google.Revoked = false;
        App.Find("Reconnect_1").AsButton().Invoke();

        App.WaitForGone("Reconnect_1");
        App.WaitForGone("ReconnectBar");
        App.WaitForGone("ReconnectBadge");
    }

    /// <summary>
    /// After the Google sign-in, Settings says that the contacts of the account are connected.
    /// </summary>
    [TestMethod]
    public void ConnectShowsConnected()
    {
        StartSeeded(connect: true);
        OpenSettings();

        WaitForName("AccountStatus_1", "Google · Contacts connected");
        Assert.AreEqual("Ready", App.WaitForText("GoogleState"));
    }

    /// <summary>
    /// The help link opens the README.md next to the app. The test build writes the path to <c>opened-link.txt</c>.
    /// </summary>
    [TestMethod]
    public void HelpOpensReadmeNextToApp()
    {
        StartSeeded(connect: false);
        OpenSettings();
        App.Find("GoogleHelp").Patterns.Invoke.Pattern.Invoke();

        string file = Path.Combine(App.DataDir, "opened-link.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "No link opened.");
        string readme = Path.Combine(Path.GetDirectoryName(AppDriver.ExePath)!, "README.md");
        Assert.AreEqual(readme, File.ReadAllText(file));
        Assert.IsTrue(File.Exists(readme), "The build does not copy README.md next to the app.");
    }

    /// <summary>
    /// Save with both fields empty does not delete the client. Only Clear does.
    /// </summary>
    [TestMethod]
    public void SaveWithEmptyFieldsKeepsClient()
    {
        StartSeeded(connect: true);
        OpenSettings();
        WaitForName("GoogleState", "Ready");
        App.Find("GoogleClientId").AsTextBox().Text = "";

        App.Find("GoogleSave").AsButton().Invoke();

        Assert.AreEqual("Enter the client ID and the client secret.", App.WaitForText("GoogleError"));
        Assert.AreEqual("Ready", App.Find("GoogleState").Name);
    }

    /// <summary>
    /// A Google sign-in that the user canceled in Add account, then finished in the browser, still adds the account:
    /// the page closes and the account shows.
    /// </summary>
    [TestMethod]
    public void LateSignInAfterCancelAddsAccount()
    {
        StartSeeded(connect: true);
        App.Navigate("NavSettings");
        App.Find("AddAccountButton").AsButton().Invoke();
        Google.Email = "new@example.com";
        Google.AuthGate.Reset();
        AppDriver.WaitUntil(() => App.Find("SignInGoogle").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google is off.");
        App.Find("SignInGoogle").AsButton().Invoke();
        App.Find("SignInGoogleCancel").AsButton().Invoke();
        App.WaitForGone("SignInGoogleWaiting");

        Google.AuthGate.Set();

        App.WaitForGone("SignInGoogle");
        Assert.AreEqual("new@example.com", App.WaitForText("AccountEmail_3"));
    }

    /// <summary>
    /// A switch to Google that the user canceled in Settings, then finished in the browser, still shows the notice.
    /// </summary>
    [TestMethod]
    public void LateUpgradeAfterCancelShowsNotice()
    {
        StartSeeded(connect: true);
        OpenSettings(2);
        Google.Email = "work@example.com";
        Google.AuthGate.Reset();
        AppDriver.WaitUntil(() => App.Find("GoogleSignIn_2").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google is off.");
        App.Find("GoogleSignIn_2").AsButton().Invoke();
        App.Find("GoogleWaitCancel").AsButton().Invoke();
        App.WaitForGone("GoogleWaitBar");

        Google.AuthGate.Set();

        App.Find("GoogleUpgradedBar");
        AppDriver.WaitUntil(() => App.TryFind("AccountStatus_2")?.Name.StartsWith("Google", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => $"Account 2 does not sign in with Google: '{App.TryFind("AccountStatus_2")?.Name}'.");
    }

    /// <summary>
    /// A sign-out of the account while its Google sign-in waits for the browser ends the wait.
    /// </summary>
    [TestMethod]
    public void SignOutDuringSignInStopsTheWait()
    {
        StartSeeded(connect: true);
        OpenSettings(2);
        Google.Email = "work@example.com";
        Google.AuthGate.Reset();
        AppDriver.WaitUntil(() => App.Find("GoogleSignIn_2").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google is off.");
        App.Find("GoogleSignIn_2").AsButton().Invoke();
        App.Find("GoogleWaitBar");

        SignOut(2);

        App.WaitForGone("AccountEmail_2");
        App.WaitForGone("GoogleWaitBar");
    }

    /// <summary>
    /// The notice waits for the sign-in of account 1. When account 1 goes, the notice names account 2, and its Reconnect
    /// starts the sign-in of account 2.
    /// </summary>
    [TestMethod]
    public void ReconnectAfterOtherAccountGoesStartsSignIn()
    {
        StartSeeded(connect: true);
        OpenSettings(1, 2);
        Google.Email = "work@example.com";
        AppDriver.WaitUntil(() => App.Find("GoogleSignIn_2").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google is off.");
        App.Find("GoogleSignIn_2").AsButton().Invoke();
        App.WaitForGone("GoogleSignIn_2");
        Google.Revoked = true;
        WaitForName("ReconnectBar", "me@example.com needs you to sign in again.");

        Google.AuthGate.Reset();
        App.Find("ReconnectButton").AsButton().Invoke();
        WaitForName("ReconnectBar", "Finish signing in in your browser.");
        SignOut(1);
        WaitForName("ReconnectBar", "work@example.com needs you to sign in again.");

        App.Find("ReconnectButton").AsButton().Invoke();

        WaitForName("ReconnectBar", "Finish signing in in your browser.");
    }

    /// <summary>
    /// A Settings reload, here after a color change, keeps a client ID that the user is typing.
    /// </summary>
    [TestMethod]
    public void SettingsReloadKeepsTypedClient()
    {
        StartSeeded(connect: false);
        OpenSettings(1);
        App.Find("GoogleClientId").AsTextBox().Text = "typed-id";

        App.Find("AccountColor_1_5").AsButton().Invoke();

        AppDriver.WaitUntil(() => App.TryFind("AccountColor_1_5")?.Properties.ItemStatus.ValueOrDefault == "Selected", AppDriver.DefaultTimeout, () => "The color did not change.");
        Assert.AreEqual("typed-id", App.Find("GoogleClientId").AsTextBox().Text);
    }

    /// <summary>
    /// Clear asks first. Then the Google account needs a new sign-in, and Reconnect is off until a client is saved.
    /// The buttons name their account.
    /// </summary>
    [TestMethod]
    public void ClearTurnsReconnectOff()
    {
        StartSeeded(connect: true);
        OpenSettings(1, 2);
        WaitForName("GoogleState", "Ready");
        Assert.AreEqual("Sign in with Google, work@example.com", App.Find("GoogleSignIn_2").Name);

        App.Find("GoogleClear").AsButton().Invoke();
        DialogButton("GoogleClearDialog", "Clear").Invoke();

        WaitForName("GoogleState", "Not set up");
        AutomationElement reconnect = App.Find("Reconnect_1");
        Assert.AreEqual("Reconnect, me@example.com", reconnect.Name);
        Assert.IsFalse(reconnect.IsEnabled, "Reconnect is on without a client.");
        Assert.IsFalse(App.Find("ReconnectButton").IsEnabled, "The Reconnect of the notice is on without a client.");

        // A new client turns Reconnect on again at once.
        SaveClient();
        WaitForName("GoogleState", "Ready");
        AppDriver.WaitUntil(() => App.Find("ReconnectButton").IsEnabled, AppDriver.DefaultTimeout, () => "The Reconnect of the notice stays off with a client.");
        Assert.AreEqual("me@example.com needs you to sign in again.", App.Find("ReconnectBar").Name);
        Assert.IsTrue(App.Find("Reconnect_1").IsEnabled, "Reconnect stays off with a client.");
    }

    /// <summary>
    /// A test run records the URL scheme that a real run registers, and writes no registry key.
    /// </summary>
    [TestMethod]
    public void SchemeRegisteredForTestRunOnly()
    {
        StartSeeded(connect: false);
        string file = Path.Combine(App.DataDir, "protocol.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "The app did not record its URL scheme.");

        Assert.AreEqual($"leaf-mail-test|\"{AppDriver.ExePath}\" \"%1\"", File.ReadAllText(file));
        using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\leaf-mail-test");
        Assert.IsNull(key, "A test run wrote the registry key of the URL scheme.");
    }

    /// <summary>
    /// A Google sign-in that connects brings the minimized window forward.
    /// </summary>
    [TestMethod]
    public void SignInBringsWindowForward()
    {
        StartSeeded(connect: false);
        OpenSettings(1);
        SaveClient();
        AppDriver.WaitUntil(() => App.Find("GoogleSignIn_1").IsEnabled, AppDriver.DefaultTimeout, () => "Sign in with Google did not turn on.");
        Google.AuthGate.Reset();
        App.Find("GoogleSignIn_1").AsButton().Invoke();
        App.Find("GoogleWaitBar");
        App.Minimize();

        Google.AuthGate.Set();

        string file = Path.Combine(App.DataDir, "activated.txt");
        AppDriver.WaitUntil(() => File.Exists(file) && File.ReadAllText(file).Contains("google_sign_in", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => "The sign-in did not activate the window.");
        AppDriver.WaitUntil(() => !App.IsMinimized, AppDriver.DefaultTimeout, () => "The window stays minimized.");
        AppDriver.WaitUntil(() => AppDriver.ForegroundProcessName().StartsWith("LeafMail ", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The foreground is {AppDriver.ForegroundProcessName()}.");
    }

    // Opens Settings with the Google sign-in expander and the expanders of the given accounts open.
    private void OpenSettings(params uint[] accounts)
    {
        App.Navigate("NavSettings");
        App.ExpandSetting("GoogleSignInExpander");
        foreach (uint account in accounts)
        {
            App.ExpandSetting($"AccountExpander_{account}");
        }
    }

    private void SignOut(uint account)
    {
        App.Find($"SignOutButton_{account}").AsButton().Invoke();
        DialogButton("SignOutDialog", "Sign out").Invoke();
    }

    private Button DialogButton(string dialogId, string name)
    {
        AutomationElement dialog  = App.Find(dialogId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = dialog.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Button).And(cf.ByName(name)))) is not null,
            AppDriver.DefaultTimeout, () => $"The dialog has no '{name}' button.");
        return button!.AsButton();
    }

    // Starts the app on the seed with the fake server. With connect, a test hook saves a client and signs in account 1
    // with Google.
    private void StartSeeded(bool connect)
    {
        _app = connect ? AppDriver.Start(true, null, "--google", Google.BaseUrl, "--google-connect") : AppDriver.Start(true, null, "--google", Google.BaseUrl);
        App.Find("Row_1_6");
    }

    private void SaveClient()
    {
        App.Find("GoogleClientId").AsTextBox().Text = "test-client";

        // A PasswordBox gives no Value pattern for a read, but it takes a typed value.
        App.Find("GoogleClientSecret").Patterns.Value.Pattern.SetValue("test-secret");
        App.Find("GoogleSave").AsButton().Invoke();
    }

    private void WaitForName(string automationId, string name) =>
        AppDriver.WaitUntil(() => App.TryFind(automationId)?.Name == name, AppDriver.DefaultTimeout,
            () => $"'{automationId}' says '{App.TryFind(automationId)?.Name}', not '{name}'.");
}
