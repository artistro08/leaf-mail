using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Mail.App.Windowing;

namespace Mail.App.Core;

/// <summary>
/// Gives the app access to the Rust core: the JSON calls, the events and the tiles of the reader.
/// </summary>
/// <remarks>
/// <para>
/// The core is a single object in the process, so this class is static. Every member is safe from any thread.
/// Each call runs on the thread pool, because a call can wait for IMAP.
/// </para>
/// <para>
/// The core calls the event callback on its sync thread, and also on the thread inside a call. The callback is a
/// static <c>UnmanagedCallersOnly</c> method, so no delegate must stay alive and Native AOT needs no marshalling stub.
/// It only parses the event and puts it on the UI thread.
/// </para>
/// </remarks>
internal static unsafe class CoreClient
{
    /// <summary>
    /// Raised on the UI thread for each event of the core: <c>changed</c> or <c>sync_status</c>.
    /// </summary>
    public static event Action<CoreEvent>? EventRaised;

    /// <summary>
    /// Opens the core on its data folder. Call it once, on the UI thread, before any call.
    /// </summary>
    /// <param name="config">The data folder, the offline switch and the password store.</param>
    /// <returns>0 when open, -1 for a bad config, -2 when the store does not open, -3 for a failure of the core.</returns>
    public static int Open(CoreConfig config) =>
        NativeMethods.Open(JsonSerializer.Serialize(config, CoreJson.Default.CoreConfig), &OnEvent);

    /// <summary>
    /// Stops the sync and closes the store. No event comes after this call.
    /// </summary>
    public static void Close() => NativeMethods.Close();

    /// <summary>
    /// Runs a request whose reply has a value.
    /// </summary>
    /// <typeparam name="T">The reply type, such as <see cref="AccountsReply"/>.</typeparam>
    /// <param name="request">A request record, such as <see cref="AccountsRequest"/>.</param>
    /// <returns>The reply, or null when the core replies <c>null</c>.</returns>
    /// <exception cref="CoreException">The core replied with an error.</exception>
    public static Task<T?> CallAsync<T>(object request)
        where T : class =>
        Task.Run(() => (T?)Call(request, TypeInfo(typeof(T))));

    /// <summary>
    /// Runs a request whose reply is <c>null</c>.
    /// </summary>
    /// <param name="request">A request record, such as <see cref="SyncNowRequest"/>.</param>
    /// <returns>A task that completes when the core is done.</returns>
    /// <exception cref="CoreException">The core replied with an error.</exception>
    public static Task CallAsync(object request) => Task.Run(() => Call(request, reply: null));

    /// <summary>
    /// Draws a band of an open document into a BGRA buffer.
    /// </summary>
    /// <param name="doc">The document from <see cref="RenderOpenRequest"/>.</param>
    /// <param name="y">The top of the band in device pixels.</param>
    /// <param name="height">The height of the band in device pixels.</param>
    /// <param name="bgra">
    /// The buffer: <c>ceil(width × scale) × height × 4</c> bytes for the last width and scale of the document.
    /// </param>
    /// <returns>0 when drawn, -1 when the document is not open, -2 for a bad buffer, -3 for a failure of the core.</returns>
    public static int RenderTile(ulong doc, uint y, uint height, Span<byte> bgra)
    {
        fixed (byte* pixels = bgra)
        {
            return NativeMethods.RenderTile(doc, y, height, pixels, (nuint)bgra.Length);
        }
    }

    /// <summary>
    /// Makes the Direct2D presenter of a <c>SwapChainPanel</c> (UI thread). See <see cref="NativeMethods.D2dCreate"/>.
    /// </summary>
    /// <param name="panel">The COM pointer of the panel.</param>
    /// <returns>The presenter, or 0.</returns>
    public static nuint D2dCreate(nint panel) => NativeMethods.D2dCreate(panel);

    /// <summary>
    /// Frees a presenter (UI thread).
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    public static void D2dDestroy(nuint presenter) => NativeMethods.D2dDestroy(presenter);

    /// <summary>
    /// Brings the presenter up to date with a document for this frame (UI thread), without the request queue. See
    /// <see cref="NativeMethods.D2dUpdate"/>.
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    /// <param name="doc">The document.</param>
    /// <param name="width">The viewport width in DIPs.</param>
    /// <param name="scale">The device pixels for each DIP.</param>
    /// <param name="flags">1 to send the scene, 2 to send every image again.</param>
    /// <param name="budgetMs">The longest wait for the layout.</param>
    /// <param name="layout">Gets the layout of the new scene on 0.</param>
    /// <returns>0 for a new scene, 1 when nothing changed, 2 while a layout still runs, negative on failure.</returns>
    public static int D2dUpdate(nuint presenter, ulong doc, float width, float scale, uint flags, uint budgetMs, out D2dLayout layout)
    {
        float* values = stackalloc float[5];
        int code = NativeMethods.D2dUpdate(presenter, doc, width, scale, flags, budgetMs, values);
        layout   = new D2dLayout(values[0], values[1], values[2], (uint)values[3], values[4] < 0 ? null : (uint)values[4]);
        return code;
    }

