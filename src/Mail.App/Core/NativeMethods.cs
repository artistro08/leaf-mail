using System.Runtime.InteropServices;

namespace Mail.App.Core;

/// <summary>
/// Holds the C ABI of the Rust core, <c>mail_core.dll</c>. The strings are UTF-8 and end in a null.
/// </summary>
/// <remarks>
/// <see cref="CoreClient"/> is the only caller. The core is a single object in the process. Each call is safe from
/// any thread.
/// </remarks>
internal static unsafe partial class NativeMethods
{
    private const string Core = "mail_core";

    /// <summary>
    /// Opens the core on a data folder. A second open closes the first core.
    /// </summary>
    /// <param name="configJson">The config JSON (<c>data_dir</c>, <c>offline</c>, <c>credentials</c>).</param>
    /// <param name="onEvent">Gets each event JSON, on the sync thread or on the thread inside a call.</param>
    /// <returns>0 when open, -1 for bad config JSON, -2 when the store does not open, -3 for a panic.</returns>
    [LibraryImport(Core, EntryPoint = "mail_open", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string configJson, delegate* unmanaged[Cdecl]<byte*, void> onEvent);

    /// <summary>
    /// Runs one request and returns its reply JSON. The reply is never null. Free it with <see cref="Free"/>.
    /// </summary>
    /// <param name="requestJson">The request JSON, such as <c>{"op":"account"}</c>.</param>
    /// <returns>The reply, <c>{"ok": value}</c> or <c>{"error": {"kind", "message"}}</c>.</returns>
    [LibraryImport(Core, EntryPoint = "mail_call", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Call(string requestJson);

    /// <summary>
    /// Frees a reply of <see cref="Call"/>.
    /// </summary>
    /// <param name="reply">The reply.</param>
    [LibraryImport(Core, EntryPoint = "mail_free")]
    public static partial void Free(nint reply);

    /// <summary>
    /// Draws a band of an open document into a BGRA buffer.
    /// </summary>
    /// <param name="doc">The document from <c>render_open</c>.</param>
    /// <param name="y">The top of the band in device pixels.</param>
    /// <param name="height">The height of the band in device pixels.</param>
    /// <param name="bgra">The buffer.</param>
    /// <param name="length">
    /// The buffer length: <c>ceil(width × scale) × height × 4</c> for the last width and scale of the document.
    /// </param>
    /// <returns>0 when drawn, -1 when the core or the document is not open, -2 for a bad buffer, -3 for a panic.</returns>
    [LibraryImport(Core, EntryPoint = "mail_render_tile")]
    public static partial int RenderTile(ulong doc, uint y, uint height, byte* bgra, nuint length);

    /// <summary>
    /// Makes the Direct2D presenter of a <c>SwapChainPanel</c>. Call it on the UI thread of the panel.
    /// </summary>
    /// <param name="panel">The COM pointer of the panel.</param>
    /// <returns>The presenter, or 0 when Direct3D or Direct2D does not start, WARP included.</returns>
    [LibraryImport(Core, EntryPoint = "mail_d2d_create")]
    public static partial nuint D2dCreate(nint panel);

    /// <summary>
    /// Frees a presenter and detaches its swap chain from the panel.
    /// </summary>
    /// <param name="presenter">The presenter from <see cref="D2dCreate"/>.</param>
    [LibraryImport(Core, EntryPoint = "mail_d2d_destroy")]
    public static partial void D2dDestroy(nuint presenter);

    /// <summary>
    /// Lays out an open document again when its width or scale changed, and gives the presenter a new scene then or
    /// when asked, synchronously, waiting for the layout at most the budget.
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    /// <param name="doc">The document from <c>render_open</c>, opened with <c>direct_write</c>.</param>
    /// <param name="width">The viewport width in DIPs.</param>
    /// <param name="scale">The device pixels for each DIP.</param>
    /// <param name="flags">1 to send the scene even when the layout did not change, 2 to send every image again.</param>
    /// <param name="budgetMs">The longest wait for the layout, in milliseconds.</param>
    /// <param name="layout">Gets five numbers on 0: layout width, scale, content width, height in device pixels, and
    /// history gap top in device pixels or -1.</param>
    /// <returns>0 for a new scene, 1 when nothing changed, 2 while a layout still runs, -1 when the document is not
    /// open, -2 when the presenter rejects the scene, -3 for a panic, -4 when the device was made again (update with
    /// flag 2), -5 when it does not come back.</returns>
    [LibraryImport(Core, EntryPoint = "mail_d2d_update")]
    public static partial int D2dUpdate(nuint presenter, ulong doc, float width, float scale, uint flags, uint budgetMs, float* layout);

    /// <summary>
    /// Uploads the waiting images of the last scene to the presenter, one at a time, for at most the budget. The
    /// presenter draws a placeholder for an image until it is there.
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    /// <param name="doc">The document.</param>
    /// <param name="budgetUs">The longest time to spend, in microseconds.</param>
    /// <returns>The count of images still waiting, -1 when the document is not open, -4 when the device was made again,
    /// -5 when it does not come back.</returns>
    [LibraryImport(Core, EntryPoint = "mail_d2d_upload")]
    public static partial int D2dUpload(nuint presenter, ulong doc, uint budgetUs);

    /// <summary>
    /// Draws the scene into the swap chain and presents it. A width or height of 0 frees the buffers.
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    /// <param name="top">The CSS px row of the document at the top of the swap chain.</param>
    /// <param name="width">The width of the swap chain in device pixels.</param>
    /// <param name="height">The height of the swap chain in device pixels.</param>
    /// <param name="scale">Device pixels per DIP.</param>
    /// <param name="paper">The paper as 0xAARRGGBB.</param>
    /// <param name="animate">Nonzero to play animated images.</param>
    /// <param name="nextMs">Gets the milliseconds until the next animation frame, or 0.</param>
    /// <returns>0 when drawn, 1 when the last frame is still queued (draw on the next frame), -4 when the device was made
    /// again (update with flag 2), -5 when it does not come back, other negatives on failure.</returns>
    [LibraryImport(Core, EntryPoint = "mail_d2d_draw")]
    public static partial int D2dDraw(nuint presenter, float top, uint width, uint height, float scale, uint paper, int animate, float* nextMs);

    /// <summary>
    /// Stops the sync, then closes the documents and the store. No event comes after this call.
    /// </summary>
    [LibraryImport(Core, EntryPoint = "mail_close")]
    public static partial void Close();
}
