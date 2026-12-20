using Microsoft.Win32;

namespace Mail.App.Background;

/// <summary>
/// Registers the URL scheme of the app for the current user, so the page after the Google sign-in can bring Leaf Mail
/// forward with its <c>&lt;scheme&gt;:</c> link.
/// </summary>
/// <remarks>
/// The key is <c>HKCU\Software\Classes\&lt;scheme&gt;</c>: the default value <c>URL:Leaf Mail</c>, the value
/// <c>URL Protocol</c>, <c>DefaultIcon</c> and <c>shell\open\command</c> = <c>"&lt;exe&gt;" "%1"</c>. A launch by the
/// link is a plain second launch: <see cref="Program"/> drops its flags, and the running copy shows its window. A test
/// run writes no key: it records <c>&lt;scheme&gt;|&lt;command&gt;</c> in <c>protocol.txt</c>.
/// </remarks>
/// <seealso href="https://learn.microsoft.com/previous-versions/windows/internet-explorer/ie-developer/platform-apis/aa767914(v=vs.85)"/>
internal static class UrlScheme
{
    /// <summary>
    /// Writes the key of the scheme. Only values that differ are written. A failure goes to the log only.
    /// </summary>
    /// <param name="scheme">The scheme, such as <c>leaf-mail</c>.</param>
    /// <param name="exePath">The full path of this exe.</param>
    internal static void Register(string scheme, string exePath)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            return;
        }

        string command = $"\"{exePath}\" \"%1\"";
        if (TestHooks.DataDir is not null)
        {
            TestHooks.Record("protocol.txt", $"{scheme}|{command}", append: false);
            return;
        }

        try
        {
            // The package manifest declares the scheme. The key of a copy without a package would win over it.
            if (App.Packaged)
            {
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{scheme}", throwOnMissingSubKey: false);
                return;
            }

            using RegistryKey key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{scheme}");
            Set(key, "", "URL:Leaf Mail");
            Set(key, "URL Protocol", "");
            using (RegistryKey icon = key.CreateSubKey("DefaultIcon"))
            {
                Set(icon, "", $"\"{exePath}\",0");
            }

            using RegistryKey open = key.CreateSubKey(@"shell\open\command");
            Set(open, "", command);

            // A DelegateExecute value, left by another app that had this name, wins over the command.
            if (open.GetValue("DelegateExecute") is not null)
            {
                open.DeleteValue("DelegateExecute");
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    private static void Set(RegistryKey key, string name, string value)
    {
        if (key.GetValue(name) as string != value)
        {
            key.SetValue(name, value);
        }
    }
}
