using Mail.App.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Shows the app-wide Google client: the state, a help link, the client ID, the client secret, Save and Clear.
/// Settings shows it, and the first sign-in shows it in an Expander, because Settings is not there yet.
/// </summary>
/// <remarks>
/// <para>
/// The core keeps the client ID in the data folder and the secret in Credential Manager. It never gives the secret
/// back, so the secret box stays empty and says "Saved" when a client is saved. Save with an empty secret and the
/// same client ID keeps the saved client. Save with both fields empty deletes nothing: only Clear does. A reload of
/// the page keeps what the user types.
/// </para>
/// <para>
/// A change of the client, and Clear, sets every account that signs in with Google to Reconnect. Clear asks first.
/// </para>
/// </remarks>
public sealed partial class GoogleClientForm : UserControl
{
    private string _savedId = "";

    /// <summary>
    /// Creates the form. <see cref="LoadAsync"/> fills it.
    /// </summary>
    public GoogleClientForm() => InitializeComponent();

    /// <summary>
    /// Occurs after Save or Clear changed the client, with true when a client is saved now.
    /// </summary>
    internal event Action<bool>? Saved;

    /// <summary>
    /// Gets whether a client is saved.
    /// </summary>
    internal bool Configured { get; private set; }

    /// <summary>
    /// Reads the client from the core.
    /// </summary>
    /// <returns>True when a client is saved.</returns>
    /// <exception cref="CoreException">The core did not give the client.</exception>
    internal async Task<bool> LoadAsync()
    {
        Show(await CoreClient.CallAsync<OauthConfigReply>(new OauthConfigGetRequest()), saved: false);
        return Configured;
    }

    /// <summary>
    /// Puts the focus on the client ID.
    /// </summary>
    internal bool FocusClientId() => ClientIdBox.Focus(FocusState.Programmatic);

    // The client ID box takes the saved ID only while it still shows the ID saved before, so a reload keeps a typed
    // ID. The secret box empties only after a save.
    private void Show(OauthConfigReply? reply, bool saved)
    {
        string newId = reply?.ClientId ?? "";
        if (saved || ClientIdBox.Text.Trim() == _savedId)
        {
            ClientIdBox.Text = newId;
        }

        if (saved)
        {
            SecretBox.Password = "";
            ShowError("");
        }

        Configured                = reply?.Configured == true;
        _savedId                  = newId;
        SecretBox.PlaceholderText = Configured ? "Saved" : "";
        StateText.Text            = Configured ? "Ready" : "Not set up";
        ClearButton.IsEnabled     = Configured;
    }

    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void OnHelpClick(object sender, RoutedEventArgs e) => ShowError(await GoogleSignIn.OpenHelpAsync() ?? "");

    // An empty secret keeps the saved one when the client ID did not change.
    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string id     = ClientIdBox.Text.Trim();
        string secret = SecretBox.Password.Trim();
        if (id.Length == 0 && secret.Length == 0)
        {
            ShowError("Enter the client ID and the client secret.");
            return;
        }

        if (Configured && secret.Length == 0 && id == _savedId)
        {
            ShowError("");
            return;
        }

        Save(id, secret);
    }

    // A UI entry point is async void. See OnHelpClick.
    private async void OnClearClick(object sender, RoutedEventArgs e)
    {
        ContentDialog dialog = Dialogs.Confirm(this, "GoogleClearDialog", "Clear Google sign-in?",
            "Accounts that sign in with Google stop getting mail until you save a client and sign in to them again.", "Clear", "Cancel");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            Save("", "");
        }
    }

    // Two empty values delete the client. The buttons stay off while the core works.
    // A UI entry point is async void. See OnHelpClick.
    private async void Save(string id, string secret)
    {
        SaveButton.IsEnabled  = false;
        ClearButton.IsEnabled = false;
        try
        {
            Show(await CoreClient.CallAsync<OauthConfigReply>(new OauthConfigRequest(id, secret)), saved: true);
            Saved?.Invoke(Configured);
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            SaveButton.IsEnabled  = true;
            ClearButton.IsEnabled = Configured;
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text       = text;
        ErrorText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
