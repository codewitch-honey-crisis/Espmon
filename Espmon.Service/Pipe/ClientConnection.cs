using System.IO.Pipes;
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
