using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;

namespace Espmon.Service;

/// <summary>A request the service refused. <see cref="Result"/> says why.</summary>
public class EspmonServiceException : Exception
{
    public ServiceResult Result { get; }
    public EspmonServiceException(ServiceResult result, string message) : base(message) { Result = result; }
}

/// <summary>
/// Someone else changed the screen, device or provider first.
/// <see cref="Current"/> is the response holding its current state
/// (a <see cref="ScreenResponse"/>, <see cref="DeviceResponse"/> or
/// <see cref="ProviderResponse"/>), or null if it no longer exists.
/// </summary>
/// <summary>Someone else holds the edit lock. <see cref="Lock"/> names the holder.</summary>
public sealed class EspmonLockedException : EspmonServiceException
{
    public LockInfo Lock { get; }
    public EspmonLockedException(string message, LockInfo info) : base(ServiceResult.ResultLocked, message) { Lock = info; }
}

public sealed class EspmonConflictException : EspmonServiceException
{
    public object? Current { get; }
    public EspmonConflictException(string message, object? current) : base(ServiceResult.ResultConflict, message) { Current = current; }
}

/// <summary>
/// Talks to Espmon.Service over its named pipe. Thread-safe; any number of
/// requests may be in flight. Events are raised on the synchronization context
/// that was current when <see cref="ConnectAsync"/> was called (the UI thread,
/// when called from one), otherwise on a thread-pool thread.
/// </summary>
public sealed class EspmonServiceClient : IAsyncDisposable
{
    sealed class Pending
    {
        public readonly TaskCompletionSource<List<byte[]>> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<byte[]> Frames = [];
    }

    readonly NamedPipeClientStream _pipe;
    readonly SynchronizationContext? _context;
    readonly SemaphoreSlim _writeLock = new(1, 1);
    readonly ConcurrentDictionary<uint, Pending> _pending = new();
    readonly CancellationTokenSource _cts = new();
    Task? _readLoop;
    int _nextId;

    EspmonServiceClient(NamedPipeClientStream pipe, SynchronizationContext? context)
    {
        _pipe = pipe;
        _context = context;
    }

    /// <summary>Default timeout for requests other than flash and reset.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>What the service reported on connect, including the firmware build it flashes.</summary>
    public HelloResponse ServerInfo { get; private set; }

    public bool IsConnected => _pipe.IsConnected && !_cts.IsCancellationRequested;

    /// <summary>This connection's id, as it appears in <see cref="LockInfo.OwnerID"/>.</summary>
    public uint ClientId => ServerInfo.ClientID;

    volatile int _accessLevel;

    /// <summary>
    /// What this connection may do: <see cref="AccessLevel.AccessEditor"/>, or only view
    /// (<see cref="AccessLevel.AccessViewer"/>). Set on connect and updated by
    /// <see cref="AccessChanged"/>, which the service sends when someone is added to or
    /// taken out of the editors' group.
    /// </summary>
    public AccessLevel AccessLevel => (AccessLevel)_accessLevel;

    public bool IsEditor => AccessLevel == AccessLevel.AccessEditor;

    // ---- events -------------------------------------------------------------

    public event Action<SessionInfo>? SessionChanged;
    public event Action<string>? SessionRemoved;
    /// <summary>A device's screen was cleared (serial number). A <see cref="SessionScreen"/> usually follows.</summary>
    public event Action<string>? SessionCleared;
    /// <summary>A device was sent a screen layout.</summary>
    public event Action<SessionScreenEvent>? SessionScreen;
    /// <summary>A device was sent values. This is exactly what the device displays.</summary>
    public event Action<SessionDataEvent>? SessionData;
    public event Action<FlashProgressEvent>? FlashProgress;
    public event Action<ScreenChangedEvent>? ScreenChanged;
    public event Action<string>? ScreenRemoved;
    public event Action<DeviceChangedEvent>? DeviceChanged;
    public event Action<string>? DeviceRemoved;
    /// <summary>A provider changed, or one was added.</summary>
    public event Action<ProviderInfo>? ProviderChanged;
    /// <summary>A plugin provider was removed (its identifier).</summary>
    public event Action<string>? ProviderRemoved;
    public event Action<LockInfo>? LockChanged;
    public event Action<Settings>? SettingsChanged;
    /// <summary>The pairing code, the browser UI's address or the number of paired browsers changed.</summary>
    public event Action<WebPairing>? WebPairingChanged;
    /// <summary>This connection became an editor or a viewer. <see cref="AccessLevel"/> already has the new value.</summary>
    public event Action<AccessLevel>? AccessChanged;
    /// <summary>The pipe closed (service stopped or crashed). Not raised by DisposeAsync.</summary>
    public event Action<Exception?>? Disconnected;

