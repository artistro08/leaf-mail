using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Mail.App.Core;
using Mail.App.Views;
using Mail.App.Windowing;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.DataTransfer;

namespace Mail.App.Background;

/// <summary>
/// Shows a Windows notification for new mail in the Smart Inbox, and handles the clicks on it.
/// </summary>
/// <remarks>
/// <para>
/// The core sends one <c>new_mail</c> event for each sync, with the threads that got new mail in the Smart Inbox
/// (Priority, Pinned, People, Notifications and Newsletters). It leaves out Spam, New Senders while Gatekeeper
/// is on, snoozed and done mail, mail the user sent and the first sync of an account. This class also leaves out mail
/// from an address of the user's accounts, and shows nothing while the window is in front and shows the Smart Inbox of
/// that account.
/// </para>
/// <para>
/// A notification shows the sender name and photo, the subject, the start of the text, and the buttons Done and Mark
/// as read. Done goes through the undoable archive of the list. A click on the notification opens the window on the
/// thread. When more than 3 new mails come within 10 s, one summary notification "N new emails" with the top senders
/// takes the place of the others (Review Focus 4).
/// </para>
/// <para>
/// When "Copy codes automatically" is on and the newest mail of the event has a one-time code, the code goes to the
/// clipboard, out of the clipboard history and the cloud sync, as in Messages. This occurs also when notifications are
/// off or the Smart Inbox shows. The notification of that mail then says "OTP copied to clipboard" and has the button
/// Copy code. The log never gets the code.
/// </para>
/// <para>
/// The core sends <c>mail_cleared</c> when threads no longer have unread mail in the inbox: read, done, deleted, spam or
/// snoozed, in Leaf Mail or in another client. Their notifications go from Action Center (tag thread ID, group account
/// number). The summary notification stays, because it names no thread. A test run writes each removal to
/// <c>notifications-removed.jsonl</c> and does not touch the notification history.
/// </para>
/// <para>
/// The notifications use the <see cref="AppNotificationManager"/> of the Windows App SDK, which works without a package
/// and without a Start menu shortcut. A click while the app runs comes to this process. A click after the app quit
/// starts the app, which reads the click from its activation. A test run shows no notification: it writes each one
/// to <c>notifications.jsonl</c> through <see cref="TestHooks.Record"/>, and a test clicks with the test command
/// <c>--toast</c>.
/// </para>
/// </remarks>
/// <seealso href="https://learn.microsoft.com/windows/apps/develop/notifications/app-notifications/app-notifications-quickstart"/>
internal sealed class Notifier : IDisposable
{
    private const int FloodLimit = 3;
    private const int TopSenders = 3;

    private static readonly TimeSpan FloodWindow = TimeSpan.FromSeconds(10);

    private readonly MainWindow _window;
    private readonly List<(DateTime At, string From)> _recent = [];
    private AppNotificationManager? _manager;

    /// <summary>
    /// Creates the notifier for the main window.
    /// </summary>
    /// <param name="window">The main window, which shows the thread of a click.</param>
    public Notifier(MainWindow window)
    {
        _window = window;
    }

    /// <summary>
    /// Gets or sets whether notifications show. The Notifications switch of Settings sets it.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the one-time code of new mail goes to the clipboard. The "Copy codes automatically" switch
    /// of Settings sets it.
    /// </summary>
    public bool CopyCodes { get; set; } = true;

