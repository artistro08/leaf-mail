using FlaUI.Core.AutomationElements;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The Spam view, Report spam and Not spam, driven in the real app on the seeded mailbox.
/// </summary>
/// <remarks>
/// The seed puts message 15 ("You won a gift card") in Spam. Message 7 ("Quarterly report") is a one-message thread in
/// the inbox. The app is offline, so the actions change the store and wait in the queue.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class SpamTests
{
    private AppDriver? _app;

    private AppDriver App => _app!;

    /// <summary>
    /// Starts the app on the seeded mailbox and waits for the list.
    /// </summary>
    [TestInitialize]
    public void StartApp()
    {
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");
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
    /// Report spam in the reader removes the thread from the Smart Inbox, opens the next row, and Spam lists it.
    /// </summary>
    [TestMethod]
    public void ReportSpamMovesThreadToSpamView()
    {
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        Assert.AreEqual("Quarterly report", App.WaitForText("ReaderSubject"));

        App.Find("TopBar.Spam").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_1_7");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault is { Length: > 0 } subject && subject != "Quarterly report",
            AppDriver.DefaultTimeout, () => "The next row did not open.");
        Navigate("NavSpam");
        WaitForTitle("Spam");
        App.Find("Row_1_7");
        App.Find("Row_1_15");
    }

    /// <summary>
    /// Not spam in the reader empties Spam, and the Smart Inbox lists the mail.
    /// </summary>
    [TestMethod]
    public void NotSpamReturnsToInbox()
    {
        Assert.IsNull(App.TryFind("Row_1_15"), "The Smart Inbox shows spam.");
        Navigate("NavSpam");
        WaitForTitle("Spam");
        App.Find("Row_1_15").Patterns.SelectionItem.Pattern.Select();
        Assert.AreEqual("You won a gift card", App.WaitForText("ReaderSubject"));
        Assert.IsNull(App.TryFind("TopBar.Reply"), "Spam offers Reply.");

        App.Find("TopBar.Spam").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_1_15");
        Assert.AreEqual("No spam", App.WaitForText("EmptyTitle"));
        Navigate("NavSmart");
        WaitForTitle("Smart Inbox");
        App.Find("Row_1_15");
    }

    private void WaitForTitle(string title) =>
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Properties.Name.ValueOrDefault == title, AppDriver.DefaultTimeout,
            () => $"The list title is not '{title}'.");

    private void Navigate(string navId)
    {
        AutomationElement item = App.Find(navId);
        if (item.Patterns.Invoke.IsSupported)
        {
            item.Patterns.Invoke.Pattern.Invoke();
        }
        else
        {
            item.Patterns.SelectionItem.Pattern.Select();
        }
    }
}
