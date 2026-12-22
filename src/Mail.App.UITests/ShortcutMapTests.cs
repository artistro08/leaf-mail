using Mail.App.Views;

namespace Mail.App.UITests;

/// <summary>
/// The key map of the shortcuts, with the keys and the characters of several layouts. The map source is linked into
/// this project, so these tests run without the app.
/// </summary>
[TestClass]
public sealed class ShortcutMapTests
{
    private const int VkShift = 0x10;
    private const int VkOem2  = 0xBF;

    private static readonly DateTime Now = new(2026, 12, 9, 10, 30, 0);

    /// <summary>
    /// The symbols match by the typed character: US Shift+3, the German # key and the French ! key all work, and a key
    /// that types another character on its layout does nothing.
    /// </summary>
    /// <param name="key">The virtual key.</param>
    /// <param name="typed">The character of the layout.</param>
    /// <param name="shift">True with Shift.</param>
    /// <param name="expected">The command, or null.</param>
    [TestMethod]
    [DataRow('3', '#', true, "Trash")]
    [DataRow(VkOem2, '#', false, "Trash")]
    [DataRow('1', '!', true, "Spam")]
    [DataRow(0xDF, '!', false, "Spam")]
    [DataRow(VkOem2, '?', true, "Help")]
    [DataRow(VkOem2, '/', false, "Search")]
    [DataRow('7', '/', true, "Search")]
    [DataRow('3', '§', true, null)]
    [DataRow('1', '&', false, null)]
    public void SymbolsFollowTheLayout(int key, char typed, bool shift, string? expected) =>
        Assert.AreEqual(expected, new Shortcuts().Map(key, typed, shift, control: false, Now));

    /// <summary>
    /// Letters match by key, also when the layout types another letter there.
    /// </summary>
    [TestMethod]
    public void LettersMatchByKey()
    {
        var map = new Shortcuts();
        Assert.AreEqual("Done", map.Map('E', 'e', false, false, Now));
        Assert.AreEqual("MarkUnread", map.Map('U', 'U', true, false, Now));
        Assert.AreEqual("CommandBar", map.Map('K', '\v', false, true, Now));
        Assert.IsNull(map.Map(VkShift, '\0', true, false, Now));
    }

    /// <summary>
    /// T accepts the new sender of the selected row and opens the mail, as in Spark. The help and the command bar show
    /// the key as "t".
    /// </summary>
    [TestMethod]
    public void TMapsToAcceptOpen()
    {
        Assert.AreEqual("AcceptOpen", new Shortcuts().Map('T', 't', false, false, Now));
        Assert.AreEqual("t", Shortcuts.KeysOf("AcceptOpen"));
    }

    /// <summary>
    /// G then a view key goes to the view. G then any other key does nothing, and the key after it works again. A G
    /// older than 1.5 s is dropped. Shift alone keeps the sequence.
    /// </summary>
    [TestMethod]
    public void GoSequences()
    {
        var map = new Shortcuts();
        Assert.AreEqual("", map.Map('G', 'g', false, false, Now));
        Assert.AreEqual("GoTo_sent", map.Map('T', 't', false, false, Now.AddSeconds(1)));

        Assert.AreEqual("", map.Map('G', 'g', false, false, Now));
        Assert.AreEqual("", map.Map('E', 'e', false, false, Now.AddSeconds(1)), "G then E archived.");
        Assert.AreEqual("Done", map.Map('E', 'e', false, false, Now.AddSeconds(2)));

        Assert.AreEqual("", map.Map('G', 'g', false, false, Now));
        Assert.AreEqual("Done", map.Map('E', 'e', false, false, Now.AddSeconds(2)));

        Assert.AreEqual("", map.Map('G', 'g', false, false, Now));
        Assert.IsNull(map.Map(VkShift, '\0', true, false, Now.AddSeconds(0.5)));
        Assert.AreEqual("", map.Map('3', '#', true, false, Now.AddSeconds(1)), "G then # trashed.");
    }

    /// <summary>
    /// Backspace goes back, and F5 and Ctrl+R ask for a sync now, as in a browser.
    /// </summary>
    [TestMethod]
    public void BrowserKeys()
    {
        var map = new Shortcuts();
        Assert.AreEqual("NavBack", map.Map(0x08, '\b', false, false, Now));
        Assert.AreEqual("Refresh", map.Map(0x74, '\0', false, false, Now));
        Assert.AreEqual("Refresh", map.Map('R', '\x12', false, true, Now));
    }

    /// <summary>
    /// Ctrl+P prints the open conversation, while P alone stays Previous message. The command bar shows the key.
    /// </summary>
    [TestMethod]
    public void CtrlPMapsToPrint()
    {
        var map = new Shortcuts();
        Assert.AreEqual("Print", map.Map('P', '\x10', false, true, Now));
        Assert.AreEqual("PreviousMessage", map.Map('P', 'p', false, false, Now));
        Assert.AreEqual("Ctrl+P", Shortcuts.KeysOf("Print"));
    }

    /// <summary>
    /// The Delete key moves the conversation to the trash, as # does. Ctrl+Delete does nothing.
    /// </summary>
    [TestMethod]
    public void DeleteKeyMapsToTrash()
    {
        var map = new Shortcuts();
        Assert.AreEqual("Trash", map.Map(0x2E, '\0', false, false, Now));
        Assert.IsNull(map.Map(0x2E, '\0', false, true, Now));
        Assert.AreEqual("Delete or #", Shortcuts.KeysOf("Trash"));
    }

    /// <summary>
    /// The key caps: each key on its own cap, with "or", "then" and "/" as text between them. A lone "/" is a key.
    /// </summary>
    [TestMethod]
    public void PartsSplitKeysIntoCaps()
    {
        CollectionAssert.AreEqual(new[] { ("Delete", true), ("or", false), ("#", true) }, Shortcuts.Parts("Delete or #"));
        CollectionAssert.AreEqual(new[] { ("g", true), ("then", false), ("i", true) }, Shortcuts.Parts(Shortcuts.KeysOf("GoTo_smart")));
        CollectionAssert.AreEqual(new[] { ("Shift", true), ("I", true) }, Shortcuts.Parts("Shift+I"));
        CollectionAssert.AreEqual(new[] { ("Alt", true), ("Left", true), ("or", false), ("Backspace", true) }, Shortcuts.Parts("Alt+Left or Backspace"));
        CollectionAssert.AreEqual(new[] { ("/", true) }, Shortcuts.Parts("/"));
    }

    /// <summary>
    /// Up and Down give the arrow commands, which move the list selection when no list row has the focus.
    /// </summary>
    [TestMethod]
    public void UpDownMapToArrowCommands()
    {
        var map = new Shortcuts();
        Assert.AreEqual("ArrowPrevious", map.Map(0x26, '\0', false, false, Now));
        Assert.AreEqual("ArrowNext", map.Map(0x28, '\0', false, false, Now));
    }
}
