using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Espmon.Service;

/// <summary>
/// Accepts any number of application connections on the Espmon.Service pipe
/// and broadcasts controller events to the clients subscribed to them.
/// </summary>
[SupportedOSPlatform("windows")]
sealed class PipeServer
{
    readonly PortController _port;
    readonly ControllerThread _thread;
    readonly ConcurrentDictionary<ClientConnection, byte> _clients = new();
    readonly EditLocks _locks = new();
    readonly ServiceSettings _settings;
    readonly BrowserPairing _pairing;
    readonly AccessPolicy _access;
    RequestHandler? _handler;

    /// <summary>How often every connection's level is checked against the editors' group.</summary>
    static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(30);

    public PipeServer(PortController port, ControllerThread thread, ServiceSettings settings, BrowserPairing pairing, AccessPolicy access)
    {
        _port = port;
        _thread = thread;
        _settings = settings;
        _pairing = pairing;
        _access = access;
        WireEvents();
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var handler = _handler = new RequestHandler(_port, _thread, _locks, _settings, _pairing, _access, stoppingToken);
        handler.MembershipChanged += () => _ = RecheckAsync();
        var running = new List<Task> { RecheckLoopAsync(stoppingToken) };
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = CreatePipe();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Espmon.Service] pipe create failed: {ex.Message}");
                try { await Task.Delay(500, stoppingToken); } catch (OperationCanceledException) { break; }
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
            }
            catch (Exception)
            {
                await pipe.DisposeAsync();
                if (stoppingToken.IsCancellationRequested) break;
                continue;
            }
            running.RemoveAll(t => t.IsCompleted);
            running.Add(ServeAsync(new ClientConnection(pipe, handler), stoppingToken));
        }
        await Task.WhenAll(running);
    }

    // ---- access ----------------------------------------------------------------

    async Task RecheckLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RecheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) await RecheckAsync();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Reads the editors' group once and gives every identified pipe connection the level it
    /// should now have: someone taken out of the group can only view from here on, someone
    /// added can edit without reconnecting.
    /// </summary>
    async Task RecheckAsync()
    {
        var handler = _handler;
        if (handler == null) return;
        try
        {
            // Off the controller thread: this asks Windows for the group's members.
            var access = await Task.Run(_access.Snapshot);
            await _thread.InvokeAsync(() =>
            {
                foreach (var client in _clients.Keys)
                {
                    if (client.IsBrowser || !client.IsIdentified) continue;
                    handler.ApplyLevel(client, client.Evaluate(access));
                }
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] access re-check failed: {ex.Message}");
        }
    }

    /// <summary>True once <see cref="RunAsync"/> is accepting clients.</summary>
    public bool IsReady => _handler != null;

    /// <summary>
    /// Serves a browser (the web UI's WebSocket, already authenticated) like a pipe
    /// client, limited to what <see cref="RequestHandler"/> allows browsers.
    /// </summary>
    public Task ServeBrowserAsync(Stream stream, string name, CancellationToken cancellationToken)
    {
        var handler = _handler ?? throw new InvalidOperationException("The service is still starting.");
        return ServeAsync(new ClientConnection(stream, handler, isBrowser: true) { Name = name }, cancellationToken);
    }

    async Task ServeAsync(ClientConnection client, CancellationToken stoppingToken)
    {
        _clients.TryAdd(client, 0);
        try
        {
            await client.RunAsync(stoppingToken);
        }
        finally
        {
            _clients.TryRemove(client, out _);
            // Its edit locks go with it, so a closed or crashed app never leaves anything locked.
            var handler = _handler;
            if (handler != null)
            {
                try { await _thread.InvokeAsync(() => handler.Forget(client)); } catch { }
            }
            await client.DisposeAsync();
        }
    }

    static NamedPipeServerStream CreatePipe()
    {
        // Any signed-in local user may connect (the app runs unelevated); what they may do
        // once connected depends on their level (AccessPolicy). Remote (SMB) access is refused.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            ServiceFrame.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0, 0,
            security);
    }

    // ---- events -------------------------------------------------------------

    /// <summary>Encodes once and queues to each subscribed client. Runs on the controller thread.</summary>
    void Broadcast<T>(ServiceEvents group, ServiceCommand command, Func<T> build) where T : struct, IServiceMessage<T>
    {
        byte[]? frame = null;
        foreach (var client in _clients.Keys)
        {
            if (!client.IsSubscribed(group)) continue;
            try
            {
                frame ??= ServiceFrame.Encode(command, 0, false, build());
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Espmon.Service] could not encode {command}: {ex.Message}");
                return;
            }
            client.Send(frame);
        }
    }

    void WireEvents()
    {
        _port.SessionChanged += s =>
            Broadcast(ServiceEvents.EventsSessions, ServiceCommand.EventSessionChanged, () => ProtocolMapper.ToInfo(s));
        _port.SessionRemoved += serial =>
            Broadcast(ServiceEvents.EventsSessions, ServiceCommand.EventSessionRemoved, () => new SessionKey { SerialNumber = serial });
        _port.SessionCleared += s =>
            Broadcast(ServiceEvents.EventsSessionData, ServiceCommand.EventSessionClear, () => new SessionKey { SerialNumber = s.SerialNumber });
        _port.SessionScreen += (s, format) =>
            Broadcast(ServiceEvents.EventsSessionData, ServiceCommand.EventSessionScreen, () => new SessionScreenEvent { SerialNumber = s.SerialNumber, Format = format });
        _port.SessionData += (s, data) =>
            Broadcast(ServiceEvents.EventsSessionData, ServiceCommand.EventSessionData, () => new SessionDataEvent { SerialNumber = s.SerialNumber, ScreenIndex = s.ScreenIndex, Data = data });
        _port.FlashProgress += (s, action, progress) =>
            Broadcast(ServiceEvents.EventsFlashProgress, ServiceCommand.EventFlashProgress, () => new FlashProgressEvent { SerialNumber = s.SerialNumber, Action = action, Progress = progress });
        _port.ScreenChanged += (oldName, screen) =>
            Broadcast(ServiceEvents.EventsScreens, ServiceCommand.EventScreenChanged, () => new ScreenChangedEvent { OldName = oldName ?? string.Empty, Screen = ProtocolMapper.ToInfo(screen) });
        _port.ScreenRemoved += name =>
            Broadcast(ServiceEvents.EventsScreens, ServiceCommand.EventScreenRemoved, () => new NameKey { Name = name });
        _port.DeviceChanged += (oldName, device) =>
            Broadcast(ServiceEvents.EventsDevices, ServiceCommand.EventDeviceChanged, () => new DeviceChangedEvent { OldName = oldName ?? string.Empty, Device = ProtocolMapper.ToInfo(device) });
        _port.DeviceRemoved += name =>
            Broadcast(ServiceEvents.EventsDevices, ServiceCommand.EventDeviceRemoved, () => new NameKey { Name = name });
        _port.ProviderChanged += provider =>
            Broadcast(ServiceEvents.EventsProviders, ServiceCommand.EventProviderChanged, () => ProtocolMapper.ToInfo(provider));
        _port.ProviderRemoved += identifier =>
            Broadcast(ServiceEvents.EventsProviders, ServiceCommand.EventProviderRemoved, () => new NameKey { Name = identifier });
        _locks.Changed += info =>
            Broadcast(ServiceEvents.EventsLocks, ServiceCommand.EventLockChanged, () => info);
        // These two can be raised off the controller thread (the web server pairs
        // browsers on its own threads), so hop onto it to keep events in order.
        _settings.Changed += settings => _thread.Post(_ =>
            Broadcast(ServiceEvents.EventsSettings, ServiceCommand.EventSettingsChanged, () => settings), null);
        _pairing.Changed += () => _thread.Post(_ =>
            Broadcast(ServiceEvents.EventsSettings, ServiceCommand.EventWebPairingChanged, () => _pairing.Info), null);
    }
}
