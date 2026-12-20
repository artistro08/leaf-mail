using FlaUI.Core.AutomationElements;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The sign-in page, driven in the real app in offline test mode. Offline mode stores any password without a server.
/// </summary>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class SignInTests
{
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
    /// A store with no account opens on the sign-in page.
    /// </summary>
    [TestMethod]
    public void EmptyDataShowsSignIn()
    {
        _app = AppDriver.Start();

        App.Find("SignInButton");
        App.Find("SignInEmail");
        App.Find("SignInPassword");
        Assert.IsNull(App.TryFind("Main.MenuButton"), "The menu button shows on the sign-in page.");
    }

    /// <summary>
    /// Sign in with nothing typed shows the error of the core and stays on the page.
    /// </summary>
    [TestMethod]
    public void SignInWithEmptyFieldsShowsError()
    {
        _app = AppDriver.Start();

        App.Find("SignInButton").AsButton().Invoke();

        Assert.AreEqual("Enter your email address and app password.", App.WaitForText("SignInError"));
        Assert.IsNotNull(App.TryFind("SignInButton"));
    }

    /// <summary>
    /// An app password pasted with the spaces that Google shows signs in. The page goes away with no error.
    /// </summary>
    [TestMethod]
    public void PastedAppPasswordWithSpacesSignsIn()
    {
        _app = AppDriver.Start();

        SignIn("me@example.com", " abcd efgh\tijkl mnop ");

        App.WaitForGone("SignInButton");
    }

    /// <summary>
    /// A sign-in opens the Smart Inbox in the same window.
    /// </summary>
    [TestMethod]
    public void OfflineSignInOpensInbox()
    {
        _app = AppDriver.Start();

        SignIn("me@example.com", "abcdefghijklmnop");

        App.Find("SmartInboxList");
    }

    private void SignIn(string email, string password)
    {
        App.Find("SignInEmail").AsTextBox().Text = email;

        // A PasswordBox gives no Value pattern for a read, but it takes a typed value.
        App.Find("SignInPassword").Patterns.Value.Pattern.SetValue(password);
        App.Find("SignInButton").AsButton().Invoke();
    }
}
