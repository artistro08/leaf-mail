using Mail.App.Background;
using Mail.App.Windowing;

namespace Mail.App;

/// <summary>
/// Holds the entry point. It replaces the Main that XAML generates, so only a single copy of the app runs for each
/// data folder.
/// </summary>
/// <remarks>
/// A second launch sends its flags to the running copy through <see cref="SingleInstance"/>, then exits. The running
/// copy then shows its window. A launch by the URL scheme of <see cref="UrlScheme"/> sends no flags. The names hold a
/// hash of the data folder, so a Release copy, a Debug copy and each UI test run never collide.
/// </remarks>
public static class Program
{
    /// <summary>
    /// Gets the single instance of this copy. It is null until <see cref="Main"/> claims it.
    /// </summary>
    internal static SingleInstance? Instance { get; private set; }

    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // Test flags that are not usable stop the app before any UI or data access.
        if (!TestHooks.Valid)
        {
            Environment.Exit(2);
            return;
        }

        // An elevated copy gets no Windows notifications, so it starts again as the user and exits. A test run does this
        // only with --test-unelevate, so the test keeps the process it started.
        // The package gives its own identity to the notifications, and an elevated package launch is rare enough to run as
        // it is.
        if (!App.Packaged)
        {
            if ((TestHooks.DataDir is null || TestHooks.Unelevate) && Unelevated.Relaunch())
            {
                return;
            }

            // The identity of the notifications. It must come before the first window.
            _ = BackgroundInterop.SetCurrentProcessExplicitAppUserModelID(App.AppUserModelId);
        }

        // A launch by the <scheme>: link is a plain launch: it only shows the window, and no part of the link is read.
        string[] args = Environment.GetCommandLineArgs()[1..];
        if (args.Any(arg => arg.StartsWith(App.AppScheme + ":", StringComparison.OrdinalIgnoreCase)))
        {
            args = [];
        }

        using SingleInstance? instance = SingleInstance.Claim(App.DataDir, args);
        if (instance is null || TestHooks.IsCommand(args))
        {
            return;
        }

        // The first launch readies WinUI 2.8 and the dispatcher of the UI thread. Then it makes the app, which starts
        // XAML, and runs the message loop until the window closes.
        Instance = instance;
        XamlHost.Start();
        var app = new App();
        if (App.OpenCore())
        {
            // The core must close on every exit, also after an error, so the sync thread stops.
            try
            {
                app.Launch(args.Contains(StartupKey.BackgroundFlag, StringComparer.OrdinalIgnoreCase) || StartupKey.LaunchedAtSignIn);
                XamlWindow.RunMessageLoop();
            }
            finally
            {
                // No second launch can reach a copy that quits. A later launch waits for the mutex instead.
                instance.StopListening();
                App.Shutdown();
            }
        }
    }
}
