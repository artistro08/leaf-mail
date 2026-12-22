using System.ComponentModel;
using System.Runtime.InteropServices;
using Mail.App.Core;

namespace Mail.App.Windowing;

/// <summary>
/// Shows the print dialog of Windows, which picks the printer, its paper, the copies and the pages.
/// </summary>
/// <remarks>
/// The app is a desktop app with XAML Islands, so it uses the Win32 dialog
/// (https://learn.microsoft.com/windows/win32/api/commdlg/nf-commdlg-printdlgexw), not the print manager of UWP.
/// </remarks>
internal static unsafe partial class PrintDialog
{
    private const uint PD_NOSELECTION                = 0x4;
    private const uint PD_PAGENUMS                   = 0x2;
    private const uint PD_RETURNDC                   = 0x100;
    private const uint PD_USEDEVMODECOPIESANDCOLLATE = 0x40000;
    private const uint PD_HIDEPRINTTOFILE            = 0x100000;
    private const uint PD_NOCURRENTPAGE              = 0x800000;
    private const uint PD_RESULT_PRINT               = 1;
    private const uint START_PAGE_GENERAL            = 0xFFFFFFFF;

    // The most page ranges that the user can type, such as "1-2, 5".
    private const int MaxRanges = 16;

    /// <summary>
    /// Asks how to print. The dialog has its own thread, because it runs a message loop, which must not run inside a
    /// XAML event. It is modal to the owner window.
    /// </summary>
    /// <param name="owner">The window that the dialog belongs to.</param>
    /// <returns>The printer and the pages, or null when the user cancels.</returns>
    /// <exception cref="Win32Exception">The dialog did not open.</exception>
    public static Task<PrintChoice?> ShowAsync(nint owner)
    {
        var done   = new TaskCompletionSource<PrintChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(Show(owner));
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name         = "Print dialog",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static PrintChoice? Show(nint owner)
    {
        PRINTPAGERANGE* ranges = stackalloc PRINTPAGERANGE[MaxRanges];
        var dialog             = new PRINTDLGEXW
        {
            lStructSize    = (uint)sizeof(PRINTDLGEXW),
            hwndOwner      = owner,
            Flags          = PD_RETURNDC | PD_USEDEVMODECOPIESANDCOLLATE | PD_NOSELECTION | PD_NOCURRENTPAGE | PD_HIDEPRINTTOFILE,
            nMaxPageRanges = MaxRanges,
            lpPageRanges   = ranges,
            nMinPage       = 1,
            // The count of pages depends on the paper, so it is not known yet
            nMaxPage       = 9999,
            nCopies        = 1,
            nStartPage     = START_PAGE_GENERAL,
        };
        int result = PrintDlgExW(&dialog);
        _          = GlobalFree(dialog.hDevMode);
        _          = GlobalFree(dialog.hDevNames);
        if (result < 0)
        {
            throw new Win32Exception(result);
        }

        if (dialog.dwResultAction != PD_RESULT_PRINT)
        {
            Close(dialog.hDC);
            return null;
        }

        // No ranges means all pages
        var pages = new List<PageRange>();
        for (int i = 0; (dialog.Flags & PD_PAGENUMS) != 0 && i < dialog.nPageRanges; i++)
        {
            pages.Add(new PageRange(ranges[i].nFromPage, ranges[i].nToPage));
        }

        return new PrintChoice(dialog.hDC, pages);
    }

    /// <summary>
    /// Closes the printer of a <see cref="PrintChoice"/>.
    /// </summary>
    /// <param name="printer">The device context, or 0.</param>
    public static void Close(nint printer)
    {
        if (printer != 0)
        {
            _ = DeleteDC(printer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PRINTPAGERANGE
    {
        public uint nFromPage;
        public uint nToPage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PRINTDLGEXW
    {
        public uint lStructSize;
        public nint hwndOwner;
        public nint hDevMode;
        public nint hDevNames;
        public nint hDC;
        public uint Flags;
        public uint Flags2;
        public uint ExclusionFlags;
        public uint nPageRanges;
        public uint nMaxPageRanges;
        public PRINTPAGERANGE* lpPageRanges;
        public uint nMinPage;
        public uint nMaxPage;
        public uint nCopies;
        public nint hInstance;
        public nint lpPrintTemplateName;
        public nint lpCallback;
        public uint nPropertyPages;
        public nint lphPropertyPages;
        public uint nStartPage;
        public uint dwResultAction;
    }

    [LibraryImport("comdlg32.dll")]
    private static partial int PrintDlgExW(PRINTDLGEXW* dialog);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint dc);
}

/// <summary>
/// The printer and the pages from the print dialog.
/// </summary>
/// <param name="Printer">The device context of the printer. <see cref="PrintDialog.Close"/> frees it.</param>
/// <param name="Pages">The pages to print, or none for all of them.</param>
internal sealed record PrintChoice(nint Printer, IReadOnlyList<PageRange> Pages);
