using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading.Channels;

namespace Espmon.Service;

/// <summary>
/// One connected client: the application over the named pipe, or a browser
/// over a WebSocket (see <see cref="IsBrowser"/>). Reads request frames, hands them to the
/// <see cref="RequestHandler"/> and writes responses and subscribed events
/// through a single outgoing queue, so a slow client never blocks the
/// controller thread.
/// </summary>
sealed class ClientConnection : IAsyncDisposable
{
    // A client this far behind is not reading; drop it rather than buffer forever.
    const int MaxQueuedFrames = 4096;
    static int _nextId;

    readonly Stream _pipe;
    readonly RequestHandler _handler;
    readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    readonly CancellationTokenSource _cts = new();
    int _queued;
    volatile int _events;

    public ClientConnection(Stream pipe, RequestHandler handler, bool isBrowser = false)
    {
        _pipe = pipe;
        _handler = handler;
        IsBrowser = isBrowser;
    }

    /// <summary>
    /// A browser (the web UI). It may only use the few commands the web UI needs;
    /// see <see cref="RequestHandler"/>.
    /// </summary>
    public bool IsBrowser { get; }

    /// <summary>Identifies this connection to other clients (e.g. as a lock holder). Never 0.</summary>
    public uint Id { get; } = (uint)Interlocked.Increment(ref _nextId);

    public string Name { get; set; } = "(unknown)";

    public ServiceEvents Subscriptions
    {
        get => (ServiceEvents)_events;
        set => _events = (int)value;
    }

    public bool IsSubscribed(ServiceEvents group) => (_events & (int)group) != 0;

    // ---- access ------------------------------------------------------------------

    volatile int _level = (int)AccessLevel.AccessViewer;
    bool _identified;
    bool _elevated;

    /// <summary>
    /// Viewer or editor. A pipe client is a viewer until its first frame has been read and
    /// <see cref="Identify"/> has run; a browser is always a viewer. Changed on the controller
    /// thread only (see <see cref="RequestHandler.ApplyLevel"/>).
    /// </summary>
    public AccessLevel Level
    {
        get => (AccessLevel)_level;
        set => _level = (int)value;
    }

    public bool IsEditor => Level == AccessLevel.AccessEditor;

    /// <summary>The Windows account at the other end of the pipe, once identified. Null for a browser.</summary>
    public SecurityIdentifier? UserSid { get; private set; }

    /// <summary>
    /// Reads who the client is from its token and sets its level. Windows only lets a pipe
    /// server look at a client that has written, so this runs after the first frame arrives
    /// and before that frame is handled. If anything goes wrong the client stays a viewer.
    /// </summary>
    [SupportedOSPlatform("windows")]
    void Identify(AccessSnapshot access)
    {
        _identified = true;
        if (IsBrowser || _pipe is not NamedPipeServerStream pipe) return;
        try
        {
            SecurityIdentifier? user = null;
            var elevated = false;
            pipe.RunAsClient(() =>
            {
                // The thread is impersonating the client: this is its token. An unelevated
                // administrator's token holds Administrators only for deny, so IsInRole is false.
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                user = identity.User;
                elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            });
            UserSid = user;
            _elevated = elevated;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not identify client {Name}; it can only view: {ex.Message}");
            UserSid = null;
            _elevated = false;
        }
        Level = Evaluate(access);
    }

    /// <summary>The level this connection should have under <paramref name="access"/>.</summary>
    [SupportedOSPlatform("windows")]
    public AccessLevel Evaluate(AccessSnapshot access)
    {
        if (IsBrowser || !_identified || UserSid is null) return AccessLevel.AccessViewer;
        // SYSTEM (the service's own tools) and elevated administrators, who could add themselves anyway.
        if (_elevated || UserSid.IsWellKnown(WellKnownSidType.LocalSystemSid)) return AccessLevel.AccessEditor;
        return access.IsEditor(UserSid) ? AccessLevel.AccessEditor : AccessLevel.AccessViewer;
    }

    /// <summary>True once the first frame has been read and the client's level decided.</summary>
    public bool IsIdentified => _identified;

    /// <summary>
    /// True if the process at the other end of the pipe runs as an elevated administrator
    /// (Espmon.Elevation). Asks Windows for the client's token, so the client can't claim it.
    /// A browser, or an administrator's ordinary unelevated token, is false. Call it while
    /// handling a request: Windows only lets a pipe server look at a client that has written.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public bool IsElevatedAdministrator()
    {
        if (IsBrowser || _pipe is not NamedPipeServerStream pipe) return false;
        var result = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                // The thread is impersonating the client: this is its token. An unelevated
                // administrator's token holds Administrators only for deny, so IsInRole is false.
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                result = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not check client {Name}'s token: {ex.Message}");
            return false;
        }
        return result;
    }

    public void Send(byte[] frame)
    {
        if (_cts.IsCancellationRequested) return;
        if (Interlocked.Increment(ref _queued) > MaxQueuedFrames)
        {
            Console.Error.WriteLine($"[Espmon.Service] client {Name} stopped reading; disconnecting");
            _cts.Cancel();
            return;
        }
        _outgoing.Writer.TryWrite(frame);
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _cts.Token);
        var ct = linked.Token;
        var writer = WriteLoopAsync(ct);
        try
        {
            while (!ct.IsCancellationRequested && (_pipe is not PipeStream pipe || pipe.IsConnected))
            {
                var (header, payload) = await ServiceFrame.ReadAsync(_pipe, ct);
                // Decide viewer or editor before the first request is handled.
                if (!_identified) Identify(IsBrowser ? AccessSnapshot.Failed : _handler.Access.Snapshot());
                // Dispatch synchronously so requests reach the controller thread in
                // the order they were sent; the handler completes asynchronously.
                _ = _handler.HandleAsync(this, header, payload, ct);
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException or ObjectDisposedException) { }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] client {Name} sent bad data: {ex.Message}");
        }
        finally
        {
            _cts.Cancel();
            _outgoing.Writer.TryComplete();
            try { await writer; } catch { }
        }
    }

    async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _outgoing.Reader.ReadAllAsync(ct))
            {
                await _pipe.WriteAsync(frame, ct);
                if (Interlocked.Decrement(ref _queued) == 0) await _pipe.FlushAsync(ct);
            }
        }
        catch (Exception ex)
        {
            if (ex is not (IOException or OperationCanceledException or ObjectDisposedException))
            {
                Console.Error.WriteLine($"[Espmon.Service] client {Name} write failed: {ex}");
            }
            _cts.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (_pipe is NamedPipeServerStream server && server.IsConnected) server.Disconnect(); } catch { }
        await _pipe.DisposeAsync();
        // _cts is deliberately not disposed: in-flight requests may still call Send().
    }
}
