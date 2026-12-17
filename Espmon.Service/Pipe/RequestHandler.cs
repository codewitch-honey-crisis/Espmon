using HWKit;

using System.Runtime.Versioning;

using static Espmon.Service.ServiceCommand;

namespace Espmon.Service;

/// <summary>
/// Executes requests against the <see cref="PortController"/> on the
/// controller thread and encodes the response frames.
/// </summary>
[SupportedOSPlatform("windows")]
sealed class RequestHandler
{
    readonly PortController _port;
    readonly ControllerThread _thread;
    readonly EditLocks _locks;
    readonly HardwareQueries _queries;
    readonly ServiceSettings _settings;
    readonly BrowserPairing _pairing;
    readonly CancellationToken _stopping;
    // Unsaved screen definitions each client is previewing, by screen name, so a
    // draft keeps its expression objects (and their history) between polls.
    readonly Dictionary<ClientConnection, Dictionary<string, (string Json, ScreenController Screen)>> _drafts = [];

    // What a browser (the web UI) may do: look at screens, devices and sessions, and
    // change which screen a device shows. Nothing that edits, flashes or changes settings.
    static readonly HashSet<ServiceCommand> BrowserCommands =
    [
        CmdHello, CmdSubscribe,
        CmdScreenList, CmdScreenGet, CmdScreenEvaluate,
        CmdDeviceList, CmdDeviceGet,
        CmdSessionList, CmdSessionSetScreen
    ];
    const ServiceEvents BrowserEvents = ServiceEvents.EventsScreens | ServiceEvents.EventsDevices
        | ServiceEvents.EventsSessions | ServiceEvents.EventsSessionData;

    // What a viewer's application may do: what a browser may, plus the read-only lists the
    // application shows (who is editing what, providers, firmware, settings), looking for
    // newly plugged-in ports, and the pairing code, so a viewer can pair a phone. No sensor
    // queries: a viewer sees only saved screens.
    static readonly HashSet<ServiceCommand> ViewerCommands =
    [
        .. BrowserCommands,
        CmdLockList, CmdProviderList, CmdFirmwareList, CmdSettingsGet, CmdWebPairingGet, CmdSessionRefresh
    ];

    public RequestHandler(PortController port, ControllerThread thread, EditLocks locks, ServiceSettings settings, BrowserPairing pairing, AccessPolicy access, CancellationToken stopping)
    {
        _port = port;
        _thread = thread;
        _locks = locks;
        _settings = settings;
        _pairing = pairing;
        Access = access;
        _queries = new HardwareQueries(port);
        _stopping = stopping;
    }

    /// <summary>Who may edit. Read by each connection on its first frame.</summary>
    public AccessPolicy Access { get; }

    /// <summary>Raised after someone left the editors' group, so every connection is re-checked now.</summary>
    public event Action? MembershipChanged;

    static bool IsAllowed(ClientConnection client, ServiceCommand cmd) =>
        client.IsBrowser ? BrowserCommands.Contains(cmd) : client.IsEditor || ViewerCommands.Contains(cmd);

    static byte[] Denied(ClientConnection client, ServiceCommand cmd, uint id) => client.IsBrowser
        ? Error(cmd, id, ServiceResult.ResultUnknownCommand, "Not available from a browser.")
        : Error(cmd, id, ServiceResult.ResultAccessDenied, "You can only view Espmon on this PC. Ask someone who can edit it to add you.");

