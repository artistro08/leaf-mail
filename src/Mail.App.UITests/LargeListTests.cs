using System.Diagnostics;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// A large mailbox: 1,000 extra threads in the Smart Inbox and 1,000 in Done.
/// </summary>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class LargeListTests
{
    private AppDriver? _app;

    private AppDriver App => _app!;

    /// <summary>
    /// Gets or sets the context of the test, which takes the timings.
    /// </summary>
    public TestContext TestContext { get; set; } = null!;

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
    /// Smart Inbox to Done and back each show in less than 2 s.
    /// </summary>
    [TestMethod]
    public void ViewSwitchIsFastWithManyRows()
    {
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "1000"]);
        App.Find("Card_priority");

        TimeSpan toDone = Measure("NavDone", () => !Has("Card_priority") && HasDateGroup());
        TimeSpan toSmart = Measure("NavSmart", () => Has("Card_priority") && HasDateGroup());

        TestContext.WriteLine($"Smart to Done: {toDone.TotalMilliseconds:0} ms. Done to Smart: {toSmart.TotalMilliseconds:0} ms.");
        Assert.IsTrue(toDone < TimeSpan.FromSeconds(2), $"Smart to Done took {toDone.TotalMilliseconds:0} ms.");
        Assert.IsTrue(toSmart < TimeSpan.FromSeconds(2), $"Done to Smart took {toSmart.TotalMilliseconds:0} ms.");
    }

    // The extra mail goes back one minute at a time from 08:30 of the seed day.
    private bool HasDateGroup() => Has("DateGroup_Today") || Has("DateGroup_Yesterday");

    // One search of UI Automation inside the list. A walk of the whole window from the test takes longer than the
    // switch itself.
    private bool Has(string automationId) =>
        App.Find("SmartInboxList").FindFirstDescendant(cf => cf.ByAutomationId(automationId)) is not null;

    private TimeSpan Measure(string navId, Func<bool> shown)
    {
        var clock = Stopwatch.StartNew();
        App.Navigate(navId);
        AppDriver.WaitUntil(shown, TimeSpan.FromSeconds(60), () => $"{navId} did not show.");
        return clock.Elapsed;
    }
}
