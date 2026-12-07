using Espmon.Service;

using System;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>
/// The application's connection to Espmon.Service. The application can't do
/// anything without it, so losing it is reported through <see cref="Lost"/>
/// and the UI offers to start the service.
/// </summary>
public sealed class ServiceConnection : IAsyncDisposable
{
    public EspmonServiceClient? Client { get; private set; }
    public ServiceStore? Store { get; private set; }

    /// <summary>The service went away (stopped, crashed, or uninstalled). Raised on the UI thread.</summary>
    public event EventHandler? Lost;

    /// <summary>Shown to other instances as the holder of an edit lock.</summary>
    public static string ClientName => Environment.UserName;

    /// <summary>Connects and loads everything. Returns false if the service isn't there.</summary>
    public async Task<bool> TryConnectAsync(int timeoutMs = 2000)
    {
        await DisconnectAsync();
        EspmonServiceClient? client = null;
        try
        {
            client = await EspmonServiceClient.ConnectAsync(ClientName, timeoutMs);
            var store = new ServiceStore(client);
            client.Disconnected += _ => Lost?.Invoke(this, EventArgs.Empty);
            await store.LoadAsync();
            Client = client;
            Store = store;
            return true;
        }
        catch (Exception)
        {
            if (client != null) await client.DisposeAsync();
            return false;
        }
    }

    public async Task DisconnectAsync()
    {
        var client = Client;
        Client = null;
        Store = null;
        if (client != null) await client.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync());
}
