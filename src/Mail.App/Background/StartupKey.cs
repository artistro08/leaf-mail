using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using StartupTask = Windows.ApplicationModel.StartupTask;
using StartupTaskState = Windows.ApplicationModel.StartupTaskState;

namespace Mail.App.Background;

/// <summary>
/// Starts the app at sign-in, or stops it. Without a package, that is the value <c>"Leaf Mail"</c> under
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>, which holds <c>"&lt;exe&gt;" --background</c>. The MSIX
/// package uses its startup task <see cref="TaskId"/> instead.
/// </summary>
/// <remarks>
/// Only Release writes the real Run key. A Debug build writes to the test key of <see cref="TestHooks.RunKey"/>, and
/// without it writes nothing, so development and test runs never start at sign-in.
/// </remarks>
/// <seealso href="https://learn.microsoft.com/windows/win32/setupapi/run-and-runonce-registry-keys"/>
/// <seealso href="https://learn.microsoft.com/uwp/api/windows.applicationmodel.startuptask"/>
internal static class StartupKey
{
    /// <summary>
    /// The flag that the Run value gives. The app then starts with its window hidden.
    /// </summary>
    internal const string BackgroundFlag = "--background";

    /// <summary>
    /// The startup task of the package manifest (scripts/AppxManifest.xml).
    /// </summary>
    internal const string TaskId = "LeafMailStartup";

    private const string ValueName = "Leaf Mail";

#if EnableTestHooks
    private static string? KeyPath => TestHooks.RunKey;
#else
    private static string? KeyPath => @"Software\Microsoft\Windows\CurrentVersion\Run";
#endif

    /// <summary>
    /// Gets whether the startup task of the package started this launch. It starts the app with no flags, so this
    /// takes the place of <see cref="BackgroundFlag"/>.
    /// </summary>
    internal static bool LaunchedAtSignIn =>
        App.Packaged && AppInstance.GetCurrent().GetActivatedEventArgs().Kind == ExtendedActivationKind.StartupTask;

    /// <summary>
    /// Starts the app at sign-in, or stops it. A failure goes to the log only.
    /// </summary>
    /// <param name="enabled">True to start the app at sign-in.</param>
    internal static void Apply(bool enabled)
    {
        // The Run value of a copy without a package goes, so the app never starts twice.
        if (App.Packaged)
        {
            SetRunValue(false);
            _ = SetTaskAsync(enabled);
            return;
        }

        SetRunValue(enabled);
    }

    private static void SetRunValue(bool enabled)
    {
        if (KeyPath is not { } path)
        {
            return;
        }

        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(path);
            if (enabled)
            {
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {BackgroundFlag}");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // A task that the user turned off in Settings > Apps > Startup stays off: only the user can turn it on again there.
    private static async Task SetTaskAsync(bool enabled)
    {
        try
        {
            StartupTask task = await StartupTask.GetAsync(TaskId);
            if (enabled && task.State == StartupTaskState.Disabled)
            {
                _ = await task.RequestEnableAsync();
            }
            else if (!enabled && task.State == StartupTaskState.Enabled)
            {
                task.Disable();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }
}