    /// <summary>
    /// Starts to receive clicks on the notifications, and gives the click that started the app, if any. A test run
    /// does not register.
    /// </summary>
    /// <returns>The arguments of the click that started the app, or null.</returns>
    public string? Register()
    {
        // An elevated process gets no notifications: Register and Show then do nothing, with no error. Program starts
        // an elevated launch again as the user. When that cannot be done, the log tells why notifications are missing.
        bool supported = AppNotificationManager.IsSupported();
        if (TestHooks.DataDir is not null)
        {
            TestHooks.Record("notifications-supported.txt", $"{supported}", append: false);
            return TestHooks.LaunchToast;
        }

        if (!supported)
        {
            AppLog.Note("Windows notifications are not supported in this process. An elevated app gets none.");
        }

        try
        {
            // The handler goes on before Register, as the Windows App SDK requires.
            AppNotificationManager manager = AppNotificationManager.Default;
            manager.NotificationInvoked   += OnInvoked;
            try
            {
                // A package has the name, the logo and the activation in its manifest.
                if (App.Packaged)
                {
                    manager.Register();
                }
                else
                {
                    manager.Register(App.NotificationName, new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")));
                }
            }
            catch (Exception ex)
            {
                // Notifications with the icon of the exe are better than no notifications.
                AppLog.Error(ex, handled: true);
                manager.Register();
            }

            _manager = manager;
            return AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs launch }
                ? launch.Argument : null;
        }
        catch (Exception ex)
        {
            // An app with no notifications is better than no app.
            AppLog.Error(ex, handled: true);
            return null;
        }
    }

    /// <summary>
    /// Shows the notifications of a <c>new_mail</c> event of the core, and removes those of a <c>mail_cleared</c> event.
    /// </summary>
    /// <param name="coreEvent">The event.</param>
    public void OnCoreEvent(CoreEvent coreEvent)
    {
        if (coreEvent is { Event: "mail_cleared", Account: uint cleared, ThreadIds: { } ids })
        {
            foreach (long thread in ids)
            {
                Remove($"{thread}", $"{cleared}");
            }

            return;
        }

        if (coreEvent is not { Event: "new_mail", Account: uint account, Threads: { Count: > 0 } threads })
        {
            return;
        }

        // One code for each event: the code of the newest message, when it was sent less than 15 minutes ago. The
        // copy comes before the checks for a notification.
        NewMail newest = threads.MaxBy(thread => thread.Id)!;
        bool fresh     = MailCode.IsFresh(newest.Date, TestHooks.Clock ?? DateTimeOffset.UtcNow);
        string? code   = CopyCodes && fresh && newest.CodeText is { } text ? MailCode.Find(text) : null;
        if (code is not null)
        {
            CopyCode(code);
        }

        // Mail that arrived while Leaf Mail was closed waits in the list. Only mail that arrives now notifies.
        if (!Enabled || coreEvent.Launch || _window.IsShowingSmart(account))
        {
            return;
        }

        List<NewMail> shown = [.. threads.Where(thread => !AccountColors.Accounts.Any(own => string.Equals(own.Email, thread.FromAddress, StringComparison.OrdinalIgnoreCase)))];
        if (shown.Count == 0)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        _ = _recent.RemoveAll(item => now - item.At > FloodWindow);
        _recent.AddRange(shown.Select(thread => (now, thread.From)));
        if (_recent.Count > FloodLimit)
        {
            ShowSummary();
            return;
        }

        foreach (NewMail thread in shown)
        {
            ShowThread(account, thread, ReferenceEquals(thread, newest) ? code : null);
        }
    }

    /// <summary>
    /// Tells whether the arguments of a click come from a button (Done, Mark as read or Copy code), which needs no
    /// window.
    /// </summary>
    /// <param name="argument">The arguments of the click.</param>
    /// <returns>True for a button.</returns>
    public static bool IsButton(string argument)
    {
        Dictionary<string, string> values = Parse(argument);
        return values.GetValueOrDefault("action") is "done" or "read" || values.ContainsKey("copy");
    }

