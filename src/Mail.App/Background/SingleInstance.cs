using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace Mail.App.Background;

/// <summary>
/// Keeps one copy of the app for each data folder. A second launch sends its flags to the running copy, then exits.
/// </summary>
/// <remarks>
/// <para>
/// The first copy owns a named mutex and listens on a named pipe. Both names hold a hash of the full path of the data
/// folder. Thus a Release copy, a Debug copy and each UI test run (<c>--test-data-dir</c>) have their own names, and
/// they never see, show or block each other. The mutex is in the Global namespace, so two Windows sessions of the same
/// user never open one store.
/// </para>
/// <para>
/// The pipe takes one message for each connection: the flags of the second launch, joined by NUL characters. The pipe
/// accepts only processes of the same user. Before the send, the second copy lets the first copy take the foreground.
/// </para>
/// </remarks>
internal sealed class SingleInstance : IDisposable
{
    // A message larger than this is not a launch from this app, so the copy drops it.
    private const int MaxMessage = 64 * 1024;

    // A copy that is on its way out has no pipe. The launch then waits this long for its mutex.
    private static readonly TimeSpan MutexWait = TimeSpan.FromSeconds(30);

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex mutex, string pipeName)
    {
        _mutex    = mutex;
        _pipeName = pipeName;
    }

    /// <summary>
    /// Gives the name for a data folder: <c>LeafMail-</c> and the first 16 hex digits of the SHA-256 of its full
    /// path in upper case.
    /// </summary>
    /// <param name="dataDir">The data folder.</param>
    /// <returns>The name.</returns>
    internal static string NameFor(string dataDir)
    {
        string path  = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir)).ToUpperInvariant();
        byte[] hash  = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        return "LeafMail-" + Convert.ToHexString(hash, 0, 8);
    }

    /// <summary>
    /// Takes the mutex of a data folder. When another copy owns it, sends the flags to that copy instead.
    /// </summary>
    /// <param name="dataDir">The data folder.</param>
    /// <param name="args">The flags of this launch, sent to the running copy.</param>
    /// <returns>The instance when this copy is the first one, else null: this copy must then exit.</returns>
    internal static SingleInstance? Claim(string dataDir, string[] args)
    {
        string name = NameFor(dataDir);
        Mutex mutex;
        try
        {
            mutex = new Mutex(false, @"Global\" + name);
        }
        catch (UnauthorizedAccessException)
        {
            // Another user holds the name with other rights. This session then keeps its own name.
            mutex = new Mutex(false, @"Local\" + name);
        }

        if (Take(mutex, TimeSpan.Zero))
        {
            return new SingleInstance(mutex, name);
        }

        // A copy that does not take the message can be on its way out. When it ends, this copy starts.
        if (!Send(name, args) && Take(mutex, MutexWait))
        {
            return new SingleInstance(mutex, name);
        }

        mutex.Dispose();
        return null;
    }

    /// <summary>
    /// Starts to listen on the pipe. Each message goes to <paramref name="received"/> on a pool thread.
    /// </summary>
    /// <param name="received">Gets the flags of a second launch.</param>
    internal void Listen(Action<string[]> received) => _ = Task.Run(() => ListenAsync(received, _stop.Token));

    /// <summary>
    /// Stops the pipe, so no second launch reaches a copy that quits. A later launch then waits for the mutex.
    /// </summary>
    internal void StopListening() => _stop.Cancel();

    /// <summary>
    /// Stops the pipe and releases the mutex. The thread that claimed the mutex must call it.
    /// </summary>
    public void Dispose()
    {
        _stop.Cancel();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _stop.Dispose();
    }

    private static bool Take(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            // A copy that crashed left the mutex. This copy now owns it.
            return true;
        }
    }

    // The running copy can still be on its way up, so the connect waits for the pipe. Gives false when no copy took
    // the message.
    private static bool Send(string name, string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(10_000);
            if (BackgroundInterop.GetNamedPipeServerProcessId(client.SafePipeHandle.DangerousGetHandle(), out uint process))
            {
                _ = NativeMethods.AllowSetForegroundWindow(process);
            }

            byte[] message = Encoding.UTF8.GetBytes(string.Join('\0', args));
            client.Write(message);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            AppLog.Error(ex, handled: true);
            return false;
        }
    }

    private async Task ListenAsync(Action<string[]> received, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop);
                using var read   = CancellationTokenSource.CreateLinkedTokenSource(stop);
                read.CancelAfter(TimeSpan.FromSeconds(5));
                using var buffer = new MemoryStream();
                byte[] chunk     = new byte[4096];
                int count;
                while ((count = await server.ReadAsync(chunk, read.Token)) > 0 && buffer.Length < MaxMessage)
                {
                    buffer.Write(chunk, 0, count);
                }

                if (buffer.Length <= MaxMessage)
                {
                    string text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                    received(text.Length == 0 ? [] : text.Split('\0'));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A client that broke off or hung costs only its own message. A pipe that keeps failing does not spin.
                AppLog.Error(ex, handled: true);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
