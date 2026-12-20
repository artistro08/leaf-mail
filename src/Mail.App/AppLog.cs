using System.Globalization;

namespace Mail.App;

/// <summary>
/// Writes the errors that escape the UI to <c>mail.log</c> in the data folder.
/// </summary>
/// <remarks>
/// A line holds the time, the error type, the HRESULT and the stack. It never holds the message of the error, because
/// the message can hold mail content.
/// </remarks>
internal static class AppLog
{
    private static string? s_file;

    /// <summary>
    /// Gets or sets the kind of page that shows, such as <c>smart</c>, <c>bundle</c> or <c>label</c>, for the error lines.
    /// It never holds a label name or an address.
    /// </summary>
    public static string Page { get; set; } = "";

    /// <summary>
    /// Sets the data folder that holds the log.
    /// </summary>
    /// <param name="dataDir">The data folder.</param>
    public static void Start(string dataDir) => s_file = Path.Combine(dataDir, "mail.log");

    /// <summary>
    /// Writes an error to the log.
    /// </summary>
    /// <param name="error">The error.</param>
    /// <param name="handled">True when the app continues after the error.</param>
    public static void Error(Exception? error, bool handled)
    {
        // A layout cycle has no managed stack, so its platform message (no mail content) and the page tell where it was.
        string cycle = error?.HResult == LayoutCycle ? $" page={Page} message={error.Message}" : "";
        Write($"{error?.GetType().Name ?? "Unknown"} 0x{error?.HResult ?? 0:X8} handled={handled}{cycle}{Environment.NewLine}{error?.StackTrace}");
    }

    /// <summary>
    /// Writes a line to the log.
    /// </summary>
    /// <param name="text">The text. It must not hold mail content or a password.</param>
    public static void Note(string text) => Write(text);

    // 0x802B0014: XAML stopped the layout after too many passes.
    private const int LayoutCycle = unchecked((int)0x802B0014);

    private static void Write(string text)
    {
        if (s_file is null)
        {
            return;
        }

        string line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:O} {text}{Environment.NewLine}");
        try
        {
            File.AppendAllText(s_file, line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The log is only a help. A locked or read-only file must not stop the app.
            System.Diagnostics.Debug.WriteLine($"mail.log write failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
        }
    }
}