    /// <summary>
    /// Runs the click on a notification or on one of its buttons.
    /// </summary>
    /// <param name="argument">
    /// The arguments of the click: <c>action=open|done|read&amp;account=&lt;n&gt;&amp;thread=&lt;id&gt;&amp;id=&lt;id&gt;</c>,
    /// <c>action=inbox</c> for the summary, or <c>copy=&lt;code&gt;</c> for Copy code.
    /// </param>
    /// <returns>A task that completes when the core took the change of a button. It never throws.</returns>
    public async Task Activate(string argument)
    {
        Dictionary<string, string> values = Parse(argument);
        if (values.TryGetValue("copy", out string? copy))
        {
            // Only a code that MailCode can give goes to the clipboard, because the arguments come from outside the app.
            if (MailCode.IsCode(copy))
            {
                CopyCode(copy);
            }

            return;
        }

        string action = values.GetValueOrDefault("action", "");
        if (action == "inbox")
        {
            _window.OpenSmart();
            return;
        }

        if (!uint.TryParse(values.GetValueOrDefault("account"), out uint account)
            || !long.TryParse(values.GetValueOrDefault("thread"), out long thread)
            || !long.TryParse(values.GetValueOrDefault("id"), out long id))
        {
            return;
        }

        Task? change = action switch
        {
            "open" => OpenThread(account, thread),
            "done" => _window.RunOnThread("archive", account, id),
            "read" => _window.RunOnThread("mark_read", account, id),
            _      => null,
        };
        try
        {
            if (change is not null)
            {
                await change;
            }
        }
        catch (CoreException ex)
        {
            // The list shows the error of the action.
            AppLog.Error(ex, handled: true);
        }
    }

