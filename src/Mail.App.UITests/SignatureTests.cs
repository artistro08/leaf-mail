using FlaUI.Core.AutomationElements;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Signatures: the Gmail signatures of a Google account in the compose pane and in Settings, the "Signature" picker,
/// the box of an app-password account, and the permission bar of a Google account from before v4.
/// </summary>
/// <remarks>
/// The signature is text at the end of the compose body, which the user can edit, as in Spark. An unchanged
/// signature goes out as the stored Gmail signature, with its images; a changed one goes out as part of the body.
/// </remarks>
/// <remarks>
/// Account 1, <c>me@example.com</c>, signs in with Google through the <see cref="FakeGoogle"/> (<c>--google-connect</c>).
/// Its sendAs list has the default signature "Me Example" with an <c>https</c> image (and an <c>http</c> image when a test
/// asks), and one of <c>alias@example.com</c>.
/// Account 2, <c>work@example.com</c>, keeps its app password.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class SignatureTests : IDisposable
{
    private const string Default = FakeGoogle.SignatureName + " <me@example.com>";
    private const string Work    = "work@example.com";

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
    /// A new message from the Google account shows its default Gmail signature below the body, as the mail shows it,
    /// and the picker is on it. The body stays empty for the text (compose feedback). In the dock at its first size, the
    /// body shows, and the signature is right below it in the same scroller as the body, in each theme.
    /// </summary>
    /// <param name="theme">The app theme.</param>
    [TestMethod]
    [DataRow("light")]
    [DataRow("dark")]
    public void ComposeInsertsDefaultSignature(string theme)
    {
        StartConnected("--theme", theme);

        OpenCompose();

        WaitForPicked(Default);
        Assert.AreEqual("", BodyText(), "The signature went into the body.");
        App.Find("ComposeSignatureToggle");
        App.Find("ComposeSignatureEdit");
        System.Drawing.Rectangle shown = App.Find("ComposeBody").BoundingRectangle;
        System.Drawing.Rectangle dock  = App.Find("ComposeDock").BoundingRectangle;
        Assert.IsTrue(shown.Height > 0 && shown.Top < dock.Bottom - 80, $"The body at {shown} is not in view in the dock {dock}.");

        // The format bar, the body and the signature are one scroller: a short dock shows the signature after a scroll.
        AutomationElement canvas = ScrollToSignature();
        System.Drawing.Rectangle body = App.Find("ComposeBody").BoundingRectangle;
        Assert.IsTrue(canvas.BoundingRectangle.Top >= body.Bottom - 1, $"The signature at {canvas.BoundingRectangle} is not below the body {body}.");
        App.Screenshot($"SignatureTests-signature-{theme}.png");
    }

    /// <summary>
    /// A change of From shows the signature of the new account below the body in place of the old one: the typed
    /// signature of the app-password account as text, then the Gmail signature on its canvas again. The body stays.
    /// </summary>
    [TestMethod]
    public void ChangingFromSwitchesSignature()
    {
        StartConnected();
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_2");
        TypeSignature(2, "Work Team");

        OpenCompose();
        WaitForPicked(Default);
        App.Find("SignatureCanvas");
        TypeAtStart("Hello");
        App.Find("ComposeFrom").AsComboBox().Select(Work);

        WaitForPicked(Work);
        AppDriver.WaitUntil(() => App.TryFind("ComposeSignatureText")?.Name == "Work Team", AppDriver.DefaultTimeout,
            () => $"The signature shows '{App.TryFind("ComposeSignatureText")?.Name}'.");
        App.WaitForGone("SignatureCanvas");
        Assert.AreEqual("Hello", BodyText());

        App.Find("ComposeFrom").AsComboBox().Select("me@example.com");
        WaitForPicked(Default);
        App.Find("SignatureCanvas");
        Assert.AreEqual("Hello", BodyText());
    }

    /// <summary>
    /// "No signature" hides the signature, and the send names no signature.
    /// </summary>
    [TestMethod]
    public void NoSignatureOption()
    {
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);

        App.Find("SignatureCanvas");
        App.Find("ComposeSignaturePicker").AsComboBox().Select("No signature");

        App.WaitForGone("SignatureCanvas");
        Assert.IsNull(App.TryFind("ComposeSignatureToggle"), "The signature toggle shows with no signature.");
        App.Find("ComposeTo").AsTextBox().Text = "carol@example.com";
        App.Find("SendButton").AsButton().Invoke();
        string file = Path.Combine(App.DataDir, "send.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "No send.");
        StringAssert.Contains(File.ReadAllText(file), "signature=null");
    }

    /// <summary>
    /// The signature is the user's own, so its images load at once and no "Show images" bar shows in compose. The
    /// images go with the sent mail (see <see cref="SentSignatureKeepsHttpImage"/>). In light and dark, for the
    /// screenshots.
    /// </summary>
    /// <param name="theme">The app theme.</param>
    [TestMethod]
    [DataRow("light")]
    [DataRow("dark")]
    public void SignatureImagesLoadAtOnce(string theme)
    {
        Google.SignatureHttpImage = true;
        StartConnected("--theme", theme);
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        OpenCompose();
        WaitForPicked(Default);
        App.Find("SignatureCanvas");
        AppDriver.AssertHolds(() => App.TryFind("SignatureImagesBar") is null, TimeSpan.FromSeconds(1), () => "The images bar shows.");
        Assert.IsNull(App.TryFind("SignatureShowImages"), "Show images shows.");
        App.Screenshot($"SignatureTests-signature-after-{theme}.png");
    }

    /// <summary>
    /// Compose feedback: the signature shows whole below the body, with its pictures: its box fits the canvas, with
    /// nothing cut off and no scroller of its own. A long text pushes it down in the one body scroller.
    /// </summary>
    [TestMethod]
    public void SignatureBoxShowsWholeSignature()
    {
        Google.SignatureHttpImage = true;
        StartConnected();
        OpenCompose();
        WaitForPicked(Default);
        AutomationElement canvas = ScrollToSignature();
        AutomationElement box    = App.Find("ComposeSignatureBox");
        Assert.IsTrue(box.BoundingRectangle.Bottom >= canvas.BoundingRectangle.Bottom - 1, $"The box {box.BoundingRectangle} cuts off the signature {canvas.BoundingRectangle}.");

        Assert.IsFalse(App.Find("SignatureScroll").Patterns.Scroll.PatternOrDefault?.VerticallyScrollable.Value ?? false, "The signature scrolls by itself.");

        TypeAtStart(string.Concat(Enumerable.Repeat("Line\r", 30)));
        AppDriver.WaitUntil(() => BodyText().Split("Line").Length - 1 >= 30, AppDriver.DefaultTimeout, () => $"The body did not get the 30 lines: '{BodyText()}'.");
        StringAssert.StartsWith(BodyText(), "Line");
        canvas = ScrollToSignature();
        Assert.IsTrue(canvas.BoundingRectangle.Top >= App.Find("ComposeBody").BoundingRectangle.Bottom - 1, "The signature is not below the long text.");
    }

    /// <summary>
    /// Compose feedback: the "…" button hides the signature below the body and shows it again. A hidden signature still
    /// goes out once, as the stored Gmail signature.
    /// </summary>
    [TestMethod]
    public void HiddenSignatureStillGoesOut()
    {
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);
        App.Find("SignatureCanvas");

        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        App.WaitForGone("ComposeSignatureBox");
        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        App.Find("SignatureCanvas");
        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        App.WaitForGone("ComposeSignatureBox");

        TypeAtStart("Hello");
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Hidden";
        App.Find("SendButton").AsButton().Invoke();

        string raw  = SentMessage();
        string html = raw[raw.IndexOf("text/html", StringComparison.Ordinal)..];
        Assert.AreEqual(1, html.Split("gmail_signature").Length - 1, $"The HTML part is:\n{html}");
        Assert.AreEqual(1, html.Split(FakeGoogle.SignatureName).Length - 1, $"The HTML part has the signature not once:\n{html}");
        StringAssert.Contains(File.ReadAllText(Path.Combine(App.DataDir, "send.txt")), "signature=me@example.com");
    }

    /// <summary>
    /// Compose feedback: Edit on a hidden signature shows it first and moves it into the body, and the "…" button stays.
    /// After Edit it still hides the signature, now out of the body, and the hidden, unchanged signature goes out once
    /// as the stored Gmail signature.
    /// </summary>
    [TestMethod]
    public void EditWhileHiddenKeepsToggle()
    {
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);
        App.Find("SignatureCanvas");
        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        App.WaitForGone("ComposeSignatureBox");

        EditSignature();
        App.Find("ComposeSignatureToggle");

        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        AppDriver.WaitUntil(() => !BodyText().Contains(FakeGoogle.SignatureName, StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The hidden signature shows: '{BodyText()}'.");
        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        WaitForBody(FakeGoogle.SignatureName);
        App.Find("ComposeSignatureToggle").AsButton().Invoke();
        AppDriver.WaitUntil(() => !BodyText().Contains(FakeGoogle.SignatureName, StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The hidden signature shows: '{BodyText()}'.");

        TypeAtStart("Hello");
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Hidden after Edit";
        App.Find("SendButton").AsButton().Invoke();

        string raw  = SentMessage();
        string html = raw[raw.IndexOf("text/html", StringComparison.Ordinal)..];
        Assert.AreEqual(1, html.Split(FakeGoogle.SignatureName).Length - 1, $"The HTML part has the signature not once:\n{html}");
        StringAssert.Contains(File.ReadAllText(Path.Combine(App.DataDir, "send.txt")), "signature=me@example.com");
    }

    /// <summary>
    /// Compose feedback: Reply fills To while the Gmail signature loads. The signature shows below the body and is no
    /// change of the user, so the prefill of the reply is not dropped.
    /// </summary>
    [TestMethod]
    public void ReplyWithSignatureFillsTo()
    {
        StartConnected();
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("ReaderReply").AsButton().Invoke();

        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        WaitForPicked(Default);
        App.Find("SignatureCanvas");
        Assert.AreEqual("carol@example.com", App.Find("ComposeTo").AsTextBox().Text);
        Assert.AreEqual("", BodyText(), "The signature went into the body.");
    }

    /// <summary>
    /// An unchanged signature goes out once, as the stored Gmail signature. A signature that the user moved
    /// into the body with Edit and changed there goes out as part of the body: the send names no signature, so the core adds none, and the change is
    /// in the sent mail once.
    /// </summary>
    /// <param name="edit">True to change the signature in the body before the send.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SignatureGoesOutOnce(bool edit)
    {
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);
        App.Find("SignatureCanvas");
        TypeAtStart("Hello");
        if (edit)
        {
            EditSignature();
            AutomationElement body = App.Find("ComposeBody");
            body.Focus();
            App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
            FlaUI.Core.Input.Keyboard.Type(" Ltd");
            WaitForBody(" Ltd");
        }

        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Signed";
        App.Find("SendButton").AsButton().Invoke();

        string raw  = SentMessage();
        string text = raw[..raw.IndexOf("text/html", StringComparison.Ordinal)];
        string html = raw[raw.IndexOf("text/html", StringComparison.Ordinal)..];
        Assert.AreEqual(1, text.Split(FakeGoogle.SignatureName).Length - 1, $"The text part has the signature not once:\n{text}");
        Assert.AreEqual(1, html.Split(FakeGoogle.SignatureName).Length - 1, $"The HTML part has the signature not once:\n{html}");
        Assert.AreEqual(edit ? 0 : 1, html.Split("gmail_signature").Length - 1, $"The HTML part is:\n{html}");
        Assert.AreEqual(edit, text.Contains(" Ltd", StringComparison.Ordinal), $"The text part is:\n{text}");
        StringAssert.Contains(File.ReadAllText(Path.Combine(App.DataDir, "send.txt")), edit ? "signature=null" : "signature=me@example.com");
    }

    /// <summary>
    /// A signature that the user changed stays the only one in the body when the signatures load again:
    /// after Undo of a send, after a pop out, and after the picker goes to "No signature" and back, which puts the
    /// stored signature in place of the changed one. The sent mail has the signature once.
    /// </summary>
    [TestMethod]
    public void EditedSignatureStaysOneAfterReloads()
    {
        StartConnected("--send-ok", "--send-hold-ms", "8000");
        OpenCompose();
        WaitForPicked(Default);
        EditSignature();
        TypeAtStart("Hello");
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
        FlaUI.Core.Input.Keyboard.Type(" Ltd");
        WaitForBody(" Ltd");
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Reloads";

        // Undo of the send: the signatures load again on top of the restored body.
        App.Find("SendButton").AsButton().Invoke();
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        WaitForPicked(Default);
        AssertOneSignatureStays(BodyText, " Ltd");

        // The picker to "No signature" takes the changed block out; back to the default puts the stored one in.
        App.Find("ComposeSignaturePicker").AsComboBox().Select("No signature");
        AppDriver.WaitUntil(() => !BodyText().Contains("Example Inc", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The changed signature stayed: '{BodyText()}'.");
        StringAssert.StartsWith(BodyText(), "Hello");
        App.Find("ComposeSignaturePicker").AsComboBox().Select(Default);
        WaitForBody("Example Inc");
        AssertOneSignature(BodyText(), "Example Inc");
        Assert.IsFalse(BodyText().Contains(" Ltd", StringComparison.Ordinal), $"The changed signature came back: '{BodyText()}'.");

        // A pop out: the new pane loads the signatures again on top of the body.
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
        FlaUI.Core.Input.Keyboard.Type(" Ltd");
        WaitForBody(" Ltd");
        App.Find("ComposePopOut").AsButton().Invoke();
        AutomationElement window = App.Find("ComposeWindow");
        App.WaitForGone("ComposeDock");
        AutomationElement popOutBody = window.FindFirstDescendant(cf => cf.ByAutomationId("ComposeBody"))!;
        AssertOneSignatureStays(() => AppDriver.BodyText(popOutBody), " Ltd");

        // The send has the changed signature once and no stored one.
        window.FindFirstDescendant(cf => cf.ByAutomationId("SendButton"))!.AsButton().Invoke();
        App.WaitForGone("ComposeWindow");
        string raw  = SentMessage();
        string text = raw[..raw.IndexOf("text/html", StringComparison.Ordinal)];
        Assert.AreEqual(1, text.Split(FakeGoogle.SignatureName).Length - 1, $"The text part has the signature not once:\n{text}");
        Assert.AreEqual(0, raw.Split("gmail_signature").Length - 1, $"The stored signature went too:\n{raw}");
    }

    /// <summary>
    /// Final review I1: a P.S. typed on a new line after the signature is body. A change of From swaps only the
    /// signature lines and keeps the P.S., there and back, and the sent mail has the P.S. and the signature once.
    /// </summary>
    [TestMethod]
    public void TextAfterSignatureSurvivesFromChange()
    {
        StartConnected("--send-ok");
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_2");
        TypeSignature(2, "Work Team");

        OpenCompose();
        WaitForPicked(Default);
        EditSignature();
        TypeAtStart("Hello");
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
        FlaUI.Core.Input.Keyboard.Type("\rP.S. Bring cake");
        WaitForBody("P.S. Bring cake");

        // To the work account: its signature takes the place of the Gmail one, and the P.S. stays after it.
        App.Find("ComposeFrom").AsComboBox().Select(Work);
        WaitForPicked(Work);
        string body = WaitForBody("Work Team");
        Assert.IsFalse(body.Contains(FakeGoogle.SignatureName, StringComparison.Ordinal), $"The Gmail signature stays: '{body}'.");
        StringAssert.StartsWith(body, "Hello");
        Assert.IsTrue(body.IndexOf("Work Team", StringComparison.Ordinal) < body.IndexOf("P.S. Bring cake", StringComparison.Ordinal),
            $"The P.S. is lost or above the signature: '{body}'.");

        // Back to the Gmail account: the P.S. still stays.
        App.Find("ComposeFrom").AsComboBox().Select("me@example.com");
        WaitForPicked(Default);
        body = WaitForBody(FakeGoogle.SignatureName);
        Assert.IsFalse(body.Contains("Work Team", StringComparison.Ordinal), $"The typed signature stays: '{body}'.");
        StringAssert.Contains(body, "P.S. Bring cake");

        // The send has the P.S. and the signature once, as part of the body.
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "With P.S.";
        App.Find("SendButton").AsButton().Invoke();
        string raw  = SentMessage();
        string text = raw[..raw.IndexOf("text/html", StringComparison.Ordinal)];
        string html = raw[raw.IndexOf("text/html", StringComparison.Ordinal)..];
        StringAssert.Contains(text, "P.S. Bring cake");
        StringAssert.Contains(html, "P.S. Bring cake");
        Assert.AreEqual(1, text.Split(FakeGoogle.SignatureName).Length - 1, $"The text part has the signature not once:\n{text}");
        Assert.AreEqual(1, html.Split(FakeGoogle.SignatureName).Length - 1, $"The HTML part has the signature not once:\n{html}");
    }

    /// <summary>
    /// v9 approved extra: the Gmail signature shows in the editor from its HTML. Once the user changed it, it goes out
    /// as part of the body HTML with its pictures at their original sources and its bold name, never as plain text
    /// with the pictures dropped.
    /// </summary>
    [TestMethod]
    public void EditedSignatureKeepsPicturesAndFormat()
    {
        Google.SignatureHttpImage = true;
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);
        EditSignature();
        TypeAtStart("Hello");
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
        FlaUI.Core.Input.Keyboard.Type(" Ltd");
        WaitForBody(" Ltd");

        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Pictures";
        App.Find("SendButton").AsButton().Invoke();

        string raw  = SentMessage();
        string html = raw[raw.IndexOf("text/html", StringComparison.Ordinal)..].Replace("=3D", "=", StringComparison.Ordinal);
        StringAssert.Contains(html, $"src=\"{Google.HttpImageUrl}\"");
        StringAssert.Contains(html, "/img/signature.png\"");
        StringAssert.Contains(html, $"<b>{FakeGoogle.SignatureName}</b>");
        StringAssert.Contains(html, " Ltd");
        Assert.AreEqual(0, html.Split("gmail_signature").Length - 1, $"The stored signature went too:\n{html}");
        StringAssert.Contains(File.ReadAllText(Path.Combine(App.DataDir, "send.txt")), "signature=null");
    }

    /// <summary>
    /// A change of format only (italic on one line of the signature) counts as an edit. The
    /// send names no signature and the italic line goes out in the body HTML, with the pictures.
    /// </summary>
    [TestMethod]
    public void FormatOnlySignatureEditGoesOut()
    {
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);
        EditSignature();
        TypeAtStart("Hello");

        // The line above the logo is "Example Inc": select it and make it italic.
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.UP);
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.HOME);
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.SHIFT, FlaUI.Core.WindowsAPI.VirtualKeyShort.END);
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_I);
        FlaUI.Core.Patterns.ITextPattern text = App.Find("ComposeBody").Patterns.Text.Pattern;
        AppDriver.WaitUntil(() => text.GetSelection().FirstOrDefault()?.GetAttributeValue(App.Automation.TextAttributeLibrary.IsItalic) is true,
            AppDriver.DefaultTimeout, () => "The selected line did not turn italic.");

        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Italic";
        App.Find("SendButton").AsButton().Invoke();

        string raw  = SentMessage();
        string html = raw[raw.IndexOf("text/html", StringComparison.Ordinal)..].Replace("=3D", "=", StringComparison.Ordinal);
        StringAssert.Contains(html, "<i>Example Inc</i>");
        StringAssert.Contains(html, "/img/signature.png\"");
        Assert.AreEqual(0, html.Split("gmail_signature").Length - 1, $"The stored signature went too:\n{html}");
        StringAssert.Contains(File.ReadAllText(Path.Combine(App.DataDir, "send.txt")), "signature=null");
    }

    // Asserts that the body has the signature once, and `mark` in it.
    private static void AssertOneSignature(string body, string mark)
    {
        Assert.AreEqual(1, body.Split(FakeGoogle.SignatureName).Length - 1, $"The body has the signature not once: '{body}'.");
        StringAssert.Contains(body, mark);
    }

    // Waits until the body has the signature once with `mark` in it, and checks that no second copy loads within a
    // second, as a late reload of the signatures would add one.
    private static void AssertOneSignatureStays(Func<string> body, string mark)
    {
        static bool Once(string text, string mark) => text.Split(FakeGoogle.SignatureName).Length - 1 == 1 && text.Contains(mark, StringComparison.Ordinal);
        AppDriver.WaitUntil(() => Once(body(), mark), AppDriver.DefaultTimeout, () => $"The body has the signature not once: '{body()}'.");
        AppDriver.AssertHolds(() => Once(body(), mark), TimeSpan.FromSeconds(1), () => $"A second signature loaded: '{body()}'.");
    }

    /// <summary>
    /// The sent mail keeps the <c>http</c> image of the signature. <c>--send-ok</c> writes the message that SMTP
    /// would get to <c>sent.eml</c>.
    /// </summary>
    [TestMethod]
    public void SentSignatureKeepsHttpImage()
    {
        Google.SignatureHttpImage = true;
        StartConnected("--send-ok");
        OpenCompose();
        WaitForPicked(Default);
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "With badge";

        App.Find("SendButton").AsButton().Invoke();

        string file = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        string html = "";
        AppDriver.WaitUntil(() =>
        {
            try
            {
                string raw = File.Exists(file) ? File.ReadAllText(file).Replace("=\r\n", "", StringComparison.Ordinal) : "";
                html       = raw.Contains("text/html", StringComparison.Ordinal) ? raw[raw.IndexOf("text/html", StringComparison.Ordinal)..] : "";
                return html.Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
        }, AppDriver.DefaultTimeout, () => "No send.");
        StringAssert.Contains(html.Replace("=3D", "=", StringComparison.Ordinal), $"src=\"{Google.HttpImageUrl}\"");
    }

    /// <summary>
    /// The signature box of an app-password account saves when it loses the focus. The text stays after a restart, and
    /// the compose pane shows it.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task AppPasswordSignatureBoxSaves()
    {
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        TypeSignature(1, "Ann Example");
        OpenCompose();
        WaitForSignatureText("Ann Example");
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        _app = await App.RestartAsync();

        App.Find("Row_1_6");
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        Assert.AreEqual("Ann Example", App.Find("SignatureBox_1").AsTextBox().Text);
        OpenCompose();
        WaitForSignatureText("Ann Example");
    }

    /// <summary>
    /// A Google account whose token has no gmail.settings.basic shows the permission bar in its Settings expander, and
    /// its mail stays. Reconnect runs the Google sign-in; then the signatures load and the bar closes.
    /// </summary>
    [TestMethod]
    public void NeedsScopeShowsReconnect()
    {
        Google.GrantSettingsScope = false;
        StartConnected();
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");

        AutomationElement bar = App.Find("SignatureScopeBar_1");
        Assert.AreEqual("Leaf Mail needs one more permission from Google to get your Gmail signatures.", bar.Name);
        Assert.AreEqual("Google · Contacts connected", App.WaitForText("AccountStatus_1"));

        // A token that Google renews with the permission also ends the bar, so grant it only just before the click.
        Button reconnect          = App.Find("SignatureReconnect_1").AsButton();
        Google.GrantSettingsScope = true;
        reconnect.Invoke();

        App.WaitForGone("SignatureScopeBar_1");
        AppDriver.WaitUntil(() => App.TryFind("Signature_1")?.Name.Contains(FakeGoogle.SignatureName, StringComparison.Ordinal) == true,
            AppDriver.DefaultTimeout, () => $"The signature shows '{App.TryFind("Signature_1")?.Name}'.");
    }

    // Starts the app on the seed with account 1 signed in with Google, and waits for its first signature fetch.
    private void StartConnected(params string[] args)
    {
        _app = AppDriver.Start(true, null, ["--google", Google.BaseUrl, "--google-connect", .. args]);
        App.Find("Row_1_6");
        AppDriver.WaitUntil(() => Google.Requests.Contains("GET /gmail/v1/users/me/settings/sendAs") || !Google.GrantSettingsScope,
            AppDriver.DefaultTimeout, () => "The signatures were not fetched.");
    }

    // Opens a new message from the mail view.
    private void OpenCompose()
    {
        if (App.TryFind("Settings.Scroller") is not null)
        {
            App.Navigate("NavSmart");
            App.WaitForGone("Settings.Scroller");
        }

        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeDock");
    }

    // Types a signature into the box of an account in Settings, then moves the focus away, which saves it.
    private void TypeSignature(uint account, string text)
    {
        AutomationElement box = App.Find($"SignatureBox_{account}");
        box.Focus();
        box.AsTextBox().Text = text;
        App.Find("AddAccountButton").Focus();
    }

    // The text of the compose body.
    private string BodyText() => App.BodyText();

    // Scrolls the one body scroller to its end and gives the signature canvas once it is in view with its height. UI
    // Automation gives an element that the scroller clips out of view an empty rectangle.
    private AutomationElement ScrollToSignature()
    {
        // The wheel scrolls as a user does. The scroll pattern of UI Automation moves the focus into the body, and the
        // scroller then brings the body back into view.
        AutomationElement scroller = App.Find("ComposeBodyScroll");
        App.EnsureForeground();
        System.Drawing.Rectangle view = scroller.BoundingRectangle;
        FlaUI.Core.Input.Mouse.MoveTo(new System.Drawing.Point(view.Left + (view.Width / 2), view.Top + (view.Height / 2)));
        AppDriver.WaitUntil(() =>
        {
            if (scroller.Patterns.Scroll.PatternOrDefault is not { VerticallyScrollable.Value: true } scroll || scroll.VerticalScrollPercent.Value > 99.5)
            {
                return true;
            }

            FlaUI.Core.Input.Mouse.Scroll(-5);
            return false;
        }, AppDriver.DefaultTimeout, () => "The body does not scroll to its end.");

        AutomationElement canvas = App.Find("SignatureCanvas");
        AppDriver.WaitUntil(() => canvas.BoundingRectangle.Height > 0, AppDriver.DefaultTimeout,
            () => $"The signature is at {canvas.BoundingRectangle}, not in view with a height.");
        return canvas;
    }

    // Edit moves the signature into the body, as text that the user can change.
    private void EditSignature()
    {
        App.Find("ComposeSignatureEdit").AsButton().Invoke();
        WaitForBody(FakeGoogle.SignatureName);
        App.WaitForGone("SignatureCanvas");
    }

    // Waits until the plain signature below the body shows `text`.
    private void WaitForSignatureText(string text) =>
        AppDriver.WaitUntil(() => App.TryFind("ComposeSignatureText")?.Name == text, AppDriver.DefaultTimeout,
            () => $"The signature shows '{App.TryFind("ComposeSignatureText")?.Name}'.");

    // Waits until the compose body has `part`, and gives the body.
    private string WaitForBody(string part)
    {
        string body = "";
        AppDriver.WaitUntil(() => (body = BodyText()).Contains(part, StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The body has no '{part}': '{body}'.");
        return body;
    }

    // Types text at the start of the compose body, as the user does, above the signature.
    private void TypeAtStart(string text)
    {
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.HOME);
        FlaUI.Core.Input.Keyboard.Type(text);
    }

    // The whole message of the last send of account 1, with the soft line breaks of quoted-printable taken out.
    private string SentMessage()
    {
        string file = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        string raw  = "";
        AppDriver.WaitUntil(() =>
        {
            try
            {
                raw = File.Exists(file) ? File.ReadAllText(file) : "";
                return raw.Contains("text/html", StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }, AppDriver.DefaultTimeout, () => "No send.");
        return raw.Replace("=\r\n", "", StringComparison.Ordinal);
    }

    // The selected item of the signature picker.
    private void WaitForPicked(string name)
    {
        string shown = "";
        AppDriver.WaitUntil(() =>
        {
            AutomationElement[] selected = App.TryFind("ComposeSignaturePicker")?.Patterns.Selection.Pattern.Selection.ValueOrDefault ?? [];
            shown = selected.Length > 0 ? selected[0].Name : "";
            return shown == name;
        }, AppDriver.DefaultTimeout, () => $"The signature picker shows '{shown}', not '{name}'.");
    }
}
