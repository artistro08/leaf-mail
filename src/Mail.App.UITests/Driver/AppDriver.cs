using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace Mail.App.UITests.Driver;

/// <summary>
/// Runs the real, built Debug <c>LeafMail.exe</c> (or the exe that <c>MAIL_APP_EXE</c> names) on an isolated temp data
/// folder, and finds its controls from outside through UI Automation.
/// </summary>
/// <remarks>
/// Ported from the <c>AppDriver</c> of Messages. The test process never hosts the app. The app starts with
/// <c>--test-data-dir</c>, so it runs offline, keeps the password in memory and never touches the data of a real
/// install. <c>--seed</c> also fills the store with the fixture mailbox. Every lookup is limited to the windows of the
/// app process. Dispose always cleans up, also after a failed test: it closes the window and waits up to 10 s for the
/// exit. It then kills the process and deletes the temp folder.
/// </remarks>
public sealed class AppDriver : IAsyncDisposable
{
    /// <summary>The default time a UI wait polls before failing.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    private const string ExeRelativePath = @"Mail.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\LeafMail.exe";

    // Use the MSBuild of Visual Studio. The system XAML compiler of the app does not run under the dotnet CLI.
    private const string BuildCommand = "msbuild src/Mail.App -restore -p:Configuration=Debug -p:Platform=x64";

    private const int MaxSearchNodes = 5000;

    private static readonly string? FoundExe      = FindExe();
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SteadyPoll   = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan QuitTimeout  = TimeSpan.FromSeconds(10);

    // Normal close takes about 1 s. Then the driver sends Exit, for a window that only hides.
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(3);

    private readonly Process _process;
    private nint _hwnd;

    private AppDriver(string dataDir, Process process)
    {
        DataDir  = dataDir;
        _process = process;
    }

    /// <summary>
    /// Gets the full path of the built Debug exe that the tests drive.
    /// </summary>
    /// <exception cref="AssertFailedException">The exe is not built.</exception>
    public static string ExePath => FoundExe ?? throw new AssertFailedException(
        Environment.GetEnvironmentVariable("MAIL_APP_EXE") is { Length: > 0 } custom ? $"MAIL_APP_EXE points to '{custom}', which does not exist." :
        $"LeafMail.exe is not built. Run '{BuildCommand}' first. Looked for src\\{ExeRelativePath} in every folder above {AppContext.BaseDirectory}.");

    /// <summary>
    /// Gets the UI Automation client.
    /// </summary>
    public UIA3Automation Automation { get; } = new();

    /// <summary>
    /// Gets the temp data folder of the app, which holds <c>accounts/&lt;n&gt;/mail.db</c>.
    /// </summary>
    public string DataDir { get; }