    /// <summary>
    /// Gives <paramref name="client"/> a new level. A connection that can no longer edit loses
    /// its edit locks and drafts, as if it had disconnected. Either way it is told. Controller thread only.
    /// </summary>
    public void ApplyLevel(ClientConnection client, AccessLevel level)
    {
        if (client.IsBrowser || client.Level == level) return;
        client.Level = level;
        if (level != AccessLevel.AccessEditor) Forget(client);
        try
        {
            client.Send(ServiceFrame.Encode(ServiceCommand.EventAccessChanged, 0, false, new AccessChangedEvent { AccessLevel = level }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not tell client {client.Name} its access changed: {ex.Message}");
        }
    }

    /// <summary>A client disconnected: drop its locks and cached state. Controller thread only.</summary>
    public void Forget(ClientConnection client)
    {
        _locks.ReleaseAll(client);
        _queries.Forget(client);
        _drafts.Remove(client);
    }

    /// <summary>
    /// Queues the request on the controller thread before returning, so
    /// requests from one client run in the order they arrived.
    /// </summary>
    public async Task HandleAsync(ClientConnection client, FrameHeader header, byte[] payload, CancellationToken ct)
    {
        var cmd = header.Command;
        var id = header.RequestID;
        if (!IsAllowed(client, cmd))
        {
            client.Send(Denied(client, cmd, id));
            return;
        }
        // Checked again on the controller thread, where levels change, so a request already
        // queued when its connection lost editing is refused rather than run.
        var work = cmd is CmdSessionFlash or CmdSessionReset or CmdSessionDetectTarget
            ? _thread.InvokeAsync(() => IsAllowed(client, cmd)
                ? HandleLongRunningAsync(cmd, id, payload)
                : Task.FromResult<List<byte[]>>([Denied(client, cmd, id)]))
            : _thread.InvokeAsync(() => IsAllowed(client, cmd)
                ? Handle(client, cmd, id, payload)
                : [Denied(client, cmd, id)]);
        List<byte[]> frames;
        try
        {
            frames = await work;
        }
        catch (Exception ex)
        {
            frames = [Error(cmd, id, ServiceResult.ResultError, ex.Message)];
        }
        foreach (var frame in frames) client.Send(frame);
    }

    List<byte[]> Handle(ClientConnection client, ServiceCommand cmd, uint id, byte[] payload)
    {
        try
        {
            switch (cmd)
            {
                case CmdHello:
                    {
                        var req = ServiceFrame.Decode<HelloRequest>(payload);
                        if (!client.IsBrowser) client.Name = req.ClientName; // a browser is named by where it connected from
                        return One(cmd, id, new HelloResponse
                        {
                            Status = req.ProtocolVersion == ServiceFrame.ProtocolVersion
                                ? ServiceFrame.Ok
                                : ServiceFrame.Fail(ServiceResult.ResultInvalid, $"The service speaks protocol version {ServiceFrame.ProtocolVersion}, the client {req.ProtocolVersion}."),
                            ProtocolVersion = ServiceFrame.ProtocolVersion,
                            FirmwareVersionMajor = FirmwareBuild.VersionMajor,
                            FirmwareVersionMinor = FirmwareBuild.VersionMinor,
                            FirmwareBuild = FirmwareBuild.Timestamp,
                            ClientID = client.Id,
                            AccessLevel = client.Level
                        });
                    }
                case CmdSubscribe:
                    // A viewer's application may follow everything it can see, editors' changes included.
                    client.Subscriptions = (ServiceEvents)(byte)(ServiceFrame.Decode<SubscribeRequest>(payload).Events
                        & (uint)(client.IsBrowser ? BrowserEvents : ServiceEvents.EventsAll));
                    return Ok(cmd, id);

                case CmdRemoveOwnAccess:
                    {
                        // Only the account this connection was identified as, never one named by the client.
                        var user = client.UserSid
                            ?? throw new ServiceException(ServiceResult.ResultInvalid, "Could not tell which Windows account you are.");
                        var empty = Access.RemoveMember(user);
                        // Answer first, then re-check: the AccessChanged event follows the response.
                        _thread.Post(_ => MembershipChanged?.Invoke(), null);
                        return One(cmd, id, new RemoveOwnAccessResponse { Status = ServiceFrame.Ok, GroupEmpty = empty });
                    }

                case CmdHardwareEvaluate:
                    return EvaluateHardware(cmd, id, ServiceFrame.Decode<HardwareEvaluateRequest>(payload).Query);
                case CmdHardwareQuery:
                    return One(cmd, id, _queries.Query(client, ServiceFrame.Decode<HardwareQueryRequest>(payload).Query));
                case CmdHardwareSuggest:
                    return Chunk(cmd, id, _queries.Suggest(client, ServiceFrame.Decode<HardwareQueryRequest>(payload).Query), 8,
                        items => new HardwareSuggestResponse { Status = ServiceFrame.Ok, Suggestions = items });

                // ---- edit locks
                case CmdLockAcquire:
                    {
                        var key = ServiceFrame.Decode<LockKey>(payload);
                        CheckExists(key.Kind, key.Name);
                        return One(cmd, id, new LockResponse { Status = ServiceFrame.Ok, Lock = _locks.Acquire(client, key.Kind, key.Name) });
                    }
                case CmdLockRelease:
                    {
                        var key = ServiceFrame.Decode<LockKey>(payload);
                        return One(cmd, id, new LockResponse { Status = ServiceFrame.Ok, Lock = _locks.Release(client, key.Kind, key.Name) });
                    }
                case CmdLockList:
                    return Chunk(cmd, id, _locks.All.ToList(), 64, items => new LockListResponse { Status = ServiceFrame.Ok, Locks = items });

                // ---- providers
                case CmdProviderList:
                    // Chunked now that plugins can make the list longer than one frame holds.
                    return Chunk(cmd, id, _port.Providers, 16, items => new ProviderListResponse
                    {
                        Status = ServiceFrame.Ok,
                        Providers = items.Select(ProtocolMapper.ToInfo).ToArray()
                    });
                case CmdProviderSetStarted:
                    {
                        var req = ServiceFrame.Decode<ProviderSetStartedRequest>(payload);
                        var provider = _port.SetProviderStarted(req.Identifier, req.IsStarted, req.ExpectedRevision);
                        return One(cmd, id, new ProviderResponse { Status = ServiceFrame.Ok, Provider = ProtocolMapper.ToInfo(provider) });
                    }
                case CmdProviderAdd:
                    {
                        // A plugin runs inside this service, as SYSTEM. Only Espmon.Elevation, running
                        // elevated after a UAC prompt, may add one.
                        if (!client.IsElevatedAdministrator())
                        {
                            throw new ServiceException(ServiceResult.ResultInvalid, "Adding a provider needs administrator permission.");
                        }
                        var provider = _port.AddPluginProvider(ServiceFrame.Decode<ProviderAddRequest>(payload).FileName);
                        return One(cmd, id, new ProviderResponse { Status = ServiceFrame.Ok, Provider = ProtocolMapper.ToInfo(provider) });
                    }
                case CmdProviderRemove:
                    {
                        var req = ServiceFrame.Decode<ProviderRemoveRequest>(payload);
                        var provider = _port.RemoveProvider(req.Identifier, req.ExpectedRevision);
                        return One(cmd, id, new ProviderResponse { Status = ServiceFrame.Ok, Provider = ProtocolMapper.ToInfo(provider) });
                    }

                // ---- screens
                case CmdScreenList:
                    return Chunk(cmd, id, _port.Screens, 64, items => new ScreenListResponse
                    {
                        Status = ServiceFrame.Ok,
                        Screens = items.Select(s => new ScreenSummary { Name = s.Name, Revision = s.Revision }).ToArray()
                    });
                case CmdScreenGet:
                    return Screen(cmd, id, _port.GetScreen(ServiceFrame.Decode<NameKey>(payload).Name));
                case CmdScreenCreate:
                    {
                        var req = ServiceFrame.Decode<ScreenCreateRequest>(payload);
                        return Screen(cmd, id, _port.CreateScreen(req.Name, req.Json));
                    }
                case CmdScreenUpdate:
                    {
                        var req = ServiceFrame.Decode<ScreenUpdateRequest>(payload);
                        _locks.CheckWritable(client, LockKind.LockScreen, req.Name);
                        return Screen(cmd, id, _port.UpdateScreen(req.Name, req.Json, req.ExpectedRevision));
                    }
                case CmdScreenRename:
                    {
                        var req = ServiceFrame.Decode<RenameRequest>(payload);
                        _locks.CheckWritable(client, LockKind.LockScreen, req.Name);
                        var screen = _port.RenameScreen(req.Name, req.NewName, req.ExpectedRevision);
                        _locks.Rename(LockKind.LockScreen, req.Name, screen.Name);
                        return Screen(cmd, id, screen);
                    }
                case CmdScreenDelete:
                    {
                        var req = ServiceFrame.Decode<DeleteRequest>(payload);
                        _locks.CheckWritable(client, LockKind.LockScreen, req.Name);
                        var screen = _port.DeleteScreen(req.Name, req.ExpectedRevision);
                        _locks.Remove(LockKind.LockScreen, screen.Name);
                        return Screen(cmd, id, screen);
                    }
                case CmdScreenEvaluate:
                    {
                        var req = ServiceFrame.Decode<ScreenEvaluateRequest>(payload);
                        if (!client.IsEditor && !string.IsNullOrWhiteSpace(req.Json))
                        {
                            throw new ServiceException(client.IsBrowser ? ServiceResult.ResultInvalid : ServiceResult.ResultAccessDenied,
                                "Only saved screens can be shown here; previewing unsaved changes is for editors.");
                        }
                        var screen = string.IsNullOrWhiteSpace(req.Json)
                            ? _port.GetScreen(req.Name)
                            : GetDraft(client, req.Name, req.Json);
                        // Sample first: the format's units come from the sampled values.
                        var data = screen.GetData();
                        return One(cmd, id, new ScreenEvaluateResponse
                        {
                            Status = ServiceFrame.Ok,
                            Format = screen.GetFormat(0),
                            Data = data
                        });
                    }

                // ---- devices
                case CmdDeviceList:
                    return Chunk(cmd, id, _port.Devices, 64, items => new DeviceListResponse
                    {
                        Status = ServiceFrame.Ok,
                        Devices = items.Select(d => new DeviceSummary { Name = d.Name, Revision = d.Revision, MacAddress = d.MacAddress }).ToArray()
                    });
                case CmdDeviceGet:
                    return Device(cmd, id, _port.GetDevice(ServiceFrame.Decode<NameKey>(payload).Name));
                case CmdDeviceUpdate:
                    {
                        var req = ServiceFrame.Decode<DeviceUpdateRequest>(payload);
                        _locks.CheckWritable(client, LockKind.LockDevice, req.Name);
                        return Device(cmd, id, _port.UpdateDevice(req.Name, req.Json, req.ExpectedRevision));
                    }
                case CmdDeviceRename:
                    {
                        var req = ServiceFrame.Decode<RenameRequest>(payload);
                        _locks.CheckWritable(client, LockKind.LockDevice, req.Name);
                        var device = _port.RenameDevice(req.Name, req.NewName, req.ExpectedRevision);
                        _locks.Rename(LockKind.LockDevice, req.Name, device.Name);
                        return Device(cmd, id, device);
                    }
                case CmdDeviceDelete:
                    {
                        var req = ServiceFrame.Decode<DeleteRequest>(payload);
                        _locks.CheckWritable(client, LockKind.LockDevice, req.Name);
                        var device = _port.DeleteDevice(req.Name, req.ExpectedRevision);
                        _locks.Remove(LockKind.LockDevice, device.Name);
                        return Device(cmd, id, device);
                    }

                // ---- sessions
                case CmdSessionRefresh:
                    _port.RefreshSessions();
                    goto case CmdSessionList;
                case CmdSessionList:
                    return Chunk(cmd, id, _port.Sessions, 64, items => new SessionListResponse
                    {
                        Status = ServiceFrame.Ok,
                        Sessions = items.Select(ProtocolMapper.ToInfo).ToArray()
                    });
                case CmdSessionConnect:
                    {
                        var session = _port.GetSession(ServiceFrame.Decode<SessionKey>(payload).SerialNumber);
                        try { session.Connect(); }
                        catch (InvalidOperationException ex) { throw new ServiceException(ServiceResult.ResultUnavailable, ex.Message); }
                        catch (Exception ex) { throw new ServiceException(ServiceResult.ResultError, $"Could not open {session.PortName}: {ex.Message}"); }
                        return Session(cmd, id, session);
                    }
                case CmdSessionDisconnect:
                    {
                        var session = _port.GetSession(ServiceFrame.Decode<SessionKey>(payload).SerialNumber);
                        session.Disconnect();
                        return Session(cmd, id, session);
                    }
                case CmdSessionSetScreen:
                    {
                        var req = ServiceFrame.Decode<SessionSetScreenRequest>(payload);
                        var session = _port.GetSession(req.SerialNumber);
                        if (session.Device == null || req.ScreenIndex < 0 || req.ScreenIndex >= session.Device.Screens.Count)
                        {
                            throw new ServiceException(ServiceResult.ResultInvalid, "The screen index is out of range for this device.");
                        }
                        if (session.Status is not (SessionStatus.Busy or SessionStatus.NeedScreen))
                        {
                            throw new ServiceException(ServiceResult.ResultUnavailable, "The device is not connected.");
                        }
                        session.SetScreenIndex(req.ScreenIndex);
                        return Session(cmd, id, session);
                    }

                // ---- settings and browser pairing
                case CmdSettingsGet:
                    return One(cmd, id, new SettingsResponse { Status = ServiceFrame.Ok, Settings = _settings.Current });
                case CmdSettingsSet:
                    {
                        var settings = _settings.Update(ServiceFrame.Decode<Settings>(payload));
                        // Applied here as well as at startup; the web server follows the setting itself.
                        _port.DevicesEnabled = settings.DevicesEnabled;
                        _port.AutoUpgradeFirmware = settings.AutoUpgradeFirmware;
                        return One(cmd, id, new SettingsResponse { Status = ServiceFrame.Ok, Settings = settings });
                    }
                case CmdWebPairingGet:
                    return One(cmd, id, new WebPairingResponse { Status = ServiceFrame.Ok, Pairing = _pairing.Info });
                case CmdWebForgetBrowsers:
                    _pairing.ForgetAll();
                    return One(cmd, id, new WebPairingResponse { Status = ServiceFrame.Ok, Pairing = _pairing.Info });

                case CmdFirmwareList:
                    return One(cmd, id, new FirmwareListResponse
                    {
                        Status = ServiceFrame.Ok,
                        Boards = FirmwareEntry.GetFirmwareEntries().Take(32)
                            .Select(e => new FirmwareBoard { DisplayName = e.DisplayName, Slug = e.Slug, Target = e.Target, Autodetect = ProbeEntry.HasProbe(e.Target) }).ToArray()
                    });

                default:
                    return [Error(cmd, id, ServiceResult.ResultUnknownCommand, $"Unknown command {(int)cmd}")];
            }
        }
        catch (ServiceException ex) when (ex.Result == ServiceResult.ResultConflict)
        {
            return [Conflict(cmd, id, payload, ex.Message)];
        }
        catch (LockedException ex)
        {
            return [ServiceFrame.Encode(cmd, id, false, new LockResponse { Status = ServiceFrame.Fail(ServiceResult.ResultLocked, ex.Message), Lock = ex.Lock })];
        }
        catch (ServiceException ex)
        {
            return [Error(cmd, id, ex.Result, ex.Message)];
        }
        catch (InvalidDataException ex)
        {
            return [Error(cmd, id, ServiceResult.ResultInvalid, ex.Message)];
        }
        catch (Exception ex)
        {
            return [Error(cmd, id, ServiceResult.ResultError, ex.Message)];
        }
    }

    async Task<List<byte[]>> HandleLongRunningAsync(ServiceCommand cmd, uint id, byte[] payload)
    {
        try
        {
            SessionController session;
            if (cmd == CmdSessionDetectTarget)
            {
                session = _port.GetSession(ServiceFrame.Decode<SessionKey>(payload).SerialNumber);
                var target = await session.DetectTargetAsync(_stopping);
                return One(cmd, id, new SessionTargetResponse { Status = ServiceFrame.Ok, SerialNumber = session.SerialNumber, Target = target });
            }
            if (cmd == CmdSessionFlash)
            {
                var req = ServiceFrame.Decode<SessionFlashRequest>(payload);
                session = _port.GetSession(req.SerialNumber);
                var firmware = req.Autodetect ? null : FirmwareEntry.Find(req.Slug)
                    ?? throw new ServiceException(ServiceResult.ResultNotFound, $"No firmware for '{req.Slug}'.");
                if (session.IsBusyFlashing) throw new ServiceException(ServiceResult.ResultUnavailable, "The device is already being flashed or reset.");
                // Deliberately not cancelled when the requesting client goes away:
                // an interrupted flash leaves the board unusable until reflashed.
                if (firmware == null) await _port.AutoFlashAsync(session, _stopping);
                else await _port.FlashAsync(session, firmware, _stopping);
            }
            else
            {
                session = _port.GetSession(ServiceFrame.Decode<SessionKey>(payload).SerialNumber);
                if (session.IsBusyFlashing) throw new ServiceException(ServiceResult.ResultUnavailable, "The device is already being flashed or reset.");
                await _port.ResetAsync(session, _stopping);
            }
            return Session(cmd, id, session);
        }
        catch (ServiceException ex)
        {
            return [Error(cmd, id, ex.Result, ex.Message)];
        }
        catch (Exception ex)
        {
            return [Error(cmd, id, ServiceResult.ResultError, ex.Message)];
        }
    }

    void CheckExists(LockKind kind, string name)
    {
        if (kind == LockKind.LockScreen) _port.GetScreen(name);
        else _port.GetDevice(name);
    }

    /// <summary>The parsed form of a client's unsaved screen, reused while its JSON is unchanged.</summary>
    ScreenController GetDraft(ClientConnection client, string name, string json)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "(preview)";
        if (!_drafts.TryGetValue(client, out var perClient)) _drafts[client] = perClient = new(StringComparer.OrdinalIgnoreCase);
        if (perClient.TryGetValue(name, out var draft) && draft.Json == json) return draft.Screen;
        var screen = _port.ParseScreen(name, json);
        perClient[name] = (json, screen);
        return screen;
    }

    List<byte[]> EvaluateHardware(ServiceCommand cmd, uint id, string query)
    {
        HardwareInfoExpression expression;
        try
        {
            expression = string.IsNullOrWhiteSpace(query) ? new HardwareInfoEmptyExpression() : HardwareInfoExpression.Parse(query);
        }
        catch (Exception ex)
        {
            throw new ServiceException(ServiceResult.ResultInvalid, ex.Message);
        }
        List<HardwareInfoEntry> entries;
        try
        {
            entries = _port.Evaluate(expression);
        }
        catch (Exception ex)
        {
            throw new ServiceException(ServiceResult.ResultError, $"Evaluation failed: {ex.Message}");
        }
        var unit = _port.GetUnit(expression);
        return Chunk(cmd, id, entries, 64, items => new HardwareEvaluateResponse
        {
            Status = ServiceFrame.Ok,
            Unit = unit,
            Entries = items.Select(e => new HardwareEntry { Path = e.Path ?? string.Empty, Unit = e.Unit, Value = SafeValue(e) }).ToArray()
        });
    }

    static float SafeValue(HardwareInfoEntry entry)
    {
        try { return entry.Value; }
        catch { return float.NaN; }
    }

    // ---- response helpers -----------------------------------------------------

    List<byte[]> Screen(ServiceCommand cmd, uint id, ScreenController screen)
        => One(cmd, id, new ScreenResponse { Status = ServiceFrame.Ok, Screen = ProtocolMapper.ToInfo(screen) });

    List<byte[]> Device(ServiceCommand cmd, uint id, DeviceController device)
        => One(cmd, id, new DeviceResponse { Status = ServiceFrame.Ok, Device = ProtocolMapper.ToInfo(device) });

    static List<byte[]> Session(ServiceCommand cmd, uint id, SessionController session)
        => One(cmd, id, new SessionResponse { Status = ServiceFrame.Ok, Session = ProtocolMapper.ToInfo(session) });

    static List<byte[]> Ok(ServiceCommand cmd, uint id) => One(cmd, id, new EmptyResponse { Status = ServiceFrame.Ok });

    static List<byte[]> One<T>(ServiceCommand cmd, uint id, in T response) where T : struct, IServiceMessage<T>
        => [ServiceFrame.Encode(cmd, id, false, response)];

    /// <summary>Splits a list across frames; every frame but the last is flagged "more".</summary>
    static List<byte[]> Chunk<TItem, TResponse>(ServiceCommand cmd, uint id, IReadOnlyList<TItem> items, int size, Func<TItem[], TResponse> build)
        where TResponse : struct, IServiceMessage<TResponse>
    {
        var count = Math.Max(1, (items.Count + size - 1) / size);
        var frames = new List<byte[]>(count);
        for (var i = 0; i < count; i++)
        {
            var slice = items.Skip(i * size).Take(size).ToArray();
            frames.Add(ServiceFrame.Encode(cmd, id, i < count - 1, build(slice)));
        }
        return frames;
    }

    static byte[] Error(ServiceCommand cmd, uint id, ServiceResult result, string message)
        => ServiceFrame.Encode(cmd, id, false, new EmptyResponse { Status = ServiceFrame.Fail(result, message) });

    /// <summary>A conflict answers with the current state, so the client can merge or retry.</summary>
    byte[] Conflict(ServiceCommand cmd, uint id, byte[] payload, string message)
    {
        var status = ServiceFrame.Fail(ServiceResult.ResultConflict, message);
        try
        {
            string? name = cmd switch
            {
                CmdScreenUpdate => ServiceFrame.Decode<ScreenUpdateRequest>(payload).Name,
                CmdDeviceUpdate => ServiceFrame.Decode<DeviceUpdateRequest>(payload).Name,
                CmdScreenRename or CmdDeviceRename => ServiceFrame.Decode<RenameRequest>(payload).Name,
                CmdScreenDelete or CmdDeviceDelete => ServiceFrame.Decode<DeleteRequest>(payload).Name,
                CmdProviderSetStarted => ServiceFrame.Decode<ProviderSetStartedRequest>(payload).Identifier,
                CmdProviderRemove => ServiceFrame.Decode<ProviderRemoveRequest>(payload).Identifier,
                _ => null
            };
            switch (cmd)
            {
                case CmdScreenUpdate or CmdScreenRename or CmdScreenDelete when _port.FindScreen(name!) is { } screen:
                    return ServiceFrame.Encode(cmd, id, false, new ScreenResponse { Status = status, Screen = ProtocolMapper.ToInfo(screen) });
                case CmdDeviceUpdate or CmdDeviceRename or CmdDeviceDelete when _port.FindDevice(name!) is { } device:
                    return ServiceFrame.Encode(cmd, id, false, new DeviceResponse { Status = status, Device = ProtocolMapper.ToInfo(device) });
                case CmdProviderSetStarted or CmdProviderRemove:
                    return ServiceFrame.Encode(cmd, id, false, new ProviderResponse { Status = status, Provider = ProtocolMapper.ToInfo(_port.GetProvider(name!)) });
            }
        }
        catch { /* fall back to a bare status */ }
        return ServiceFrame.Encode(cmd, id, false, new EmptyResponse { Status = status });
    }
}
