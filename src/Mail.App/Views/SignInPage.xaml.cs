using Mail.App.Core;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace Mail.App.Views;

/// <summary>
/// Shows the Gmail sign-in: Sign in with Google, or an address and an app password.
/// </summary>
/// <remarks>
/// <para>
/// The core checks the login over IMAP, saves the password and starts the sync. Google shows an app password in groups
/// with spaces, so the page removes all whitespace before it sends the password. The button is off while the core
/// works. A refused sign-in shows its reason in <c>SignInError</c>.
/// </para>
/// <para>
/// Sign in with Google is on only when the app-wide Google client is saved. Otherwise a hint shows: Add account links
/// to the Google sign-in section of Settings, and the first sign-in shows the client in an Expander. While the browser
/// shows the Google page, the page says so and offers Cancel. A failed Google sign-in shows its reason in
/// <c>SignInGoogleError</c>.
/// </para>
/// </remarks>
public sealed partial class SignInPage : UserControl
{
    private readonly Action<Account> _signedIn;
    private readonly Action? _cancel;
    private readonly Action? _setUpGoogle;
    private readonly Account? _stored;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="signedIn">Gets the account after a sign-in.</param>
    /// <param name="stored">
    /// The stored account when its password stopped working, or null. The page then takes only its address, and the
    /// core replaces the password and keeps the mail.
    /// </param>
    /// <param name="cancel">
    /// Goes back to where the user was, or null for the first sign-in, which has no Cancel.
    /// </param>
    /// <param name="setUpGoogle">
    /// Shows the Google sign-in section of Settings, or null for the first sign-in, which shows the client on the page.
    /// </param>
    internal SignInPage(Action<Account> signedIn, Account? stored = null, Action? cancel = null, Action? setUpGoogle = null)
    {
        _signedIn    = signedIn;
        _cancel      = cancel;
        _setUpGoogle = setUpGoogle;
        _stored      = stored;
        InitializeComponent();
        CancelLink.Visibility = cancel is null ? Visibility.Collapsed : Visibility.Visible;
        GoogleForm.Saved     += ShowGoogle;
        Loaded               += (_, _) => GoogleSignIn.Unclaimed += OnUnclaimedSignIn;
        Unloaded             += (_, _) => GoogleSignIn.Unclaimed -= OnUnclaimedSignIn;
        LoadGoogle();
        if (stored is not null)
        {
            EmailBox.Text = stored.Email;
            ShowError("Gmail didn't accept the saved app password. Enter a new one.");
        }
        else if (cancel is not null)
        {
            TitleText.Text = "Add a Gmail account";
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        GoogleSignIn.Cancel();
        _cancel?.Invoke();
    }

    private void OnGoogleSettingsClick(object sender, RoutedEventArgs e)
    {
        GoogleSignIn.Cancel();
        _setUpGoogle?.Invoke();
    }

    private void OnGoogleCancelClick(object sender, RoutedEventArgs e) => GoogleSignIn.Cancel();

    // A failed read shows the hint, so the user can still set up the client.
    // A UI entry point is async void. See SignIn.
    private async void LoadGoogle()
    {
        bool configured = false;
        try
        {
            configured = await GoogleForm.LoadAsync();
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }

        ShowGoogle(configured);
    }

    // Without a client: the link to Settings, or on the first sign-in the client in the Expander. The Expander stays
    // after a save, so the user can change the client.
    private void ShowGoogle(bool configured)
    {
        GoogleButton.IsEnabled        = configured && GoogleWait.Visibility == Visibility.Collapsed;
        GoogleHint.Visibility         = configured ? Visibility.Collapsed : Visibility.Visible;
        GoogleSettingsLink.Visibility = _setUpGoogle is null ? Visibility.Collapsed : Visibility.Visible;
        if (_setUpGoogle is null)
        {
            GoogleSetup.Visibility = Visibility.Visible;
            GoogleSetup.IsExpanded = GoogleSetup.IsExpanded && !configured;
        }
    }

    // The page waits for the browser. A new account or a switched account then goes to signedIn, which reads the
    // accounts again. A canceled sign-in shows nothing.
    // A UI entry point is async void. See SignIn.
    private async void OnGoogleClick(object sender, RoutedEventArgs e)
    {
        ShowGoogleError("");
        ShowError("");
        ShowGoogleWait(true);
        try
        {
            CoreEvent? result = await GoogleSignIn.RunAsync(_stored?.Number);
            if (result?.State == "connected")
            {
                _signedIn(new Account(result.Account ?? 0, result.Email ?? ""));
            }
            else if (result?.State == "error")
            {
                ShowGoogleError(result.Error?.Message ?? "Google sign-in didn't finish.");
            }
        }
        catch (CoreException ex)
        {
            ShowGoogleError(ex.Message);
        }
        finally
        {
            ShowGoogleWait(false);
        }
    }

    // A sign-in that the user canceled and then finished in the browser counts as the sign-in of this page.
    private void OnUnclaimedSignIn(CoreEvent result)
    {
        if (result.State == "connected")
        {
            _signedIn(new Account(result.Account ?? 0, result.Email ?? ""));
        }
    }

    private void ShowGoogleWait(bool waiting)
    {
        GoogleWait.Visibility  = waiting ? Visibility.Visible : Visibility.Collapsed;
        GoogleRing.IsActive    = waiting;
        GoogleButton.IsEnabled = !waiting && GoogleForm.Configured;
    }

    private void ShowGoogleError(string text)
    {
        GoogleErrorText.Text       = text;
        GoogleErrorText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSignInClick(object sender, RoutedEventArgs e) => SignIn();

    private void OnPasswordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && SignInButton.IsEnabled)
        {
            e.Handled = true;
            SignIn();
        }
    }

    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    // App.OnEscapedException then logs it. The button comes back on after each failure.
    private async void SignIn()
    {
        // A new password is only for its own account. Another address would add an account here.
        string email = EmailBox.Text.Trim();
        if (_stored is not null && !email.Equals(_stored.Email, StringComparison.OrdinalIgnoreCase))
        {
            ShowError("To add another account, use Add account in Settings.");
            return;
        }

        SignInButton.IsEnabled = false;
        ShowError("");
        bool signedIn = false;
        try
        {
            string password  = string.Concat(PasswordBox.Password.Where(c => !char.IsWhiteSpace(c)));
            Account? account = await CoreClient.CallAsync<Account>(new SignInRequest(email, password));
            if (account is not null)
            {
                signedIn = true;
                _signedIn(account);
            }
        }
        catch (CoreException ex)
        {
            // An [ALERT] text from Gmail tells the user what to do, for example to log in once in a web browser.
            ShowError(ex.Kind switch
            {
                "auth" when ex.Message.StartsWith("[ALERT]", StringComparison.Ordinal) => ex.Message,
                "auth"    => "That app password didn't work. Check it and try again.",
                "network" => "Can't reach Gmail. Check your connection.",
                _         => ex.Message,
            });
        }
        finally
        {
            if (!signedIn)
            {
                SignInButton.IsEnabled = true;
            }
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text       = text;
        ErrorText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