    // Splits "a=1&b=2". A pair with no "=" or a key that comes again is dropped.
    private static Dictionary<string, string> Parse(string argument)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in argument.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = pair.Split('=', 2);
            if (parts.Length == 2)
            {
                _ = values.TryAdd(parts[0], Uri.UnescapeDataString(parts[1]));
            }
        }

        return values;
    }

    private Task OpenThread(uint account, long thread)
    {
        _window.OpenThreadPage(account, thread);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the receipt of clicks. A later click starts the app.
    /// </summary>
    public void Dispose()
    {
        if (_manager is null)
        {
            return;
        }

        _manager.NotificationInvoked -= OnInvoked;
        try
        {
            _manager.Unregister();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, handled: true);
        }

        _manager = null;
    }

    // Windows raises the click on a pool thread.
    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        string argument = args.Argument;
        _ = XamlHost.Dispatcher.TryEnqueue(() => _ = Activate(argument));
    }

    // Puts a one-time code on the clipboard, out of the clipboard history and the cloud sync. Flush keeps it after the
    // app quits. A test run writes it to copied-code.txt and does not touch the clipboard. When another app holds the
    // clipboard, the copy does nothing. The log never gets the code.
    private static void CopyCode(string code)
    {
        if (TestHooks.DataDir is not null)
        {
            TestHooks.Record("copied-code.txt", code, append: false);
            return;
        }

        var package = new DataPackage();
        package.SetText(code);
        try
        {
            if (Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            {
                Clipboard.Flush();
            }
            else
            {
                AppLog.Note("The clipboard refused the one-time code.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // The photo is the cached photo of the sender, when the cache has a bitmap. The notification does not wait for a
    // lookup. A copied code adds the attribution line and the button Copy code.
    // A UI entry point is async void. The method catches its errors.
    private async void ShowThread(uint account, NewMail thread, string? code)
    {
        string? photo = null;
        try
        {
            PhotoReply? reply = await CoreClient.CallAsync<PhotoReply>(new PhotoRequest(account, thread.FromAddress));
            photo             = reply is { Pending: false, Type: "bitmap", Path: { } path } && File.Exists(path) ? new Uri(path).AbsoluteUri : null;
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }

        string about    = $"account={account}&thread={thread.ThreadId}&id={thread.Id}";
        string[] body   = [string.IsNullOrWhiteSpace(thread.Subject) ? "No subject" : thread.Subject, Preview(thread)];
        string launch   = $"action=open&{about}";
        string[] labels = code is null ? ["Done", "Mark as read"] : ["Copy code", "Done", "Mark as read"];
        string[] args   = code is null ? [$"action=done&{about}", $"action=read&{about}"] : [$"copy={code}", $"action=done&{about}", $"action=read&{about}"];
        string? note    = code is null ? null : "OTP copied to clipboard";
        Show(thread.From, body, photo, launch, labels, args, $"{thread.ThreadId}", $"{account}", thread.Id, note);
    }

    // The third line of a mail toast: the snippet, or for a mail with no text what it holds, as Spark does. Empty
    // for none, so Show leaves the line out.
    private static string Preview(NewMail thread) => thread switch
    {
        { Snippet.Length: > 0 }      => thread.Snippet,
        { Attachments: "images" }    => "Sent you an image",
        { Attachments: "files" }     => "Attachment",
        _                            => "",
    };

    // The top senders come first by count, then by the newest mail.
    private void ShowSummary()
    {
        List<string> senders = [.. _recent.Select((item, index) => (item.From, index))
            .GroupBy(item => item.From, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Max(item => item.index))
            .Select(group => group.Key)];
        string from = string.Join(", ", senders.Take(TopSenders)) + (senders.Count > TopSenders ? " and others" : "");
        Show($"{_recent.Count} new emails", [$"From {from}"], null, "action=inbox", [], [], "summary", "summary", null, null);
    }

    private void Show(string title, string[] body, string? photo, string launch, string[] labels, string[] args, string tag, string group, long? id, string? attribution)
    {
        if (TestHooks.DataDir is not null)
        {
            Record(title, body, photo, launch, labels, args, id, attribution);
            return;
        }

        if (_manager is null)
        {
            return;
        }

        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"), new XElement("text", XmlSafe(title)));
        foreach (string line in body.Where(line => line.Length > 0))
        {
            binding.Add(new XElement("text", XmlSafe(line)));
        }

        if (attribution is not null)
        {
            binding.Add(new XElement("text", new XAttribute("placement", "attribution"), attribution));
        }

        if (photo is not null)
        {
            binding.Add(new XElement("image", new XAttribute("placement", "appLogoOverride"), new XAttribute("hint-crop", "circle"), new XAttribute("src", photo)));
        }

        var toast = new XElement("toast", new XAttribute("launch", launch), new XElement("visual", binding));
        if (labels.Length > 0)
        {
            toast.Add(new XElement("actions", labels.Select((label, index) =>
                new XElement("action", new XAttribute("content", label), new XAttribute("arguments", args[index]), new XAttribute("activationType", "foreground")))));
        }

        try
        {
            _manager.Show(new AppNotification(toast.ToString(SaveOptions.DisableFormatting)) { Tag = tag, Group = group });
        }
        catch (Exception ex)
        {
            // A notification that cannot show must not stop the app.
            AppLog.Error(ex, handled: true);
        }
    }

    // Removes the notification of a thread. A notification that is gone already makes no error.
    // A UI entry point is async void. The method catches its errors.
    private async void Remove(string tag, string group)
    {
        if (TestHooks.DataDir is not null)
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteString("tag", tag);
                json.WriteString("group", group);
                json.WriteEndObject();
            }

            TestHooks.Record("notifications-removed.jsonl", Encoding.UTF8.GetString(stream.ToArray()), append: true);
            return;
        }

        if (_manager is null)
        {
            return;
        }

        try
        {
            await _manager.RemoveByTagAndGroupAsync(tag, group);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // Writes the notification as one JSON line for the UI tests.
    private static void Record(string title, string[] body, string? photo, string launch, string[] labels, string[] args, long? id, string? attribution)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("title", title);
            json.WriteString("body", string.Join('\n', body));
            json.WriteString("photo", photo);
            json.WriteString("launch", launch);
            json.WriteString("attribution", attribution);
            if (id is long message)
            {
                json.WriteNumber("id", message);
            }

            json.WriteStartArray("buttons");
            foreach (string label in labels)
            {
                json.WriteStringValue(label);
            }

            json.WriteEndArray();
            json.WriteStartArray("actions");
            foreach (string arg in args)
            {
                json.WriteStringValue(arg);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        TestHooks.Record("notifications.jsonl", Encoding.UTF8.GetString(stream.ToArray()), append: true);
    }

    // Removes the characters that XML cannot hold. A valid surrogate pair, such as an emoji, stays.
    private static string XmlSafe(string text)
    {
        var kept = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (XmlConvert.IsXmlChar(text[i]))
            {
                _ = kept.Append(text[i]);
            }
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
            {
                _ = kept.Append(text, i, 2);
                i++;
            }
        }

        return kept.ToString();
    }
}
