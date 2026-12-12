namespace Espmon.Service;

/// <summary>Runs a browser's WebSocket as a client of the service, like the application's pipe.</summary>
public interface IBrowserSessions
{
    /// <summary>False until the service has started (the browser should try again shortly).</summary>
    bool IsReady { get; }

    /// <summary>Serves the browser until it disconnects or <paramref name="cancellationToken"/> is cancelled.</summary>
    Task ServeBrowserAsync(Stream stream, string name, CancellationToken cancellationToken);
}

/// <summary>
/// Hands browsers from the web server to the pipe server, which <see cref="EspmonService"/>
/// creates once the controllers are up. Both are hosted services, so this connects them.
/// </summary>
public sealed class BrowserSessionsHub : IBrowserSessions
{
    volatile PipeServer? _server;

    internal PipeServer? Server
    {
        get => _server;
        set => _server = value;
    }

    public bool IsReady => _server?.IsReady == true;

    public Task ServeBrowserAsync(Stream stream, string name, CancellationToken cancellationToken)
        => _server is { } server ? server.ServeBrowserAsync(stream, name, cancellationToken) : throw new InvalidOperationException("The service is still starting.");
}
