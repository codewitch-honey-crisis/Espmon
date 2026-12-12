using System.Net.WebSockets;

namespace Espmon.Service;

/// <summary>
/// Lets a browser's WebSocket stand in for the application's pipe. Reading
/// returns the bytes of the binary messages one after another, so the service's
/// frame reader works unchanged. Each write is sent as one binary message, and
/// <see cref="ClientConnection"/> writes one whole frame per call, so the browser
/// gets exactly one frame per message.
/// </summary>
sealed class WebSocketFrameStream : Stream
{
    readonly WebSocket _socket;
    readonly byte[] _buffer = new byte[16 * 1024];
    int _offset;
    int _count;

    public WebSocketFrameStream(WebSocket socket) => _socket = socket;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        while (_count == 0)
        {
            if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseSent)) return 0;
            var result = await _socket.ReceiveAsync(_buffer.AsMemory(), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("The browser sent a text message.");
            _offset = 0;
            _count = result.Count;
        }
        var n = Math.Min(_count, destination.Length);
        _buffer.AsSpan(_offset, n).CopyTo(destination.Span);
        _offset += n;
        _count -= n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        => _socket.SendAsync(source, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch { /* the browser is gone */ }
        _socket.Dispose();
        await base.DisposeAsync();
    }
}