    /// <summary>
    /// Uploads waiting images of the last scene (UI thread). See <see cref="NativeMethods.D2dUpload"/>.
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    /// <param name="doc">The document.</param>
    /// <param name="budgetUs">The longest time to spend, in microseconds.</param>
    /// <returns>The count still waiting, or negative on failure.</returns>
    public static int D2dUpload(nuint presenter, ulong doc, uint budgetUs) => NativeMethods.D2dUpload(presenter, doc, budgetUs);

    /// <summary>
    /// Draws and presents a frame (UI thread). See <see cref="NativeMethods.D2dDraw"/>.
    /// </summary>
    /// <param name="presenter">The presenter.</param>
    /// <param name="top">The CSS px row of the document at the top of the swap chain.</param>
    /// <param name="width">The swap chain width in device pixels, or 0 to free the buffers.</param>
    /// <param name="height">The swap chain height in device pixels, or 0 to free the buffers.</param>
    /// <param name="scale">Device pixels per DIP.</param>
    /// <param name="paper">The paper as 0xAARRGGBB.</param>
    /// <param name="animate">True to play animated images.</param>
    /// <param name="nextMs">Gets the milliseconds until the next animation frame, or 0.</param>
    /// <returns>0 when drawn, -4 when the device was made again, other negatives on failure.</returns>
    public static int D2dDraw(nuint presenter, float top, uint width, uint height, float scale, uint paper, bool animate, out float nextMs)
    {
        float next = 0;
        int code   = NativeMethods.D2dDraw(presenter, top, width, height, scale, paper, animate ? 1 : 0, &next);
        nextMs     = next;
        return code;
    }

    // Sends the request and returns the ok value of the reply as `reply`, or null without a type. The reply is parsed
    // from its UTF-8 bytes in a pooled buffer, with no UTF-16 copy of it and no clone of its value, so a large reply
    // (a list, a GIF in base64) does not land on the large object heap two or three times.
    private static object? Call(object request, JsonTypeInfo? reply)
    {
        string json   = JsonSerializer.Serialize(request, TypeInfo(request.GetType()));
        nint native   = NativeMethods.Call(json);
        byte[] buffer;
        int length;
        try
        {
            ReadOnlySpan<byte> utf8 = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)native);
            length                  = utf8.Length;
            buffer                  = ArrayPool<byte>.Shared.Rent(length);
            utf8.CopyTo(buffer);
        }
        finally
        {
            NativeMethods.Free(native);
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (document.RootElement.TryGetProperty("error", out JsonElement error))
            {
                CoreError details = error.Deserialize(CoreJson.Default.CoreError)!;
                throw new CoreException(details.Kind, details.Message);
            }

            JsonElement ok = document.RootElement.GetProperty("ok");
            return reply is null ? null : ok.Deserialize(reply);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static JsonTypeInfo TypeInfo(Type type) =>
        CoreJson.Default.GetTypeInfo(type) ?? throw new ArgumentException($"{type.Name} is not in CoreJson.", nameof(type));

    // An exception that leaves this method stops the process. Thus the method catches all exceptions, logs them and
    // drops the event.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(byte* json)
    {
        try
        {
            // Parsed from its UTF-8 bytes, with no string copy of the event.
            if (JsonSerializer.Deserialize(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(json), CoreJson.Default.CoreEvent) is { } coreEvent)
            {
                _ = XamlHost.Dispatcher.TryEnqueue(() => EventRaised?.Invoke(coreEvent));
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }
}

/// <summary>
/// The error reply of a core call.
/// </summary>
internal sealed class CoreException : Exception
{
    /// <summary>
    /// Creates the error from the reply.
    /// </summary>
    /// <param name="kind">
    /// <c>auth</c>, <c>network</c>, <c>protocol</c>, <c>not_found</c>, <c>invalid</c>, <c>storage</c> or <c>gone</c>.
    /// </param>
    /// <param name="message">The text for the user.</param>
    public CoreException(string kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    /// <summary>
    /// Gets the kind of error.
    /// </summary>
    public string Kind { get; }
}