    /// <summary>
    /// Reads <c>app.json</c> of the data folder. The file is opened with delete sharing, so the core can still replace
    /// it during the read: a plain read makes the rename of the core fail, and the core then refuses the setting.
    /// </summary>
    /// <returns>The text of the file, or an empty text while it is missing or being replaced.</returns>
    public string AppJson()
    {
        try
        {
            using var stream = new FileStream(Path.Combine(DataDir, "app.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>
    /// Gets a value indicating whether the app process has exited.
    /// </summary>
    public bool HasExited => _process.HasExited;

    /// <summary>
    /// Gets the main window of the app. Its Name is the window title. It is the first window of the app, also while a
    /// pop-out compose window is in front.
    /// </summary>
    public AutomationElement MainWindow => Automation.FromHandle(WindowHandle);

    /// <summary>
    /// Clicks a point with the real mouse, as a person does. It fails at once when the point is not on a window of
    /// the app, such as when another window covers the app, so a lost click does not show as a later timeout.
    /// </summary>
    /// <param name="point">The point in screen pixels.</param>
    public void Click(System.Drawing.Point point)
    {
        int? owner = Automation.FromPoint(point)?.Properties.ProcessId.ValueOrDefault;
        if (owner != _process.Id)
        {
            string other = owner is int id ? $"process {id}" : "nothing";
            throw new AssertFailedException($"The point {point} is not on the app: {other} is there. Another window covers the app.");
        }

        Mouse.Click(point);
    }

    /// <summary>
    /// Puts the real pointer on a point, as a person does, so the control there shows its hover state. A cursor move
    /// alone does not reach the XAML island, so a move of one pixel and back follows as mouse input.
    /// </summary>
    /// <param name="point">The point in screen pixels.</param>
    public static void Hover(System.Drawing.Point point)
    {
        Mouse.MoveTo(point);
        var there = new Input { Type = 0, Mouse = new MouseInput { Dx = 1, Flags = 0x0001 } };
        var back  = new Input { Type = 0, Mouse = new MouseInput { Dx = -1, Flags = 0x0001 } };
        _ = SendInput(2, [there, back], System.Runtime.InteropServices.Marshal.SizeOf<Input>());
    }

    /// <summary>
    /// Drags with the left button of the real mouse in ten steps, as a hand does. Each step is a <see cref="Hover"/>, so
    /// the island gets a pointer move for it.
    /// </summary>
    /// <param name="from">The press point in screen pixels.</param>
    /// <param name="to">The release point in screen pixels.</param>
    public static void Drag(System.Drawing.Point from, System.Drawing.Point to)
    {
        Hover(from);
        Mouse.Down(MouseButton.Left);
        try
        {
            for (int step = 1; step <= 10; step++)
            {
                Hover(new System.Drawing.Point(from.X + ((to.X - from.X) * step / 10), from.Y + ((to.Y - from.Y) * step / 10)));
                Thread.Sleep(30);
            }

            Thread.Sleep(200);
        }
        finally
        {
            // A failed step must not leave the button down for the next tests.
            Mouse.Up(MouseButton.Left);
        }
    }

    /// <summary>
    /// The pointing hand cursor (IDC_HAND).
    /// </summary>
    public const int HandCursor = 32649;

    /// <summary>
    /// The arrow cursor (IDC_ARROW).
    /// </summary>
    public const int ArrowCursor = 32512;

    /// <summary>
    /// The text cursor (IDC_IBEAM).
    /// </summary>
    public const int IBeamCursor = 32513;

    /// <summary>
    /// Waits up to 500 ms until Windows shows a system cursor, read with GetCursorInfo.
    /// </summary>
    /// <param name="cursor">The system cursor ID, such as <see cref="HandCursor"/>.</param>
    /// <param name="place">Names the place of the pointer for the failure message.</param>
    public static void WaitForCursor(int cursor, string place)
    {
        nint wanted = LoadCursorW(0, cursor);
        nint shown  = 0;
        WaitUntil(() =>
        {
            var info = new CursorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<CursorInfo>() };
            shown    = GetCursorInfo(ref info) ? info.Cursor : 0;
            return shown == wanted;
        }, TimeSpan.FromMilliseconds(500), () => $"Over {place} the cursor is {shown}, not {wanted} (ID {cursor}).");
    }

    /// <summary>
    /// Gets the focus status of the main window, which test builds write on each focus change:
    /// <c>focus:&lt;AutomationId of the focused element or its row&gt;:&lt;FocusState&gt;</c>, or an empty string.
    /// </summary>
    /// <returns>The status.</returns>
    public string FocusStatus() => Find("Main.Root").Properties.ItemStatus.ValueOrDefault ?? "";

    /// <summary>
    /// Asks the main window to close, as the Close button of the window does.
    /// </summary>
    public void RequestClose() => CloseMain();

    // Sends WM_CLOSE to the main window. Process.MainWindowHandle can name a pop-out window that is in front.
    private void CloseMain()
    {
        if (WindowHandle == 0)
        {
            _process.CloseMainWindow();
            return;
        }

        _ = PostMessageW(WindowHandle, 0x0010, 0, 0);
    }

    /// <summary>
    /// Gets the handle of the main window. The driver keeps the first handle, so a hidden window still has one.
    /// </summary>
    public nint WindowHandle => _hwnd != 0 ? _hwnd : _hwnd = _process.MainWindowHandle;

    /// <summary>
    /// Gets whether the main window shows: visible and not minimized.
    /// </summary>
    public bool IsWindowShown => IsWindowVisible(WindowHandle) && !IsIconic(WindowHandle);

    /// <summary>
    /// Gets whether the main window is minimized.
    /// </summary>
    public bool IsMinimized => IsIconic(WindowHandle);

    /// <summary>
    /// Minimizes the main window, as the Minimize button does, and waits until it is minimized.
    /// </summary>
    public void Minimize()
    {
        _ = ShowWindow(WindowHandle, 6);
        WaitUntil(() => IsMinimized, DefaultTimeout, () => "The window did not minimize.");
    }

    /// <summary>
    /// Launches the exe a second time on the same data folder, as a person who opens the app again, and waits until
    /// that copy exits. The single instance sends the flags to the running copy.
    /// </summary>
    /// <param name="args">More flags, such as the test commands <c>--exit</c>, <c>--tray-menu</c>,
    /// <c>--new-mail &lt;n&gt;</c> or <c>--toast &lt;arguments&gt;</c>.</param>
    /// <returns>The exit code of the second copy.</returns>
    public int LaunchAgain(params string[] args)
    {
        var start = new ProcessStartInfo(ExePath) { UseShellExecute = false };
        start.ArgumentList.Add("--test-data-dir");
        start.ArgumentList.Add(DataDir);
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using Process second = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {ExePath}.");
        if (!second.WaitForExit(DefaultTimeout))
        {
            second.Kill();
            Assert.Fail("The second copy of the app did not exit.");
        }

        return second.ExitCode;
    }

    /// <summary>
    /// Gives the notifications that the app showed, oldest first. A test run of the app writes each one as a JSON line
    /// to <c>notifications.jsonl</c> in its data folder, in place of a Windows notification. With
    /// <c>notifications-removed.jsonl</c>, gives the removed notifications (tag and group) in the same way.
    /// </summary>
    /// <param name="name">The file name in the data folder.</param>
    /// <returns>The notifications.</returns>
    public System.Text.Json.JsonElement[] Notifications(string name = "notifications.jsonl")
    {
        string file = Path.Combine(DataDir, name);
        if (!File.Exists(file))
        {
            return [];
        }

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement.Clone())];
    }

    /// <summary>
    /// Gives the state of the tray icon that a test run of the app writes to <c>tray.txt</c>: <c>shown</c> or
    /// <c>hidden</c>, or an empty text before the first write.
    /// </summary>
    /// <returns>The state.</returns>
    public string TrayState()
    {
        string file = Path.Combine(DataDir, "tray.txt");
        try
        {
            return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    /// <summary>
    /// Finds the items of an open menu of the app, such as the tray menu, by their names.
    /// </summary>
    /// <returns>The menu items, or an empty array when no menu shows.</returns>
    public AutomationElement[] MenuItems() =>
        [.. TopLevel().Where(window => window.Properties.ClassName.ValueOrDefault == "#32768")
            .SelectMany(menu => menu.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.MenuItem)))];

    /// <summary>
    /// Finds the print dialog of Windows. Explorer hosts it, so it is not a window of the app process.
    /// </summary>
    /// <returns>The dialog, or null.</returns>
    public AutomationElement? PrintDialog() => Automation.GetDesktop().FindFirstChild(cf => cf.ByName("Leaf Mail - Print"));

    /// <summary>
    /// Starts the app with a fresh temp data folder.
    /// </summary>
    /// <param name="seed">True to fill the store with the fixture mailbox (<c>--seed</c>).</param>
    /// <param name="prepare">Writes files into the data folder before the app starts, or null.</param>
    /// <param name="args">More test flags, such as <c>--auth-error 2</c>.</param>
    /// <returns>The driver. Dispose it to quit the app and delete the folder.</returns>
    /// <exception cref="AssertFailedException">The exe is not built, or it exits at once.</exception>
    public static AppDriver Start(bool seed = false, Action<string>? prepare = null, params string[] args)
    {
        string dataDir = Path.Combine(Path.GetTempPath(), "Mail-uitest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        prepare?.Invoke(dataDir);
        return StartIn(dataDir, seed, args);
    }

    /// <summary>
    /// Quits the app and starts it again on the same data folder, without the seed, as a person who closes and opens
    /// the app. Use the new driver from then on: it owns the folder, and this driver must not be disposed.
    /// </summary>
    /// <param name="args">More test flags for the new start.</param>
    /// <returns>The driver of the new process.</returns>
    public async Task<AppDriver> RestartAsync(params string[] args)
    {
        await QuitAsync();
        Automation.Dispose();
        return StartIn(DataDir, seed: false, args);
    }

    private static AppDriver StartIn(string dataDir, bool seed, string[] args)
    {
        // Close quits in test runs, so every test can close the window. Background tests turn the switch on, or
        // write their own app.json in prepare.
        string appFile = Path.Combine(dataDir, "app.json");
        if (!File.Exists(appFile))
        {
            File.WriteAllText(appFile, """{"run_in_background":false}""");
        }

        var start = new ProcessStartInfo(ExePath) { UseShellExecute = false };
        start.ArgumentList.Add("--test-data-dir");
        start.ArgumentList.Add(dataDir);
        if (seed)
        {
            start.ArgumentList.Add("--seed");
        }

        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {ExePath}.");
        }
        catch (Exception)
        {
            Directory.Delete(dataDir, recursive: true);
            throw;
        }

        // Refused flags exit before any UI. This check fails with the exit code instead of a 20 s timeout.
        if (process.WaitForExit(TimeSpan.FromMilliseconds(500)))
        {
            int code = process.ExitCode;
            process.Dispose();
            Directory.Delete(dataDir, recursive: true);
            Assert.Fail($"LeafMail.exe exited at once with code {code}.");
        }

        return new AppDriver(dataDir, process);
    }

    /// <summary>
    /// Polls a condition every 100 ms until it holds.
    /// </summary>
    /// <param name="condition">The condition. The method checks it once more at the deadline.</param>
    /// <param name="timeout">How long to poll.</param>
    /// <param name="failure">Builds the failure message, so the message can name the last state seen.</param>
    /// <exception cref="AssertFailedException">The condition never held.</exception>
    public static void WaitUntil(Func<bool> condition, TimeSpan timeout, Func<string> failure)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(failure);

        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"Timed out after {timeout.TotalSeconds:0} s. {failure()}");
            }

            Thread.Sleep(PollInterval);
        }
    }

    /// <summary>
    /// Waits until a read gives the same value for <paramref name="quiet"/> (300 ms by default), such as the bounds of
    /// an element after a scroll or the pixels of an area after an animation, and gives that value.
    /// </summary>
    /// <typeparam name="T">The type of the read. Equal values mean nothing moved.</typeparam>
    /// <param name="read">The read, polled every 50 ms.</param>
    /// <param name="what">Names the read for the failure message.</param>
    /// <param name="quiet">How long the value must stay the same.</param>
    /// <returns>The steady value.</returns>
    /// <exception cref="AssertFailedException">The value still changes after <see cref="DefaultTimeout"/>.</exception>
    public static T WaitForSteady<T>(Func<T> read, string what, TimeSpan? quiet = null)
    {
        ArgumentNullException.ThrowIfNull(read);

        TimeSpan still   = quiet ?? TimeSpan.FromMilliseconds(300);
        DateTime timeout = DateTime.UtcNow + DefaultTimeout;
        T last           = read();
        DateTime since   = DateTime.UtcNow;
        while (DateTime.UtcNow - since < still)
        {
            if (DateTime.UtcNow >= timeout)
            {
                Assert.Fail($"Timed out after {DefaultTimeout.TotalSeconds:0} s. {what} never held still; last {last}.");
            }

            Thread.Sleep(SteadyPoll);
            T next = read();
            if (!EqualityComparer<T>.Default.Equals(next, last))
            {
                last  = next;
                since = DateTime.UtcNow;
            }
        }

        return last;
    }

    /// <summary>
    /// Waits until an element stops moving, such as after a scroll into view, a resize or an expand animation, and
    /// gives its bounds.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns>The steady bounds in screen pixels.</returns>
    public static System.Drawing.Rectangle WaitForSteadyBounds(AutomationElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return WaitForSteady(() => element.BoundingRectangle, $"The bounds of '{element.Properties.AutomationId.ValueOrDefault}'");
    }

    /// <summary>
    /// Waits until the control with the AutomationId stops moving, and gives its bounds.
    /// </summary>
    /// <param name="automationId">The AutomationId.</param>
    /// <returns>The steady bounds in screen pixels.</returns>
    public System.Drawing.Rectangle WaitForSteadyBounds(string automationId) =>
        WaitForSteady(() => TryFind(automationId)?.BoundingRectangle ?? System.Drawing.Rectangle.Empty, $"The bounds of '{automationId}'");

    /// <summary>
    /// Waits until the pixels of an area of the screen stop changing, such as when a fade, a hover or a redraw ended.
    /// </summary>
    /// <param name="area">Gives the area in physical screen pixels. It is called inside the DPI-aware context.</param>
    public static void WaitForSteadyPixels(Func<System.Drawing.Rectangle> area) =>
        WaitForSteady(() => PixelHash(area), "The pixels of the area");

    /// <summary>
    /// Waits until the pixels of the main window stop changing, such as after a change of the view, a page or the window
    /// size. Use it only while no caret blinks in the window.
    /// </summary>
    public void WaitForStillWindow() => WaitForSteadyPixels(() => MainWindow.BoundingRectangle);

    /// <summary>
    /// Checks that a condition holds the whole time a span passes, polling every 50 ms, and fails at the first poll
    /// where it does not. Use it where the claim is that something does not happen, such as a list that must not
    /// open again: the span is the time the app gets to do the wrong thing.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="span">How long the condition must hold.</param>
    /// <param name="failure">Builds the failure message.</param>
    /// <exception cref="AssertFailedException">The condition stopped holding.</exception>
    public static void AssertHolds(Func<bool> condition, TimeSpan span, Func<string> failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (!Holds(condition, span))
        {
            Assert.Fail(failure());
        }
    }

    /// <summary>
    /// Tells whether a condition holds the whole time a span passes, polling every 50 ms. It stops at the first poll
    /// where the condition does not hold.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="span">How long the condition must hold.</param>
    /// <returns>True when the condition held at every poll.</returns>
    public static bool Holds(Func<bool> condition, TimeSpan span)
    {
        ArgumentNullException.ThrowIfNull(condition);

        DateTime end = DateTime.UtcNow + span;
        while (HoldsNow(condition))
        {
            if (DateTime.UtcNow >= end)
            {
                return true;
            }

            Thread.Sleep(SteadyPoll);
        }

        return false;
    }

    // A read that hits an element removed mid-call can't tell, so it counts as holding until the next poll.
    private static bool HoldsNow(Func<bool> condition)
    {
        try
        {
            return condition();
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return true;
        }
    }

    /// <summary>
    /// Polls a condition every 50 ms until it holds or the timeout passes, without failing.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="timeout">How long to poll.</param>
    /// <returns>True when the condition held in time.</returns>
    public static bool TryWaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(condition);

        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            Thread.Sleep(SteadyPoll);
        }

        return true;
    }

    /// <summary>
    /// Finds every element of the main window whose AutomationId starts with a prefix. A list that rebuilds during the
    /// walk throws a COM error, so the walk tries again until it gets through.
    /// </summary>
    /// <param name="prefix">The prefix, such as <c>Row_</c>.</param>
    /// <returns>The elements.</returns>
    public List<AutomationElement> FindAllByIdPrefix(string prefix)
    {
        List<AutomationElement> found = [];
        WaitUntil(() =>
        {
            try
            {
                found = [.. MainWindow.FindAllDescendants().Where(e => e.Properties.AutomationId.ValueOrDefault?.StartsWith(prefix, StringComparison.Ordinal) == true)];
                return true;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return false;
            }
        }, DefaultTimeout, () => $"The tree kept changing while it was read for '{prefix}'.");
        return found;
    }

    private static int PixelHash(Func<System.Drawing.Rectangle> area) => DpiAware(() =>
    {
        System.Drawing.Rectangle box = area();
        if (box.Width <= 0 || box.Height <= 0)
        {
            return 0;
        }

        using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(box);
        System.Drawing.Bitmap pixels = image.Bitmap;
        var bits = pixels.LockBits(new System.Drawing.Rectangle(0, 0, pixels.Width, pixels.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            byte[] bytes = new byte[Math.Abs(bits.Stride) * bits.Height];
            System.Runtime.InteropServices.Marshal.Copy(bits.Scan0, bytes, 0, bytes.Length);
            var hash = new HashCode();
            hash.Add(box);
            hash.AddBytes(bytes);
            return hash.ToHashCode();
        }
        finally
        {
            pixels.UnlockBits(bits);
        }
    });

    /// <summary>
    /// Waits for a control with the given AutomationId in any window of the app.
    /// </summary>
    /// <param name="automationId">The AutomationId, such as <c>SignInButton</c>.</param>
    /// <returns>The control.</returns>
    /// <exception cref="AssertFailedException">The control does not appear within <see cref="DefaultTimeout"/>.</exception>
    public AutomationElement Find(string automationId)
    {
        AutomationElement? element = null;
        WaitUntil(() => (element = TryFind(automationId)) is not null, DefaultTimeout,
            () => $"No control '{automationId}' appeared. Tree:\n{DumpWindows()}");
        return element!;
    }

    /// <summary>
    /// Waits for a control with the given AutomationId and Name in any window of the app. Use it when several controls
    /// share one AutomationId, such as the <c>HeaderText</c> of each navigation header.
    /// </summary>
    /// <param name="automationId">The AutomationId.</param>
    /// <param name="name">The Name. The Name of a TextBlock is its text.</param>
    /// <returns>The control.</returns>
    /// <exception cref="AssertFailedException">The control does not appear within <see cref="DefaultTimeout"/>.</exception>
    public AutomationElement Find(string automationId, string name)
    {
        AutomationElement? element = null;
        WaitUntil(() => (element = TopLevel().Select(window => Search(window, e => e.Properties.AutomationId.ValueOrDefault == automationId && SafeName(e) == name)).FirstOrDefault(found => found is not null)) is not null,
            DefaultTimeout, () => $"No control '{automationId}' named '{name}' appeared. Tree:\n{DumpWindows()}");
        return element!;
    }

    /// <summary>
    /// Finds a control with the given AutomationId in any window of the app, without waiting.
    /// </summary>
    /// <param name="automationId">The AutomationId.</param>
    /// <returns>The control, or null when none matches.</returns>
    public AutomationElement? TryFind(string automationId)
    {
        foreach (AutomationElement window in TopLevel())
        {
            if (Search(window, e => e.Properties.AutomationId.ValueOrDefault == automationId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Waits for an element with the given AutomationId under a root in the raw view of UI Automation, which also holds
    /// decoration that a screen reader skips, such as the app icon of the title bar.
    /// </summary>
    /// <param name="root">The element to search under, such as a window.</param>
    /// <param name="automationId">The AutomationId.</param>
    /// <returns>The element.</returns>
    /// <exception cref="AssertFailedException">The element does not appear within <see cref="DefaultTimeout"/>.</exception>
    public AutomationElement FindRaw(AutomationElement root, string automationId)
    {
        AutomationElement? element = null;
        WaitUntil(() => (element = SearchRaw(root, automationId)) is not null, DefaultTimeout, () => $"No element '{automationId}' in the raw view.");
        return element!;
    }

    // Walks the raw view breadth first.
    private AutomationElement? SearchRaw(AutomationElement root, string automationId)
    {
        FlaUI.Core.ITreeWalker walker = Automation.TreeWalkerFactory.GetRawViewWalker();
        var queue = new Queue<AutomationElement>([root]);
        int seen  = 0;
        while (queue.Count > 0 && seen++ < MaxSearchNodes)
        {
            AutomationElement element = queue.Dequeue();
            try
            {
                if (element.Properties.AutomationId.ValueOrDefault == automationId)
                {
                    return element;
                }

                for (AutomationElement? child = walker.GetFirstChild(element); child is not null; child = walker.GetNextSibling(child))
                {
                    queue.Enqueue(child);
                }
            }
            catch (Exception ex) when (IsGone(ex))
            {
                // The element went away during the walk, so its subtree is gone too.
                continue;
            }
        }

        return null;
    }

    /// <summary>
    /// Waits until no control with the given AutomationId shows.
    /// </summary>
    /// <param name="automationId">The AutomationId.</param>
    /// <exception cref="AssertFailedException">The control still shows after <see cref="DefaultTimeout"/>.</exception>
    public void WaitForGone(string automationId) =>
        WaitUntil(() => TryFind(automationId) is null, DefaultTimeout, () => $"'{automationId}' still shows.");

    /// <summary>
    /// Waits until the Name of a control is not empty, and returns it. The Name of a TextBlock is its text.
    /// </summary>
    /// <param name="automationId">The AutomationId of the control.</param>
    /// <returns>The text.</returns>
    /// <exception cref="AssertFailedException">The control never shows text.</exception>
    public string WaitForText(string automationId)
    {
        string text = "";
        WaitUntil(() => (text = SafeName(TryFind(automationId))).Length > 0, DefaultTimeout,
            () => $"'{automationId}' never showed text. Tree:\n{DumpWindows()}");
        return text;
    }

    /// <summary>
    /// Gives the count of loads that the list showed. A debug build counts them in the item status of the list, and in
    /// loads.txt for a list that a thread page hides.
    /// </summary>
    /// <returns>The count, or 0 before the first load.</returns>
    public int Loads()
    {
        string? status = TryFind("SmartInboxList")?.Properties.ItemStatus.ValueOrDefault;
        if (status is null)
        {
            try
            {
                status = "Loads " + File.ReadAllText(Path.Combine(DataDir, "loads.txt")).Trim();
            }
            catch (IOException)
            {
                status = "";
            }
        }

        return status.StartsWith("Loads ", StringComparison.Ordinal) && int.TryParse(status[6..], System.Globalization.CultureInfo.InvariantCulture, out int loads) ? loads : 0;
    }

    /// <summary>
    /// Waits until the list showed at least the given count of loads, so a test waits for a load instead of a time.
    /// </summary>
    /// <param name="count">The count to reach.</param>
    public void WaitForLoads(int count) =>
        WaitUntil(() => Loads() >= count, DefaultTimeout, () => $"The list showed {Loads()} loads, not {count}.");

    /// <summary>
    /// Opens the navigation pane, unless it is open. The rail shows only the views: the account and label items show
    /// while the pane is open.
    /// </summary>
    public void OpenPane()
    {
        if (Find("NavSmart").BoundingRectangle.Width > 150)
        {
            return;
        }

        Find("Main.MenuButton").Patterns.Invoke.Pattern.Invoke();
        WaitUntil(() => Find("NavSmart").BoundingRectangle.Width > 150, DefaultTimeout, () => "The pane did not open.");
    }

    /// <summary>
    /// Closes the navigation pane to the compact rail, unless it is a rail. A wide window opens the pane by itself.
    /// </summary>
    public void ClosePane()
    {
        if (Find("NavSmart").BoundingRectangle.Width <= 150)
        {
            return;
        }

        Find("Main.MenuButton").Patterns.Invoke.Pattern.Invoke();
        WaitUntil(() => Find("NavSmart").BoundingRectangle.Width <= 150, DefaultTimeout, () => "The pane did not close.");
    }

    /// <summary>
    /// Waits for an item of the navigation pane. For an account or a label item it opens the pane first.
    /// </summary>
    /// <param name="navId">The AutomationId, such as <c>NavAccount_2</c>.</param>
    /// <returns>The item.</returns>
    public AutomationElement FindNav(string navId)
    {
        if (navId.StartsWith("NavAccount", StringComparison.Ordinal) && navId != "NavAccountMenu" || navId.StartsWith("NavLabel_", StringComparison.Ordinal))
        {
            OpenPane();
        }

        return Find(navId);
    }

    /// <summary>
    /// Selects a view in the navigation pane, such as <c>NavDone</c>.
    /// </summary>
    /// <param name="navId">The AutomationId of the navigation item.</param>
    public void Navigate(string navId)
    {
        AutomationElement item = FindNav(navId);
        if (item.Patterns.Invoke.IsSupported)
        {
            item.Patterns.Invoke.Pattern.Invoke();
        }
        else
        {
            item.Patterns.SelectionItem.Pattern.Select();
        }
    }

    /// <summary>
    /// Opens an expander of Settings, such as <c>AccountExpander_1</c>, unless it is open, and waits until it is open.
    /// The controls inside a closed expander are not in the UIA tree.
    /// </summary>
    /// <param name="automationId">The AutomationId of the expander.</param>
    public void ExpandSetting(string automationId)
    {
        AutomationElement expander = Find(automationId);
        var pattern                = expander.Patterns.ExpandCollapse.Pattern;
        if (pattern.ExpandCollapseState.Value != FlaUI.Core.Definitions.ExpandCollapseState.Expanded)
        {
            pattern.Expand();
        }

        WaitUntil(() => pattern.ExpandCollapseState.Value == FlaUI.Core.Definitions.ExpandCollapseState.Expanded, DefaultTimeout,
            () => $"'{automationId}' did not open.");
    }

    /// <summary>
    /// Marks a row as done with Done of the top bar, as the hover strip of a row has no Done: selects the row (the
    /// split view then opens it) and invokes <c>TopBar.Done</c>.
    /// </summary>
    /// <param name="rowId">The AutomationId of the row, such as <c>Row_1_7</c>.</param>
    public void DoneRow(string rowId)
    {
        Find(rowId).Patterns.SelectionItem.Pattern.Select();
        WaitUntil(() => TryFind(rowId)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true && TryFind("TopBar.Done") is not null, DefaultTimeout,
            () => $"{rowId} is not selected with Done in the top bar.");
        Find("TopBar.Done").Patterns.Invoke.Pattern.Invoke();
    }

    /// <summary>
    /// Opens Settings and picks a mail view in it, then goes Back to the view before, so the history is as before.
    /// </summary>
    /// <param name="mode">The item of <c>Settings.ViewMode</c>: <c>Split</c> or <c>List</c>.</param>
    public void SetViewMode(string mode)
    {
        Navigate("NavSettings");
        AutomationElement box = Find("Settings.ViewMode");
        WaitUntil(() => box.IsEnabled, DefaultTimeout, () => "The mail view did not load.");
        box.AsComboBox().Select(mode);
        WaitUntil(() => box.AsComboBox().SelectedItem?.Text == mode, DefaultTimeout, () => $"The mail view is not {mode}.");

        // Alt+Left does nothing while the list of the box is open, so the test waits until it closed.
        WaitUntil(() => box.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == FlaUI.Core.Definitions.ExpandCollapseState.Collapsed,
            DefaultTimeout, () => "The list of the mail view box stays open.");
        // A batch run saw Alt+Left right after the list closed leave Settings open, so it is pressed again until
        // Settings goes.
        WaitUntil(() =>
        {
            GoBack();
            return TryWaitUntil(() => TryFind("Settings.ViewMode") is null, TimeSpan.FromSeconds(2));
        }, DefaultTimeout, () => "Alt+Left does not leave Settings.");
    }

    /// <summary>
    /// Goes back one page with Alt+Left, as the title bar has no Back. The focus must not be in a text field.
    /// </summary>
    public void GoBack() => TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.LEFT);

    /// <summary>
    /// Captures the main window to a PNG file in the folder that <c>MAIL_SCREENSHOT_DIR</c> names, for a report. Without
    /// the variable it does nothing. The thread reads the bounds per monitor DPI aware, so the capture has physical
    /// pixels.
    /// </summary>
    /// <param name="file">The file name, such as <c>ShellTests-home.png</c>.</param>
    /// <param name="window">The window to capture, such as the pop-out compose window, or null for the main window.</param>
    public void Screenshot(string file, AutomationElement? window = null)
    {
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is not { Length: > 0 } folder)
        {
            return;
        }

        Thread.Sleep(800);
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            FlaUI.Core.Capturing.Capture.Rectangle((window ?? MainWindow).BoundingRectangle).ToFile(Path.Combine(folder, file));
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    /// <summary>
    /// Tells whether an area of the screen holds a mark, such as a glyph or a dot, that UI Automation does not see: a
    /// pixel that differs strongly from the pixel at the top left of the area.
    /// </summary>
    /// <param name="area">
    /// Gives the area. It runs per monitor DPI aware, so the bounds that it reads are the physical pixels of the capture.
    /// </param>
    /// <returns>True when the area is not one flat fill.</returns>
    public static bool HasMark(Func<System.Drawing.Rectangle> area)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            return HasMark(area());
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    /// <summary>
    /// Finds the vertical middle of what is drawn in an area of the screen: the pixels that differ from the top-left
    /// pixel, as text or a glyph does from its background. The area is read per-monitor DPI aware.
    /// </summary>
    /// <param name="area">Gives the area in physical screen pixels. It is called inside the DPI-aware context.</param>
    /// <returns>The middle of the first and the last drawn row, in physical screen pixels, or NaN when nothing is drawn.</returns>
    public static double InkMiddle(Func<System.Drawing.Rectangle> area)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            System.Drawing.Rectangle box = area();
            using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(box);
            System.Drawing.Bitmap pixels = image.Bitmap;
            System.Drawing.Color fill    = pixels.GetPixel(0, 0);
            int top                      = -1;
            int bottom                   = -1;
            for (int y = 0; y < pixels.Height; y++)
            {
                for (int x = 0; x < pixels.Width; x++)
                {
                    System.Drawing.Color pixel = pixels.GetPixel(x, y);
                    if (Math.Abs(pixel.R - fill.R) + Math.Abs(pixel.G - fill.G) + Math.Abs(pixel.B - fill.B) > 90)
                    {
                        top    = top < 0 ? y : top;
                        bottom = y;
                        break;
                    }
                }
            }

            return top < 0 ? double.NaN : box.Top + ((top + bottom) / 2.0);
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    /// <summary>
    /// Finds the left edge of what is drawn in an area of the screen: the first column with a pixel that differs from
    /// the top-left pixel, as a glyph does from its background. The area is read per-monitor DPI aware.
    /// </summary>
    /// <param name="area">Gives the area in physical screen pixels. It is called inside the DPI-aware context.</param>
    /// <returns>The x of the first drawn column, in physical screen pixels, or -1 when nothing is drawn.</returns>
    public static int InkLeft(Func<System.Drawing.Rectangle> area) => DpiAware(() =>
    {
        System.Drawing.Rectangle box = area();
        using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(box);
        System.Drawing.Bitmap pixels = image.Bitmap;
        System.Drawing.Color fill    = pixels.GetPixel(0, 0);
        for (int x = 0; x < pixels.Width; x++)
        {
            for (int y = 0; y < pixels.Height; y++)
            {
                System.Drawing.Color pixel = pixels.GetPixel(x, y);
                if (Math.Abs(pixel.R - fill.R) + Math.Abs(pixel.G - fill.G) + Math.Abs(pixel.B - fill.B) > 90)
                {
                    return box.Left + x;
                }
            }
        }

        return -1;
    });

    /// <summary>
    /// Gets the text of a compose body. The body is a rich editor: its document ends with a paragraph
    /// mark, and UI Automation can give CR LF between paragraphs. The text comes with CR between paragraphs and no CR
    /// at the end, as the old text box gave it.
    /// </summary>
    /// <param name="body">The <c>ComposeBody</c> element.</param>
    /// <returns>The text.</returns>
    public static string BodyText(AutomationElement body) =>
        body.AsTextBox().Text.Replace("\r\n", "\r", StringComparison.Ordinal).TrimEnd('\r');

    /// <summary>
    /// Gets the text of the compose body of the main window, or an empty string while there is none.
    /// </summary>
    /// <returns>The text.</returns>
    public string BodyText() => TryFind("ComposeBody") is { } body ? BodyText(body) : "";

    /// <summary>
    /// Puts text in a compose body in place of all it has, and waits until the body has it. The rich editor takes
    /// the text through the Value pattern when it has one, else the keys type it over a select-all, as a person does.
    /// </summary>
    /// <param name="body">The <c>ComposeBody</c> element.</param>
    /// <param name="text">The text. A <c>\r</c> starts a new paragraph.</param>
    public static void SetBodyText(AutomationElement body, string text)
    {
        if (body.Patterns.Value.PatternOrDefault is { } value && !value.IsReadOnly.ValueOrDefault)
        {
            value.SetValue(text);
        }
        else
        {
            body.Focus();
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Keyboard.Type(VirtualKeyShort.DELETE);
            Keyboard.Type(text);
        }

        string expected = text.Replace("\r\n", "\r", StringComparison.Ordinal).TrimEnd('\r');
        WaitUntil(() => BodyText(body) == expected, DefaultTimeout, () => $"The body is '{BodyText(body)}', not '{expected}'.");
    }

    /// <summary>
    /// Puts text in the compose body of the main window. See <see cref="SetBodyText(AutomationElement, string)"/>.
    /// </summary>
    /// <param name="text">The text.</param>
    public void SetBodyText(string text)
    {
        EnsureForeground();
        SetBodyText(Find("ComposeBody"), text);
    }

    /// <summary>
    /// Finds the top edge of what is drawn in an area of the screen: the first row with a pixel that differs from the
    /// top-left pixel, as <see cref="InkLeft"/> does for columns. The area is read per-monitor DPI aware.
    /// </summary>
    /// <param name="area">Gives the area in physical screen pixels. It is called inside the DPI-aware context.</param>
    /// <returns>The y of the first drawn row, in physical screen pixels, or -1 when nothing is drawn.</returns>
    public static int InkTop(Func<System.Drawing.Rectangle> area) => DpiAware(() =>
    {
        System.Drawing.Rectangle box = area();
        using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(box);
        System.Drawing.Bitmap pixels = image.Bitmap;
        System.Drawing.Color fill    = pixels.GetPixel(0, 0);
        for (int y = 0; y < pixels.Height; y++)
        {
            for (int x = 0; x < pixels.Width; x++)
            {
                System.Drawing.Color pixel = pixels.GetPixel(x, y);
                if (Math.Abs(pixel.R - fill.R) + Math.Abs(pixel.G - fill.G) + Math.Abs(pixel.B - fill.B) > 90)
                {
                    return box.Top + y;
                }
            }
        }

        return -1;
    });

    /// <summary>
    /// Runs a read on a per-monitor DPI-aware thread context, so the bounds from UI Automation, the pointer and the
    /// screen capture all use physical pixels.
    /// </summary>
    /// <typeparam name="T">The type of the result.</typeparam>
    /// <param name="read">The read.</param>
    /// <returns>The result of the read.</returns>
    public static T DpiAware<T>(Func<T> read)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            return read();
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    private static bool HasMark(System.Drawing.Rectangle area)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            return false;
        }

        using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(area);
        System.Drawing.Bitmap pixels = image.Bitmap;
        System.Drawing.Color fill    = pixels.GetPixel(0, 0);
        for (int x = 0; x < pixels.Width; x++)
        {
            for (int y = 0; y < pixels.Height; y++)
            {
                System.Drawing.Color pixel = pixels.GetPixel(x, y);
                if (Math.Abs(pixel.R - fill.R) + Math.Abs(pixel.G - fill.G) + Math.Abs(pixel.B - fill.B) > 90)
                {
                    return true;
                }
            }
        }

        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    /// <summary>
    /// Tells whether a click at a point of the screen reaches an element: the element under the point is the element
    /// with the AutomationId, or one of its children.
    /// </summary>
    /// <param name="point">The point in screen pixels.</param>
    /// <param name="automationId">The AutomationId of the element.</param>
    /// <returns>True when the element gets the click.</returns>
    public bool Hits(System.Drawing.Point point, string automationId)
    {
        var walker = Automation.TreeWalkerFactory.GetRawViewWalker();
        for (AutomationElement? element = Automation.FromPoint(point); element is not null; element = walker.GetParent(element))
        {
            if (element.Properties.AutomationId.ValueOrDefault == automationId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resizes the main window of the app.
    /// </summary>
    /// <param name="width">The new width in physical pixels.</param>
    /// <param name="height">The new height in physical pixels.</param>
    public void ResizeWindow(int width, int height) =>
        Automation.FromHandle(WindowHandle).Patterns.Transform.Pattern.Resize(width, height);

    // =========================================================================
    // KEYBOARD INPUT
    // =========================================================================

    /// <summary>
    /// Types text into the app, after <see cref="EnsureForeground"/>.
    /// </summary>
    /// <param name="text">The text.</param>
    public void Type(string text)
    {
        EnsureForeground();
        Keyboard.Type(text);
    }

    /// <summary>
    /// Presses and releases each key in turn, after <see cref="EnsureForeground"/>.
    /// </summary>
    /// <param name="keys">The keys.</param>
    public void Type(params VirtualKeyShort[] keys)
    {
        EnsureForeground();
        Keyboard.Type(keys);
    }

    /// <summary>
    /// Presses the keys together, as a chord such as Ctrl+K, after <see cref="EnsureForeground"/>.
    /// </summary>
    /// <param name="keys">The keys, modifiers first.</param>
    public void TypeSimultaneously(params VirtualKeyShort[] keys)
    {
        EnsureForeground();
        Keyboard.TypeSimultaneously(keys);
    }

    /// <summary>
    /// Holds a key down, after <see cref="EnsureForeground"/>. <see cref="Release"/> lets it go.
    /// </summary>
    /// <param name="key">The key.</param>
    public void Press(VirtualKeyShort key)
    {
        EnsureForeground();
        Keyboard.Press(key);
    }

    /// <summary>
    /// Lets a held key go. The key goes to the window that has the keyboard, so no foreground check is done.
    /// </summary>
    /// <param name="key">The key.</param>
    public static void Release(VirtualKeyShort key) => Keyboard.Release(key);

    /// <summary>
    /// Brings a window of the app to the front, so that keys go to the app and not to another program. Windows lets a
    /// background process set the foreground only when it sent the last input, or shares the input of the foreground
    /// thread. So the method sends an empty mouse move and attaches to that thread for the call.
    /// </summary>
    /// <exception cref="AssertFailedException">Another process keeps the foreground for 3 s.</exception>
    public void EnsureForeground()
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (true)
        {
            nint foreground = GetForegroundWindow();
            _ = GetWindowThreadProcessId(foreground, out uint owner);
            if (owner == (uint)_process.Id)
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"The keyboard cannot reach the app: focus taken by {ProcessName(owner)}.");
            }

            _process.Refresh();
            uint thread = GetWindowThreadProcessId(foreground, out _);
            uint self   = GetCurrentThreadId();
            var input = new Input { Type = 0, Mouse = new MouseInput { Flags = 0x0001 } };
            _ = SendInput(1, [input], System.Runtime.InteropServices.Marshal.SizeOf<Input>());
            bool joined = thread != 0 && AttachThreadInput(self, thread, true);
            _ = SetForegroundWindow(WindowHandle);
            if (joined)
            {
                _ = AttachThreadInput(self, thread, false);
            }

            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Gives the name and ID of the process that owns the foreground window, for a failure message.
    /// </summary>
    /// <returns>The process, such as <c>LeafMail (1234)</c>.</returns>
    public static string ForegroundProcessName()
    {
        _ = GetWindowThreadProcessId(GetForegroundWindow(), out uint owner);
        return ProcessName(owner);
    }

    private static string ProcessName(uint id)
    {
        try
        {
            using var process = Process.GetProcessById((int)id);
            return $"{process.ProcessName} ({id})";
        }
        catch (ArgumentException)
        {
            return $"process {id}";
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint LoadCursorW(nint instance, nint name);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public nint Cursor;
        public System.Drawing.Point Position;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool join);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint Data;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    /// <summary>
    /// Closes the main window, or kills the app when the close fails. Then releases UI Automation and deletes the
    /// temp data folder.
    /// </summary>
    /// <returns>A task that completes when the cleanup is done.</returns>
    public async ValueTask DisposeAsync()
    {
        await QuitAsync();
        Automation.Dispose();

        // The store can still be closing, so the delete retries briefly.
        for (int attempt = 0; attempt < 20 && Directory.Exists(DataDir); attempt++)
        {
            try
            {
                Directory.Delete(DataDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(PollInterval);
            }
        }
    }

    // Closes the main window, or kills the app when the close fails.
    private async Task QuitAsync()
    {
        if (!_process.HasExited)
        {
            CloseMain();
            await _process.WaitForExitAsync().WaitAsync(ExitWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        // A hidden window or "Run in background" keeps the app. Exit of the tray menu quits it.
        if (!_process.HasExited)
        {
            _ = LaunchAgain("--exit");
            await _process.WaitForExitAsync().WaitAsync(QuitTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().WaitAsync(QuitTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _process.Dispose();
    }

    // Walks the UIA tree breadth-first and returns the first element that matches. The walk skips elements that it
    // has already seen, by runtime ID, and stops after 5000 visits. The visit count also ends a loop of panes that
    // share a 2-part id, which the seen set does not stop.
    private static AutomationElement? Search(AutomationElement root, Func<AutomationElement, bool> match)
    {
        var seen    = new HashSet<string>(StringComparer.Ordinal);
        var queue   = new Queue<AutomationElement>([root]);
        int visited = 0;
        while (queue.Count > 0 && visited++ < MaxSearchNodes)
        {
            AutomationElement element = queue.Dequeue();
            try
            {
                // The XAML host panes share one 2-part RuntimeId: while the search box shows its suggestions, the
                // popup host and the pane of the window content have the same id. Only longer ids are unique.
                int[] id = element.Properties.RuntimeId.Value;
                if (!seen.Add(string.Join('.', id)) && id.Length > 2)
                {
                    continue;
                }

                if (match(element))
                {
                    return element;
                }

                foreach (AutomationElement child in element.FindAllChildren())
                {
                    queue.Enqueue(child);
                }
            }
            catch (Exception ex) when (IsGone(ex))
            {
                // The element went away during the walk, so its subtree is gone too.
                continue;
            }
        }

        return null;
    }

    // Writes the control type, name and AutomationId of each element of the app windows, for failure messages.
    private string DumpWindows()
    {
        var lines = new System.Text.StringBuilder();
        foreach (AutomationElement window in TopLevel())
        {
            Write(window, 0);
        }

        return lines.ToString();

        void Write(AutomationElement element, int level)
        {
            try
            {
                lines.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{new string(' ', level * 2)}{element.Properties.ControlType.ValueOrDefault} '{SafeName(element)}' #{element.Properties.AutomationId.ValueOrDefault}");
                if (level < 12)
                {
                    foreach (AutomationElement child in element.FindAllChildren())
                    {
                        Write(child, level + 1);
                    }
                }
            }
            catch (Exception ex) when (IsGone(ex))
            {
                lines.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{new string(' ', level * 2)}(gone during the dump)");
            }
        }
    }

    // The top-level windows of the app process.
    private AutomationElement[] TopLevel()
    {
        if (_process.HasExited)
        {
            return [];
        }

        try
        {
            return Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_process.Id));
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return [];
        }
    }

    // Reads the Name of an element, or an empty string when the element is null or gone.
    private static string SafeName(AutomationElement? element)
    {
        try
        {
            return element?.Name ?? "";
        }
        catch (Exception ex) when (IsGone(ex))
        {
            return "";
        }
    }

    // UIA throws these exceptions when an element disappears during a call.
    private static bool IsGone(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException or FlaUI.Core.Exceptions.ElementNotAvailableException or FlaUI.Core.Exceptions.PropertyNotSupportedException or TimeoutException;

    // MAIL_APP_EXE points the tests to another build, such as a Native AOT publish with the test hooks. Otherwise the
    // exe sits under src/Mail.App/bin, and the search walks up from the test output folder.
    private static string? FindExe()
    {
        if (Environment.GetEnvironmentVariable("MAIL_APP_EXE") is { Length: > 0 } custom)
        {
            return File.Exists(custom) ? custom : null;
        }

        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, ExeRelativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
