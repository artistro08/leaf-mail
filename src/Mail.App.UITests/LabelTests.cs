using FlaUI.Core.AutomationElements;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The Labels section of the navigation pane, driven in the real app on the seeded mailbox.
/// </summary>
/// <remarks>
/// The seed puts the user label "Blocked" on archived message 13 and the nested label "Work/Clients" on archived
/// message 14. Neither message is in the inbox.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class LabelTests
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
    /// The Labels section lists the seeded labels. Blocked lists its mail, and Done does not.
    /// </summary>
    [TestMethod]
    public void LabelsSectionListsBlocked()
    {
        App.FindNav("NavLabel_Blocked");
        App.FindNav("NavLabel_Work/Clients");
        // The header template sets its own AutomationId, and the Accounts header has the same one. The rail shows the
        // headers only while the pane is open.
        App.OpenPane();
        App.Find("HeaderText", "Labels");

        App.Navigate("NavDone");
        WaitForTitle("Done");
        App.Find("EmptyTitle");
        Assert.IsNull(App.TryFind("Row_1_13"), "Done shows the Blocked mail.");

        App.Navigate("NavLabel_Blocked");
        WaitForTitle("Blocked");
        App.Find("Row_1_13");
        Assert.IsNull(App.TryFind("Row_1_14"), "Blocked shows the Work/Clients mail.");

        App.Navigate("NavLabel_Work/Clients");
        WaitForTitle("Work/Clients");
        App.Find("Row_1_14");
    }

    private void WaitForTitle(string title) =>
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Properties.Name.ValueOrDefault == title, AppDriver.DefaultTimeout,
            () => $"The list title is not '{title}'.");
}