    // ---- connection -----------------------------------------------------------

    public static async Task<EspmonServiceClient> ConnectAsync(string clientName, int timeoutMs = 5000, CancellationToken cancellationToken = default)
    {
        // Identification: the service may read who we are (it checks for an administrator before
        // adding a provider) but can't act as us.
        var pipe = new NamedPipeClientStream(".", ServiceFrame.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(timeoutMs, cancellationToken);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
        var client = new EspmonServiceClient(pipe, SynchronizationContext.Current);
        client._readLoop = Task.Run(client.ReadLoopAsync);
        try
        {
            client.ServerInfo = await client.CallAsync<HelloRequest, HelloResponse>(ServiceCommand.CmdHello,
                new HelloRequest { ProtocolVersion = ServiceFrame.ProtocolVersion, ClientName = clientName }, cancellationToken);
            client._accessLevel = (int)client.ServerInfo.AccessLevel;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
        return client;
    }

    /// <summary>Chooses which event groups this client receives. Replaces the previous choice.</summary>
    public Task SubscribeAsync(ServiceEvents events, CancellationToken cancellationToken = default)
        => CallAsync<SubscribeRequest, EmptyResponse>(ServiceCommand.CmdSubscribe, new SubscribeRequest { Events = (uint)events }, cancellationToken);

    // ---- HWKit ------------------------------------------------------------------

    /// <summary>Evaluates any HWKit query in the service, e.g. "'^/coretemp/.+/temperature$'" or "avg('...')".</summary>
    public async Task<(string Unit, HardwareEntry[] Entries)> EvaluateAsync(string query, CancellationToken cancellationToken = default)
    {
        var frames = await CallManyAsync<HardwareEvaluateRequest, HardwareEvaluateResponse>(ServiceCommand.CmdHardwareEvaluate,
            new HardwareEvaluateRequest { Query = query }, cancellationToken);
        return (frames[0].Unit, frames.SelectMany(f => f.Entries).ToArray());
    }

    /// <summary>All sensor paths currently published by one provider.</summary>
    public async Task<string[]> GetProviderPathsAsync(string identifier, CancellationToken cancellationToken = default)
    {
        var (_, entries) = await EvaluateAsync($"'^/{System.Text.RegularExpressions.Regex.Escape(identifier)}/.+'", cancellationToken);
        return entries.Select(e => e.Path).Where(p => p.Length > 0).ToArray();
    }

    /// <summary>
    /// Everything the query editor shows for one expression: whether it parses (and why
    /// not), its canonical text, up to 50 results and, for a path being typed, up to 50
    /// completions. Polling the same text keeps history functions such as past() going.
    /// </summary>
    public Task<HardwareQueryResponse> QueryAsync(string query, CancellationToken cancellationToken = default)
        => CallAsync<HardwareQueryRequest, HardwareQueryResponse>(ServiceCommand.CmdHardwareQuery, new HardwareQueryRequest { Query = query }, cancellationToken);

    /// <summary>The query editor's suggestion menu for an expression, already applied.</summary>
    public async Task<Suggestion[]> SuggestAsync(string query, CancellationToken cancellationToken = default)
        => (await CallManyAsync<HardwareQueryRequest, HardwareSuggestResponse>(ServiceCommand.CmdHardwareSuggest,
            new HardwareQueryRequest { Query = query }, cancellationToken)).SelectMany(r => r.Suggestions).ToArray();

    // ---- edit locks -------------------------------------------------------------

    /// <summary>Takes the edit lock on a screen or device. Throws <see cref="EspmonLockedException"/> if someone else has it.</summary>
    public async Task<LockInfo> AcquireLockAsync(LockKind kind, string name, CancellationToken cancellationToken = default)
        => (await CallAsync<LockKey, LockResponse>(ServiceCommand.CmdLockAcquire, new LockKey { Kind = kind, Name = name }, cancellationToken)).Lock;

    public async Task<LockInfo> ReleaseLockAsync(LockKind kind, string name, CancellationToken cancellationToken = default)
        => (await CallAsync<LockKey, LockResponse>(ServiceCommand.CmdLockRelease, new LockKey { Kind = kind, Name = name }, cancellationToken)).Lock;

    public async Task<LockInfo[]> GetLocksAsync(CancellationToken cancellationToken = default)
        => (await CallManyAsync<EmptyRequest, LockListResponse>(ServiceCommand.CmdLockList, default, cancellationToken)).SelectMany(r => r.Locks).ToArray();

    // ---- providers --------------------------------------------------------------

    public async Task<ProviderInfo[]> GetProvidersAsync(CancellationToken cancellationToken = default)
        => (await CallManyAsync<EmptyRequest, ProviderListResponse>(ServiceCommand.CmdProviderList, default, cancellationToken)).SelectMany(r => r.Providers).ToArray();

    public async Task<ProviderInfo> SetProviderStartedAsync(string identifier, bool isStarted, ulong expectedRevision, CancellationToken cancellationToken = default)
        => (await CallAsync<ProviderSetStartedRequest, ProviderResponse>(ServiceCommand.CmdProviderSetStarted,
            new ProviderSetStartedRequest { Identifier = identifier, IsStarted = isStarted, ExpectedRevision = expectedRevision }, cancellationToken)).Provider;

    /// <summary>
    /// Loads a plugin that is already in the service's providers folder and starts it.
    /// The service only accepts this from an elevated administrator, so only Espmon.Elevation
    /// calls it; the application goes through Elevator.AddProviderAsync.
    /// </summary>
    public async Task<ProviderInfo> AddProviderAsync(string fileName, CancellationToken cancellationToken = default)
        => (await CallAsync<ProviderAddRequest, ProviderResponse>(ServiceCommand.CmdProviderAdd,
            new ProviderAddRequest { FileName = fileName }, cancellationToken)).Provider;

    /// <summary>Removes a plugin provider. Built-in providers can't be removed.</summary>
    public async Task<ProviderInfo> RemoveProviderAsync(string identifier, ulong expectedRevision, CancellationToken cancellationToken = default)
        => (await CallAsync<ProviderRemoveRequest, ProviderResponse>(ServiceCommand.CmdProviderRemove,
            new ProviderRemoveRequest { Identifier = identifier, ExpectedRevision = expectedRevision }, cancellationToken)).Provider;

    // ---- screens ----------------------------------------------------------------

    public async Task<ScreenSummary[]> GetScreensAsync(CancellationToken cancellationToken = default)
        => (await CallManyAsync<EmptyRequest, ScreenListResponse>(ServiceCommand.CmdScreenList, default, cancellationToken)).SelectMany(r => r.Screens).ToArray();

    public async Task<ScreenInfo> GetScreenAsync(string name, CancellationToken cancellationToken = default)
        => (await CallAsync<NameKey, ScreenResponse>(ServiceCommand.CmdScreenGet, new NameKey { Name = name }, cancellationToken)).Screen;

    /// <summary>Creates a screen from JSON, or from the built-in default when <paramref name="json"/> is null.</summary>
    public async Task<ScreenInfo> CreateScreenAsync(string name, string? json = null, CancellationToken cancellationToken = default)
    {
        CheckFits(json, 16384, "screen JSON");
        return (await CallAsync<ScreenCreateRequest, ScreenResponse>(ServiceCommand.CmdScreenCreate,
            new ScreenCreateRequest { Name = name, Json = json ?? string.Empty }, cancellationToken)).Screen;
    }

    public async Task<ScreenInfo> UpdateScreenAsync(string name, string json, ulong expectedRevision, CancellationToken cancellationToken = default)
    {
        CheckFits(json, 16384, "screen JSON");
        return (await CallAsync<ScreenUpdateRequest, ScreenResponse>(ServiceCommand.CmdScreenUpdate,
            new ScreenUpdateRequest { Name = name, Json = json, ExpectedRevision = expectedRevision }, cancellationToken)).Screen;
    }

    public async Task<ScreenInfo> RenameScreenAsync(string name, string newName, ulong expectedRevision, CancellationToken cancellationToken = default)
        => (await CallAsync<RenameRequest, ScreenResponse>(ServiceCommand.CmdScreenRename,
            new RenameRequest { Name = name, NewName = newName, ExpectedRevision = expectedRevision }, cancellationToken)).Screen;

    public Task DeleteScreenAsync(string name, ulong expectedRevision, CancellationToken cancellationToken = default)
        => CallAsync<DeleteRequest, ScreenResponse>(ServiceCommand.CmdScreenDelete,
            new DeleteRequest { Name = name, ExpectedRevision = expectedRevision }, cancellationToken);

    /// <summary>
    /// What a device would show for a screen right now. Pass <paramref name="json"/>
    /// to preview unsaved edits (history functions such as past() start empty then).
    /// </summary>
    public Task<ScreenEvaluateResponse> EvaluateScreenAsync(string name, string? json = null, CancellationToken cancellationToken = default)
    {
        CheckFits(json, 16384, "screen JSON");
        return CallAsync<ScreenEvaluateRequest, ScreenEvaluateResponse>(ServiceCommand.CmdScreenEvaluate,
            new ScreenEvaluateRequest { Name = name, Json = json ?? string.Empty }, cancellationToken);
    }

    // ---- devices ----------------------------------------------------------------

    public async Task<DeviceSummary[]> GetDevicesAsync(CancellationToken cancellationToken = default)
        => (await CallManyAsync<EmptyRequest, DeviceListResponse>(ServiceCommand.CmdDeviceList, default, cancellationToken)).SelectMany(r => r.Devices).ToArray();

    public async Task<DeviceInfo> GetDeviceAsync(string name, CancellationToken cancellationToken = default)
        => (await CallAsync<NameKey, DeviceResponse>(ServiceCommand.CmdDeviceGet, new NameKey { Name = name }, cancellationToken)).Device;

    /// <summary>
    /// Replaces a device definition (screens, serial numbers). The "mac" must be
    /// unchanged and "screen_index" is ignored; use <see cref="SetSessionScreenAsync"/>.
    /// </summary>
    public async Task<DeviceInfo> UpdateDeviceAsync(string name, string json, ulong expectedRevision, CancellationToken cancellationToken = default)
    {
        CheckFits(json, 4096, "device JSON");
        return (await CallAsync<DeviceUpdateRequest, DeviceResponse>(ServiceCommand.CmdDeviceUpdate,
            new DeviceUpdateRequest { Name = name, Json = json, ExpectedRevision = expectedRevision }, cancellationToken)).Device;
    }

    public async Task<DeviceInfo> RenameDeviceAsync(string name, string newName, ulong expectedRevision, CancellationToken cancellationToken = default)
        => (await CallAsync<RenameRequest, DeviceResponse>(ServiceCommand.CmdDeviceRename,
            new RenameRequest { Name = name, NewName = newName, ExpectedRevision = expectedRevision }, cancellationToken)).Device;

    /// <summary>Forgets a device and disconnects it. Connecting its session again re-creates it.</summary>
    public Task DeleteDeviceAsync(string name, ulong expectedRevision, CancellationToken cancellationToken = default)
        => CallAsync<DeleteRequest, DeviceResponse>(ServiceCommand.CmdDeviceDelete,
            new DeleteRequest { Name = name, ExpectedRevision = expectedRevision }, cancellationToken);

    // ---- sessions ---------------------------------------------------------------

    public async Task<SessionInfo[]> GetSessionsAsync(CancellationToken cancellationToken = default)
        => (await CallManyAsync<EmptyRequest, SessionListResponse>(ServiceCommand.CmdSessionList, default, cancellationToken)).SelectMany(r => r.Sessions).ToArray();

    /// <summary>Re-enumerates serial ports now instead of waiting for the next 5 second scan.</summary>
    public async Task<SessionInfo[]> RefreshSessionsAsync(CancellationToken cancellationToken = default)
        => (await CallManyAsync<EmptyRequest, SessionListResponse>(ServiceCommand.CmdSessionRefresh, default, cancellationToken)).SelectMany(r => r.Sessions).ToArray();

    /// <summary>Opens a port. Needed once for a new board; known devices reconnect on their own.</summary>
    public Task<SessionInfo> ConnectSessionAsync(string serialNumber, CancellationToken cancellationToken = default)
        => SessionCallAsync(ServiceCommand.CmdSessionConnect, serialNumber, cancellationToken);

    /// <summary>Closes a port. A known device is reconnected automatically about a second later.</summary>
    public Task<SessionInfo> DisconnectSessionAsync(string serialNumber, CancellationToken cancellationToken = default)
        => SessionCallAsync(ServiceCommand.CmdSessionDisconnect, serialNumber, cancellationToken);

    public async Task<SessionInfo> SetSessionScreenAsync(string serialNumber, int screenIndex, CancellationToken cancellationToken = default)
        => (await CallAsync<SessionSetScreenRequest, SessionResponse>(ServiceCommand.CmdSessionSetScreen,
            new SessionSetScreenRequest { SerialNumber = serialNumber, ScreenIndex = screenIndex }, cancellationToken)).Session;

    public async Task<FirmwareBoard[]> GetFirmwareAsync(CancellationToken cancellationToken = default)
        => (await CallAsync<EmptyRequest, FirmwareListResponse>(ServiceCommand.CmdFirmwareList, default, cancellationToken)).Boards;

    /// <summary>
    /// Flashes a board. Completes when esptool finishes; subscribe to
    /// <see cref="ServiceEvents.EventsFlashProgress"/> for progress. Cancelling
    /// only stops waiting: the service always finishes a flash it started.
    /// </summary>
    public async Task<SessionInfo> FlashAsync(string serialNumber, string slug, CancellationToken cancellationToken = default)
        => (await CallAsync<SessionFlashRequest, SessionResponse>(ServiceCommand.CmdSessionFlash,
            new SessionFlashRequest { SerialNumber = serialNumber, Slug = slug }, cancellationToken, Timeout.InfiniteTimeSpan)).Session;

    /// <summary>
    /// Finds out which board a device is and flashes its firmware: the service flashes
    /// a probe for the device's chip, asks it which board it's on, then flashes that
    /// board's firmware. Only for a chip whose <see cref="FirmwareBoard.Autodetect"/> is
    /// set. Fails with <see cref="ServiceResult.ResultNotFound"/> when the board couldn't
    /// be told (the user picks it instead). Progress and cancelling as for <see cref="FlashAsync"/>.
    /// </summary>
    public async Task<SessionInfo> AutoFlashAsync(string serialNumber, CancellationToken cancellationToken = default)
        => (await CallAsync<SessionFlashRequest, SessionResponse>(ServiceCommand.CmdSessionFlash,
            new SessionFlashRequest { SerialNumber = serialNumber, Autodetect = true }, cancellationToken, Timeout.InfiniteTimeSpan)).Session;

    /// <summary>
    /// The chip on a port as ESP-IDF names it ("esp32s3"), to offer only the firmware whose
    /// <see cref="FirmwareBoard.Target"/> matches. Empty if it couldn't be told. When no
    /// Espmon firmware answers on the port, the service runs esptool, which resets the board.
    /// Fails with <see cref="ServiceResult.ResultUnavailable"/> while the port is busy
    /// (connecting, flashing): ask again once its status settles.
    /// </summary>
    public async Task<string> DetectTargetAsync(string serialNumber, CancellationToken cancellationToken = default)
        => (await CallAsync<SessionKey, SessionTargetResponse>(ServiceCommand.CmdSessionDetectTarget,
            new SessionKey { SerialNumber = serialNumber }, cancellationToken, Timeout.InfiniteTimeSpan)).Target;

    /// <summary>Resets a board with esptool, e.g. when it stopped answering.</summary>
    public async Task<SessionInfo> ResetAsync(string serialNumber, CancellationToken cancellationToken = default)
        => (await CallAsync<SessionKey, SessionResponse>(ServiceCommand.CmdSessionReset,
            new SessionKey { SerialNumber = serialNumber }, cancellationToken, Timeout.InfiniteTimeSpan)).Session;

    async Task<SessionInfo> SessionCallAsync(ServiceCommand cmd, string serialNumber, CancellationToken cancellationToken)
        => (await CallAsync<SessionKey, SessionResponse>(cmd, new SessionKey { SerialNumber = serialNumber }, cancellationToken)).Session;

    // ---- settings and browser pairing -----------------------------------------------

    public async Task<Settings> GetSettingsAsync(CancellationToken cancellationToken = default)
        => (await CallAsync<EmptyRequest, SettingsResponse>(ServiceCommand.CmdSettingsGet, default, cancellationToken)).Settings;

    public async Task<Settings> SetSettingsAsync(Settings settings, CancellationToken cancellationToken = default)
        => (await CallAsync<Settings, SettingsResponse>(ServiceCommand.CmdSettingsSet, settings, cancellationToken)).Settings;

    /// <summary>The browser UI's address and current pairing code.</summary>
    public async Task<WebPairing> GetWebPairingAsync(CancellationToken cancellationToken = default)
        => (await CallAsync<EmptyRequest, WebPairingResponse>(ServiceCommand.CmdWebPairingGet, default, cancellationToken)).Pairing;

    /// <summary>Unpairs every browser. They must pair again with the new code.</summary>
    public async Task<WebPairing> ForgetBrowsersAsync(CancellationToken cancellationToken = default)
        => (await CallAsync<EmptyRequest, WebPairingResponse>(ServiceCommand.CmdWebForgetBrowsers, default, cancellationToken)).Pairing;

    // ---- access -----------------------------------------------------------------

    /// <summary>
    /// Takes this Windows account out of the group of people who can edit Espmon. The
    /// connection becomes a viewer (<see cref="AccessChanged"/> follows). Returns true if
    /// nobody is left who can edit. Fails if everyone on the PC can edit.
    /// </summary>
    public async Task<bool> RemoveOwnAccessAsync(CancellationToken cancellationToken = default)
        => (await CallAsync<EmptyRequest, RemoveOwnAccessResponse>(ServiceCommand.CmdRemoveOwnAccess, default, cancellationToken)).GroupEmpty;

    // ---- plumbing ---------------------------------------------------------------

    static void CheckFits(string? value, int capacity, string what)
    {
        if (!ServiceFrame.Fits(value, capacity)) throw new ArgumentException($"The {what} is too large ({capacity - 1} bytes max).");
    }

    async Task<TResponse> CallAsync<TRequest, TResponse>(ServiceCommand cmd, TRequest request, CancellationToken cancellationToken, TimeSpan? timeout = null)
        where TRequest : struct, IServiceMessage<TRequest>
        where TResponse : struct, IServiceMessage<TResponse>
        => (await CallManyAsync<TRequest, TResponse>(cmd, request, cancellationToken, timeout))[0];

    async Task<List<TResponse>> CallManyAsync<TRequest, TResponse>(ServiceCommand cmd, TRequest request, CancellationToken cancellationToken, TimeSpan? timeout = null)
        where TRequest : struct, IServiceMessage<TRequest>
        where TResponse : struct, IServiceMessage<TResponse>
    {
        var frames = await SendAsync(cmd, request, cancellationToken, timeout ?? RequestTimeout);
        var result = new List<TResponse>(frames.Count);
        foreach (var payload in frames)
        {
            var status = ServiceFrame.DecodeStatus(payload);
            if (status.Result == ServiceResult.ResultLocked)
            {
                LockResponse.TryRead(payload, out var locked, out _);
                throw new EspmonLockedException(status.Message, locked.Lock);
            }
            if (status.Result == ServiceResult.ResultConflict)
            {
                object? current = TResponse.TryRead(payload, out var conflict, out _) ? conflict : null;
                throw new EspmonConflictException(status.Message, current);
            }
            if (status.Result != ServiceResult.ResultOK) throw new EspmonServiceException(status.Result, status.Message);
            result.Add(ServiceFrame.Decode<TResponse>(payload));
        }
        return result;
    }

    async Task<List<byte[]>> SendAsync<TRequest>(ServiceCommand cmd, TRequest request, CancellationToken cancellationToken, TimeSpan timeout)
        where TRequest : struct, IServiceMessage<TRequest>
    {
        ObjectDisposedException.ThrowIf(_cts.IsCancellationRequested, this);
        var id = unchecked((uint)Interlocked.Increment(ref _nextId));
        if (id == 0) id = unchecked((uint)Interlocked.Increment(ref _nextId)); // 0 is reserved for events
        var pending = new Pending();
        _pending[id] = pending;
        try
        {
            var frame = ServiceFrame.Encode(cmd, id, false, request);
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await _pipe.WriteAsync(frame, cancellationToken);
                await _pipe.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }
            return await pending.Completion.Task.WaitAsync(timeout, cancellationToken);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    async Task ReadLoopAsync()
    {
        Exception? error = null;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (header, payload) = await ServiceFrame.ReadAsync(_pipe, _cts.Token);
                if (header.RequestID == 0)
                {
                    DispatchEvent(header.Command, payload);
                }
                else if (_pending.TryGetValue(header.RequestID, out var pending))
                {
                    pending.Frames.Add(payload);
                    if ((header.Flags & (byte)FrameFlags.FrameFlagMore) == 0) pending.Completion.TrySetResult(pending.Frames);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            error = ex is EndOfStreamException ? null : ex;
        }
        var closed = new IOException("The connection to Espmon.Service was lost.", error);
        foreach (var pending in _pending.Values) pending.Completion.TrySetException(closed);
        if (!_cts.IsCancellationRequested) Raise(() => Disconnected?.Invoke(error));
    }

    void DispatchEvent(ServiceCommand cmd, byte[] payload)
    {
        try
        {
            switch (cmd)
            {
                case ServiceCommand.EventSessionChanged: { var e = ServiceFrame.Decode<SessionInfo>(payload); Raise(() => SessionChanged?.Invoke(e)); break; }
                case ServiceCommand.EventSessionRemoved: { var e = ServiceFrame.Decode<SessionKey>(payload).SerialNumber; Raise(() => SessionRemoved?.Invoke(e)); break; }
                case ServiceCommand.EventSessionClear: { var e = ServiceFrame.Decode<SessionKey>(payload).SerialNumber; Raise(() => SessionCleared?.Invoke(e)); break; }
                case ServiceCommand.EventSessionScreen: { var e = ServiceFrame.Decode<SessionScreenEvent>(payload); Raise(() => SessionScreen?.Invoke(e)); break; }
                case ServiceCommand.EventSessionData: { var e = ServiceFrame.Decode<SessionDataEvent>(payload); Raise(() => SessionData?.Invoke(e)); break; }
                case ServiceCommand.EventFlashProgress: { var e = ServiceFrame.Decode<FlashProgressEvent>(payload); Raise(() => FlashProgress?.Invoke(e)); break; }
                case ServiceCommand.EventScreenChanged: { var e = ServiceFrame.Decode<ScreenChangedEvent>(payload); Raise(() => ScreenChanged?.Invoke(e)); break; }
                case ServiceCommand.EventScreenRemoved: { var e = ServiceFrame.Decode<NameKey>(payload).Name; Raise(() => ScreenRemoved?.Invoke(e)); break; }
                case ServiceCommand.EventDeviceChanged: { var e = ServiceFrame.Decode<DeviceChangedEvent>(payload); Raise(() => DeviceChanged?.Invoke(e)); break; }
                case ServiceCommand.EventDeviceRemoved: { var e = ServiceFrame.Decode<NameKey>(payload).Name; Raise(() => DeviceRemoved?.Invoke(e)); break; }
                case ServiceCommand.EventProviderChanged: { var e = ServiceFrame.Decode<ProviderInfo>(payload); Raise(() => ProviderChanged?.Invoke(e)); break; }
                case ServiceCommand.EventProviderRemoved: { var e = ServiceFrame.Decode<NameKey>(payload).Name; Raise(() => ProviderRemoved?.Invoke(e)); break; }
                case ServiceCommand.EventLockChanged: { var e = ServiceFrame.Decode<LockInfo>(payload); Raise(() => LockChanged?.Invoke(e)); break; }
                case ServiceCommand.EventSettingsChanged: { var e = ServiceFrame.Decode<Settings>(payload); Raise(() => SettingsChanged?.Invoke(e)); break; }
                case ServiceCommand.EventWebPairingChanged: { var e = ServiceFrame.Decode<WebPairing>(payload); Raise(() => WebPairingChanged?.Invoke(e)); break; }
                case ServiceCommand.EventAccessChanged:
                    {
                        // Updated here, before the event is raised, so a request made from a handler already sees it.
                        var e = ServiceFrame.Decode<AccessChangedEvent>(payload).AccessLevel;
                        _accessLevel = (int)e;
                        Raise(() => AccessChanged?.Invoke(e));
                        break;
                    }
            }
        }
        catch (InvalidDataException) { /* ignore an event we can't parse */ }
    }

    void Raise(Action action)
    {
        if (_context == null)
        {
            try { action(); } catch { /* a handler must not kill the read loop */ }
        }
        else
        {
            _context.Post(_ => action(), null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        await _pipe.DisposeAsync();
        if (_readLoop != null) { try { await _readLoop; } catch { } }
        foreach (var pending in _pending.Values) pending.Completion.TrySetCanceled();
        _writeLock.Dispose();
    }
}
