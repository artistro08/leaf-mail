using Mail.App.Core;
using Windows.Storage;
using Windows.System;

namespace Mail.App.Views;

/// <summary>
/// Runs a Google sign-in: the core gives the Google page, the browser shows it, and the event
/// <c>google_sign_in</c> tells the result.
/// </summary>
/// <remarks>
/// Only one sign-in runs at a time: a new one cancels the one that waits, as the core does. The core has no cancel,
/// so a canceled sign-in that the user still finishes in the browser adds or changes the account. Its event then has
/// no wait and goes to <see cref="Unclaimed"/>, and the window reads the accounts again on each
/// <c>google_sign_in</c> event. All members run on the UI thread.
/// </remarks>
internal static class GoogleSignIn
{
    private static TaskCompletionSource<CoreEvent?>? s_wait;
    private static uint? s_account;

    static GoogleSignIn() => CoreClient.EventRaised += coreEvent =>
    {
        if (coreEvent.Event != "google_sign_in")
        {
            return;
        }

        // An event of another account is not the result of this sign-in.
        if (s_wait is { } wait && (s_account is null || coreEvent.Account is null || coreEvent.Account == s_account))
        {
            s_wait = null;
            _ = wait.TrySetResult(coreEvent);
            return;
        }

        Unclaimed?.Invoke(coreEvent);
    };

    /// <summary>
    /// Occurs for a <c>google_sign_in</c> event that no sign-in waits for, such as one that the user canceled and then
    /// finished in the browser.
    /// </summary>
    internal static event Action<CoreEvent>? Unclaimed;

    /// <summary>
    /// Gets the account whose sign-in waits for the browser, or null when none waits or the sign-in adds an account.
    /// </summary>
    internal static uint? WaitingFor => s_wait is null ? null : s_account;

    /// <summary>
    /// Starts a sign-in, opens the Google page in the browser and waits until the browser part ends.
    /// </summary>
    /// <param name="account">The account to sign in again or to switch to Google sign-in, or null for a new account.</param>
    /// <returns>The <c>google_sign_in</c> event, or null when the sign-in was canceled.</returns>
    /// <exception cref="CoreException">The core did not start the sign-in, for example because no client is saved.</exception>
    internal static async Task<CoreEvent?> RunAsync(uint? account)
    {
        Cancel();
        var wait  = new TaskCompletionSource<CoreEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        s_wait    = wait;
        s_account = account;
        GoogleSignInReply? reply;
        try
        {
            reply = await CoreClient.CallAsync<GoogleSignInReply>(new GoogleSignInRequest(account));
        }
        catch (CoreException)
        {
            if (s_wait == wait)
            {
                s_wait = null;
            }

            throw;
        }

        // A newer sign-in or a Cancel during the call already ended this wait.
        if (s_wait == wait)
        {
            if (reply is null)
            {
                Cancel();
            }
            else
            {
                await MailCanvas.OpenLinkAsync(new Uri(reply.Url));
            }
        }

        return await wait.Task;
    }

    /// <summary>
    /// Stops the wait of the sign-in that runs. Its <see cref="RunAsync"/> then gives null.
    /// </summary>
    internal static void Cancel()
    {
        if (s_wait is { } wait)
        {
            s_wait = null;
            _ = wait.TrySetResult(null);
        }
    }

    /// <summary>
    /// Opens the README.md next to the app, which has the steps to make a Google client. A test run writes the path to
    /// <c>opened-link.txt</c> in place of opening it.
    /// </summary>
    /// <returns>An error text when the file is missing or does not open, else null.</returns>
    internal static async Task<string?> OpenHelpAsync()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "README.md");
        if (TestHooks.DataDir is { } dataDir)
        {
            await File.WriteAllTextAsync(Path.Combine(dataDir, "opened-link.txt"), path);
            return null;
        }

        if (!File.Exists(path))
        {
            return "Can't find README.md next to Leaf Mail.";
        }

        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            return await Launcher.LaunchFileAsync(file) ? null : "Can't open README.md.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error(ex, handled: true);
            return "Can't open README.md.";
        }
    }
}
