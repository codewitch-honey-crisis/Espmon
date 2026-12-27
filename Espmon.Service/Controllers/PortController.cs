using HWKit;
using HWKit.Plugins;

using System.Reflection;
using System.Runtime.Versioning;
using System.Text;

namespace Espmon.Service;

/// <summary>Thrown by controller operations; carries the protocol result code.</summary>
public sealed class ServiceException : Exception
{
    public ServiceResult Result { get; }
    public ServiceException(ServiceResult result, string message) : base(message) { Result = result; }
}

/// <summary>
/// Owns everything the service manages: HWKit providers, screens, devices and
/// the serial sessions, plus their persistence in the data folder. All
/// members must be used on the controller thread (<see cref="SyncContext"/>).
///
/// Every change goes through a method here, which validates it, checks the
/// caller's expected revision, saves it, bumps the revision and raises the
/// matching event. Nothing else mutates controller state.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PortController : IDisposable
{
    readonly HardwareInfoCollection _hardwareInfo = new();
    readonly List<ProviderController> _providers = [];
    readonly List<ScreenController> _screens = [];
    readonly List<DeviceController> _devices = [];
    readonly List<SessionController> _sessions = [];
    Timer? _timer;
    int _timerIteration;
    int _tickPending;
    ulong _revision;
    bool _isDisposed;

    public PortController(string dataPath, ControllerThread syncContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataPath);
        if (!Directory.Exists(dataPath)) throw new ArgumentException("The specified path does not exist", nameof(dataPath));
        DataPath = dataPath;
        SyncContext = syncContext;
        // Seed from the clock so revisions never repeat across service restarts.
        _revision = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
    }

    public string DataPath { get; }
    public ControllerThread SyncContext { get; }
    public bool IsStarted { get; private set; }

    bool _devicesEnabled = true;

    /// <summary>
    /// When false, every serial port is released and none are opened, so other
    /// tools can use them. A board being flashed is kept until the flash ends.
    /// Controller thread only.
    /// </summary>
    public bool DevicesEnabled
    {
        get => _devicesEnabled;
        set
        {
            if (_devicesEnabled == value) return;
            _devicesEnabled = value;
            if (IsStarted) RefreshSessions();
        }
    }

    bool _autoUpgradeFirmware;

    /// <summary>
    /// When true, a device whose firmware build is older than the service's is flashed
    /// automatically. Turning it off never interrupts a flash already running.
    /// Controller thread only.
    /// </summary>
    public bool AutoUpgradeFirmware
    {
        get => _autoUpgradeFirmware;
        set
        {
            if (_autoUpgradeFirmware == value) return;
            _autoUpgradeFirmware = value;
            // Either way, start over: turning it on again gives every board fresh attempts.
            foreach (var (serial, state) in _autoUpgrade.ToArray())
            {
                if (!state.Running) _autoUpgrade.Remove(serial);
            }
            if (!value)
            {
                foreach (var session in _sessions) session.AutoUpgradeError = string.Empty;
            }
        }
    }

    public IReadOnlyList<ProviderController> Providers => _providers;
    public IReadOnlyList<ScreenController> Screens => _screens;
    public IReadOnlyList<DeviceController> Devices => _devices;
    public IReadOnlyList<SessionController> Sessions => _sessions;

    // ---- events (raised on the controller thread) -------------------------

    public event Action<SessionController>? SessionChanged;
    public event Action<string>? SessionRemoved;
    public event Action<SessionController>? SessionCleared;
    public event Action<SessionController, ScreenFormat>? SessionScreen;
    public event Action<SessionController, ScreenData>? SessionData;
    public event Action<SessionController, string, int>? FlashProgress;
    /// <summary>(old name or null if new, screen)</summary>
    public event Action<string?, ScreenController>? ScreenChanged;
    public event Action<string>? ScreenRemoved;
    /// <summary>(old name or null if new, device)</summary>
    public event Action<string?, DeviceController>? DeviceChanged;
    public event Action<string>? DeviceRemoved;
    public event Action<ProviderController>? ProviderChanged;
    /// <summary>A plugin provider was removed (its identifier).</summary>
    public event Action<string>? ProviderRemoved;

    internal void NotifySessionChanged(SessionController session) => SessionChanged?.Invoke(session);
    internal void NotifySessionClear(SessionController session) => SessionCleared?.Invoke(session);
    internal void NotifySessionScreen(SessionController session, ScreenFormat format) => SessionScreen?.Invoke(session, format);
    internal void NotifySessionData(SessionController session, ScreenData data) => SessionData?.Invoke(session, data);

    ulong NextRevision() => ++_revision;

    // ---- lifecycle ----------------------------------------------------------

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (IsStarted) return;
        LoadProviders();
        LoadScreens();
        LoadDevices();
        RefreshSessions();
        IsStarted = true;
        _stopping = new CancellationTokenSource();
        _timerIteration = 0;
        _timer = new Timer(_ => OnTimer(), null, 100, 100);
    }

    public void Stop()
    {
        if (!IsStarted) return;
        IsStarted = false;
        _timer?.Dispose();
        _timer = null;
        // Abandons automatic flashes in progress (esptool is killed); the board is
        // flashed again when the service next starts.
        _stopping.Cancel();
        _autoUpgrade.Clear();
        foreach (var session in _sessions)
        {
            try { session.Disconnect(); } catch { }
            session.Dispose();
        }
        _sessions.Clear();
        foreach (var provider in _providers)
        {
            try { provider.Stop(); } catch { }
        }
        _hardwareInfo.Providers.Clear();
        _providers.Clear();
        _screens.Clear();
        _devices.Clear();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        Stop();
        _hardwareInfo.Dispose();
        _isDisposed = true;
    }

    // ---- HWKit --------------------------------------------------------------

    /// <summary>Evaluates a query. Throws if it fails, so callers can report why.</summary>
    public List<HardwareInfoEntry> Evaluate(HardwareInfoExpression expression) => expression.Evaluate(_hardwareInfo).ToList();

    public string GetUnit(HardwareInfoExpression expression)
    {
        try { return expression.GetUnit(_hardwareInfo); }
        catch { return string.Empty; }
    }

    public float EvaluateFirstValue(HardwareInfoExpression expression)
    {
        try { return expression.Evaluate(_hardwareInfo).First().Value; }
        catch { return float.NaN; }
    }

    public string EvaluateFirstUnit(HardwareInfoExpression expression)
    {
        try { return expression.Evaluate(_hardwareInfo).FirstOrDefault(HardwareInfoEntry.Empty).Unit; }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Evaluates once and returns the first entry's value and unit together, so the
    /// unit always belongs to the value (alt() can switch sources between evaluations).
    /// NaN and "" if the query fails or yields nothing.
    /// </summary>
    public (float Value, string Unit) EvaluateFirst(HardwareInfoExpression expression)
    {
        try
        {
            var entry = expression.Evaluate(_hardwareInfo).FirstOrDefault(HardwareInfoEntry.Empty);
            return (entry.Value, entry.Unit);
        }
        catch { return (float.NaN, string.Empty); }
    }

    // ---- providers ----------------------------------------------------------

    void LoadProviders()
    {
        var path = Path.Combine(DataPath, "providers.json");
        List<(ProviderController Provider, bool IsStarted)> entries;
        ProviderPlugins.PrepareFolder();
        try
        {
            var json = ReadJson<JsonArray>(path, "Espmon.Service.providers.json");
            // Plugin files no entry refers to were removed earlier, while they were loaded.
            // Only when the list was read: a damaged file says nothing about which are in use.
            ProviderPlugins.DeleteUnused(json.OfType<JsonObject>()
                .Select(o => o.TryGetValue("plugin", out var f) ? f as string : null)
                .OfType<string>());
            entries = ProviderController.FromJson(this, json);
        }
        catch
        {
            // Recover from a bad providers file.
            try { File.Delete(path); } catch { }
            entries = ProviderController.FromJson(this, ReadJson<JsonArray>(path, "Espmon.Service.providers.json"));
        }
        _hardwareInfo.MinimumTrackingInterval = TimeSpan.FromMilliseconds(100);
        _hardwareInfo.Providers.Clear();
        foreach (var (provider, isStarted) in entries)
        {
            provider.Revision = NextRevision();
            _providers.Add(provider);
            _hardwareInfo.Providers.Add(provider.Provider);
            if (isStarted)
            {
                try { provider.Start(); }
                catch (Exception ex) { Console.Error.WriteLine($"[Espmon.Service] provider {provider.Identifier} failed to start: {ex.Message}"); }
            }
        }
    }

    public ProviderController GetProvider(string identifier)
        => _providers.Find(p => p.Identifier.Equals(identifier, StringComparison.OrdinalIgnoreCase))
           ?? throw new ServiceException(ServiceResult.ResultNotFound, $"Provider '{identifier}' was not found.");

    public ProviderController SetProviderStarted(string identifier, bool isStarted, ulong expectedRevision)
    {
        var provider = GetProvider(identifier);
        CheckRevision(provider.Revision, expectedRevision, "provider", identifier);
        if (provider.IsStarted == isStarted) return provider;
        try
        {
            if (isStarted) provider.Start(); else provider.Stop();
        }
        catch (Exception ex)
        {
            throw new ServiceException(ServiceResult.ResultError, $"Could not {(isStarted ? "start" : "stop")} '{identifier}': {ex.Message}");
        }
        provider.Revision = NextRevision();
        SaveProviders();
        ProviderChanged?.Invoke(provider);
        return provider;
    }

    void SaveProviders() => WriteJson(Path.Combine(DataPath, "providers.json"), ProviderController.ToJson(_providers));

    /// <summary>
    /// Adds a plugin that Espmon.Elevation has already copied into the providers folder, and
    /// starts it. The caller must have checked the client is an elevated administrator.
    /// </summary>
    public ProviderController AddPluginProvider(string fileName)
    {
        if (!ProviderPlugins.IsValidFileName(fileName))
        {
            throw new ServiceException(ServiceResult.ResultInvalid, $"\"{fileName}\" isn't a plugin file name.");
        }
        if (_providers.Any(p => string.Equals(p.PluginFile, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ServiceException(ServiceResult.ResultAlreadyExists, $"{fileName} has already been added.");
        }
        NativeProvider loaded;
        try { loaded = ProviderPlugins.Load(fileName); }
        catch (Exception ex) { throw new ServiceException(ServiceResult.ResultInvalid, ex.Message); }
        if (_providers.Any(p => p.Identifier.Equals(loaded.Identifier, StringComparison.OrdinalIgnoreCase)))
        {
            var identifier = loaded.Identifier;
            loaded.Dispose();
            throw new ServiceException(ServiceResult.ResultAlreadyExists, $"A provider called \"{identifier}\" is already installed.");
        }
        var provider = new ProviderController(this, loaded, fileName);
        provider.Revision = NextRevision();
        _providers.Add(provider);
        _hardwareInfo.Providers.Add(loaded);
        try { provider.Start(); }
        catch (Exception ex) { Console.Error.WriteLine($"[Espmon.Service] provider {provider.Identifier} failed to start: {ex.Message}"); }
        SaveProviders();
        ProviderChanged?.Invoke(provider);
        return provider;
    }

    /// <summary>
    /// Removes a plugin provider. Built-in providers can't be removed. The DLL stays loaded
    /// (Native AOT libraries can't be unloaded) and is deleted when the service next starts.
    /// </summary>
    public ProviderController RemoveProvider(string identifier, ulong expectedRevision)
    {
        var provider = GetProvider(identifier);
        if (!provider.IsRemovable)
        {
            throw new ServiceException(ServiceResult.ResultInvalid, $"{provider.Name} is built into Espmon and can't be removed. You can switch it off instead.");
        }
        CheckRevision(provider.Revision, expectedRevision, "provider", identifier);
        try { provider.Stop(); }
        catch (Exception ex) { Console.Error.WriteLine($"[Espmon.Service] provider {identifier} failed to stop: {ex.Message}"); }
        _hardwareInfo.Providers.Remove(provider.Provider);
        _providers.Remove(provider);
        try { provider.Provider.Dispose(); } catch { }
        SaveProviders();
        ProviderRemoved?.Invoke(provider.Identifier);
        return provider;
    }

    // ---- screens ------------------------------------------------------------

    void LoadScreens()
    {
        foreach (var file in Directory.GetFiles(DataPath, "*.screen.json"))
        {
            try
            {
                var name = Path.GetFileName(file)[..^".screen.json".Length];
                var screen = ScreenController.FromJson(this, name, File.ReadAllText(file, Encoding.UTF8));
                screen.Revision = NextRevision();
                _screens.Add(screen);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Espmon.Service] skipping {file}: {ex.Message}");
            }
        }
    }

    public ScreenController? FindScreen(string name)
        => _screens.Find(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public ScreenController GetScreen(string name)
        => FindScreen(name) ?? throw new ServiceException(ServiceResult.ResultNotFound, $"Screen '{name}' was not found.");

    /// <summary>Parses a screen definition without adding it, e.g. to preview unsaved edits.</summary>
    public ScreenController ParseScreen(string name, string json)
    {
        try { return ScreenController.FromJson(this, name, json); }
        catch (ScreenParseException ex) { throw new ServiceException(ServiceResult.ResultInvalid, ex.Message); }
    }

    public ScreenController CreateScreen(string name, string? json)
    {
        name = ValidateName(name, "screen");
        if (FindScreen(name) != null) throw new ServiceException(ServiceResult.ResultAlreadyExists, $"A screen named '{name}' already exists.");
        var screen = string.IsNullOrWhiteSpace(json) ? ScreenController.CreateDefault(this, name) : ParseScreen(name, json);
        screen.Revision = NextRevision();
        _screens.Add(screen);
        SaveScreen(screen);
        ScreenChanged?.Invoke(null, screen);
        return screen;
    }

    public ScreenController UpdateScreen(string name, string json, ulong expectedRevision)
    {
        var old = GetScreen(name);
        CheckRevision(old.Revision, expectedRevision, "screen", name);
        var screen = ParseScreen(old.Name, json);
        screen.Revision = NextRevision();
        _screens[_screens.IndexOf(old)] = screen;
        foreach (var device in _devices)
        {
            for (var i = 0; i < device.Screens.Count; i++)
            {
                if (device.Screens[i] == old) device.Screens[i] = screen;
            }
        }
        SaveScreen(screen);
        ScreenChanged?.Invoke(screen.Name, screen);
        foreach (var session in _sessions.Where(s => s.Screen == old).ToArray()) session.ResendScreen();
        return screen;
    }

    public ScreenController RenameScreen(string name, string newName, ulong expectedRevision)
    {
        var screen = GetScreen(name);
        CheckRevision(screen.Revision, expectedRevision, "screen", name);
        newName = ValidateName(newName, "screen");
        var existing = FindScreen(newName);
        if (existing != null && existing != screen) throw new ServiceException(ServiceResult.ResultAlreadyExists, $"A screen named '{newName}' already exists.");
        var oldName = screen.Name;
        if (oldName == newName) return screen;
        screen.Name = newName;
        screen.Revision = NextRevision();
        SaveScreen(screen);
        if (!oldName.Equals(newName, StringComparison.OrdinalIgnoreCase)) DeleteFile($"{oldName}.screen.json");
        ScreenChanged?.Invoke(oldName, screen);
        // Devices list screens by name, so their definitions changed too.
        foreach (var device in _devices.Where(d => d.Screens.Contains(screen)).ToArray()) CommitDevice(device, device.Name);
        foreach (var session in _sessions.Where(s => s.Screen == screen)) NotifySessionChanged(session);
        return screen;
    }

    public ScreenController DeleteScreen(string name, ulong expectedRevision)
    {
        var screen = GetScreen(name);
        CheckRevision(screen.Revision, expectedRevision, "screen", name);
        _screens.Remove(screen);
        DeleteFile($"{screen.Name}.screen.json");
        ScreenRemoved?.Invoke(screen.Name);
        foreach (var device in _devices.Where(d => d.Screens.Contains(screen)).ToArray())
        {
            device.Screens.RemoveAll(s => s == screen);
            if (device.ScreenIndex >= device.Screens.Count) device.ScreenIndex = device.Screens.Count > 0 ? 0 : -1;
            CommitDevice(device, device.Name);
        }
        foreach (var session in _sessions.Where(s => s.Screen == screen).ToArray()) session.ResendScreen();
        return screen;
    }

    void SaveScreen(ScreenController screen) => WriteJson(Path.Combine(DataPath, $"{screen.Name}.screen.json"), screen.ToJson());

    // ---- devices ------------------------------------------------------------

    void LoadDevices()
    {
        foreach (var file in Directory.GetFiles(DataPath, "*.device.json"))
        {
            try
            {
                var name = Path.GetFileName(file)[..^".device.json".Length];
                var def = DeviceController.ParseJson(File.ReadAllText(file, Encoding.UTF8));
                var device = new DeviceController(this, name)
                {
                    MacAddress = def.MacAddress,
                    SerialNumbers = def.SerialNumbers,
                    Revision = NextRevision()
                };
                // Silently drop screens that no longer exist so the device still loads.
                foreach (var screenName in def.ScreenNames)
                {
                    var screen = FindScreen(screenName);
                    if (screen != null) device.Screens.Add(screen);
                }
                if (def.ScreenIndex > -1 && def.ScreenIndex < device.Screens.Count) device.ScreenIndex = def.ScreenIndex;
                _devices.Add(device);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Espmon.Service] skipping {file}: {ex.Message}");
            }
        }
    }

    public DeviceController? FindDevice(string name)
        => _devices.Find(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public DeviceController GetDevice(string name)
        => FindDevice(name) ?? throw new ServiceException(ServiceResult.ResultNotFound, $"Device '{name}' was not found.");

    /// <summary>
    /// Applies a device definition. The MAC address identifies the device and
    /// cannot change; screen_index is runtime state and is ignored.
    /// </summary>
    public DeviceController UpdateDevice(string name, string json, ulong expectedRevision)
    {
        var device = GetDevice(name);
        CheckRevision(device.Revision, expectedRevision, "device", name);
        DeviceController.Definition def;
        try { def = DeviceController.ParseJson(json); }
        catch (ScreenParseException ex) { throw new ServiceException(ServiceResult.ResultInvalid, ex.Message); }
        if (!def.MacAddress.AsSpan().SequenceEqual(device.MacAddress))
        {
            throw new ServiceException(ServiceResult.ResultInvalid, "A device's MAC address cannot be changed.");
        }
        var screens = new List<ScreenController>(def.ScreenNames.Length);
        foreach (var screenName in def.ScreenNames)
        {
            screens.Add(FindScreen(screenName) ?? throw new ServiceException(ServiceResult.ResultInvalid, $"Screen '{screenName}' does not exist."));
        }
        device.SerialNumbers = def.SerialNumbers;
        device.Screens.Clear();
        device.Screens.AddRange(screens);
        if (device.ScreenIndex >= device.Screens.Count) device.ScreenIndex = device.Screens.Count > 0 ? 0 : -1;
        CommitDevice(device, device.Name);
        foreach (var session in _sessions.Where(s => s.Device == device)) session.ResendScreen();
        return device;
    }

    public DeviceController RenameDevice(string name, string newName, ulong expectedRevision)
    {
        var device = GetDevice(name);
        CheckRevision(device.Revision, expectedRevision, "device", name);
        newName = ValidateName(newName, "device");
        var existing = FindDevice(newName);
        if (existing != null && existing != device) throw new ServiceException(ServiceResult.ResultAlreadyExists, $"A device named '{newName}' already exists.");
        var oldName = device.Name;
        if (oldName == newName) return device;
        device.Name = newName;
        CommitDevice(device, oldName);
        if (!oldName.Equals(newName, StringComparison.OrdinalIgnoreCase)) DeleteFile($"{oldName}.device.json");
        foreach (var session in _sessions.Where(s => s.Device == device)) NotifySessionChanged(session);
        return device;
    }

    /// <summary>
    /// Forgets a device. Its session is disconnected and stays closed until
    /// it is explicitly connected again, which re-creates the device.
    /// </summary>
    public DeviceController DeleteDevice(string name, ulong expectedRevision)
    {
        var device = GetDevice(name);
        CheckRevision(device.Revision, expectedRevision, "device", name);
        _devices.Remove(device);
        DeleteFile($"{device.Name}.device.json");
        DeviceRemoved?.Invoke(device.Name);
        foreach (var session in _sessions.Where(s => s.Device == device))
        {
            session.Disconnect();
            session.Device = null;
            session.ResendScreen(); // clears the screen
            NotifySessionChanged(session);
        }
        foreach (var session in _sessions.Where(s => s.CandidateDevice == device))
        {
            session.CandidateDevice = null;
        }
        return device;
    }

    /// <summary>Called by a session after a successful ident: finds or creates the device.</summary>
    internal DeviceController AttachDevice(SessionController session, byte[] macAddress)
    {
        var device = _devices.Find(d => d.MacAddress.AsSpan().SequenceEqual(macAddress));
        if (device == null)
        {
            device = new DeviceController(this, UniqueName(DeviceController.FormatMac(macAddress, '-'), n => FindDevice(n) != null))
            {
                MacAddress = macAddress,
                SerialNumbers = [session.SerialNumber]
            };
            _devices.Add(device);
            CommitDevice(device, null);
        }
        else if (!device.SerialNumbers.Contains(session.SerialNumber))
        {
            device.SerialNumbers = [.. device.SerialNumbers, session.SerialNumber];
            CommitDevice(device, device.Name);
        }
        if (PortEntry.IsLocationBasedSerial(session.SerialNumber))
        {
            // A location-based serial names a USB port, and this device is the one in
            // it now. Take it off every other device, so a port only ever points at the
            // last device confirmed there and the lists don't keep growing.
            foreach (var other in _devices)
            {
                if (other == device || !other.SerialNumbers.Contains(session.SerialNumber)) continue;
                other.SerialNumbers = other.SerialNumbers.Where(s => s != session.SerialNumber).ToArray();
                CommitDevice(other, other.Name);
            }
        }
        return device;
    }

    /// <summary>Persists a device's screen index without bumping its revision.</summary>
    internal void SaveDeviceState(DeviceController device) => TrySaveDevice(device);

    void CommitDevice(DeviceController device, string? oldName)
    {
        device.Revision = NextRevision();
        TrySaveDevice(device);
        DeviceChanged?.Invoke(oldName, device);
    }

    void TrySaveDevice(DeviceController device)
    {
        try { WriteJson(Path.Combine(DataPath, $"{device.Name}.device.json"), device.ToJson()); }
        catch (Exception ex) { Console.Error.WriteLine($"[Espmon.Service] could not save device {device.Name}: {ex.Message}"); }
    }

    // ---- sessions -----------------------------------------------------------

    public SessionController GetSession(string serialNumber)
        => _sessions.Find(s => s.SerialNumber.Equals(serialNumber, StringComparison.OrdinalIgnoreCase))
           ?? throw new ServiceException(ServiceResult.ResultNotFound, $"No serial port with serial number '{serialNumber}' is attached.");

    /// <summary>Re-enumerates serial ports, adding new sessions and removing unplugged ones.</summary>
    public void RefreshSessions()
    {
        var ports = new Dictionary<string, PortEntry>(StringComparer.OrdinalIgnoreCase);
        // Devices switched off: treat every port as gone, which releases them all.
        if (_devicesEnabled)
        {
            try
            {
                foreach (var port in EspSerialSession.GetPorts()) ports.TryAdd(port.SerialNumber, port);
            }
            catch (Exception ex)
            {
                // Keep the current sessions rather than dropping them all on a transient failure.
                Console.Error.WriteLine($"[Espmon.Service] could not enumerate serial ports: {ex.Message}");
                return;
            }
        }

        for (var i = _sessions.Count - 1; i >= 0; --i)
        {
            var session = _sessions[i];
            // Native-USB boards drop off the bus while esptool resets them; keep the session.
            if (ports.Remove(session.SerialNumber) || session.IsBusyFlashing) continue;
            _sessions.RemoveAt(i);
            try { session.Disconnect(); } catch { }
            session.Dispose();
            SessionRemoved?.Invoke(session.SerialNumber);
        }
        foreach (var port in ports.Values)
        {
            var device = _devices.Find(d => d.SerialNumbers.Contains(port.SerialNumber, StringComparer.OrdinalIgnoreCase));
            SessionController session;
            if (port.IsLocationBased)
            {
                // The serial only says which USB port this is, so any board in the port
                // matches. Remember the device as a candidate to connect to, but don't
                // show it as that device until its MAC confirms it.
                // With no candidate it may still be a known device in a new port, so a
                // USB one gets a single try (see TryConnectSessions).
                session = new SessionController(this, port.PortName, port.SerialNumber, null)
                {
                    CandidateDevice = device,
                    CanProbe = device == null && port.IsUsb,
                    IsLocationBased = true,
                    UsbVid = port.UsbVid,
                    UsbPid = port.UsbPid
                };
            }
            else
            {
                session = new SessionController(this, port.PortName, port.SerialNumber, device)
                {
                    UsbVid = port.UsbVid,
                    UsbPid = port.UsbPid
                };
            }
            _sessions.Add(session);
            SessionChanged?.Invoke(session);
        }
    }

    public async Task FlashAsync(SessionController session, FirmwareEntry firmware, CancellationToken cancellationToken)
    {
        var progress = new InlineProgress(p => FlashProgress?.Invoke(session, p.Action, p.Progress));
        await session.FlashAsync(firmware, progress, cancellationToken);
    }

    /// <summary>Flashes the probe for the device's chip, then the firmware for the board it reports.</summary>
    public async Task<FirmwareEntry> AutoFlashAsync(SessionController session, CancellationToken cancellationToken)
    {
        var progress = new InlineProgress(p => FlashProgress?.Invoke(session, p.Action, p.Progress));
        return await session.AutoFlashAsync(progress, cancellationToken);
    }

    public async Task ResetAsync(SessionController session, CancellationToken cancellationToken)
    {
        var progress = new InlineProgress(p => FlashProgress?.Invoke(session, p.Action, p.Progress));
        await session.ResetAsync(progress, cancellationToken);
    }

    /// <summary>Reports straight to the controller thread (Progress&lt;T&gt; would capture the context lazily).</summary>
    sealed class InlineProgress(Action<(string Action, int Progress)> report) : IProgress<(string Action, int Progress)>
    {
        readonly ControllerThread? _thread = SynchronizationContext.Current as ControllerThread;
        public void Report((string Action, int Progress) value)
        {
            if (_thread == null || _thread.IsCurrent) report(value);
            else _thread.Post(_ => report(value), null);
        }
    }

    // ---- refresh timer --------------------------------------------------------

    void OnTimer()
    {
        // Never let ticks pile up behind slow work on the controller thread.
        if (Interlocked.Exchange(ref _tickPending, 1) == 1) return;
        SyncContext.Post(_ =>
        {
            try { Tick(); }
            finally { Volatile.Write(ref _tickPending, 0); }
        }, null);
    }

    void Tick()
    {
        if (!IsStarted) return;
        var iter = _timerIteration++;
        RefreshForInterval(0);    // sessions without a screen: 10Hz
        RefreshForInterval(100);  // 10Hz
        if (iter % 2 == 0) RefreshForInterval(200); // 5Hz
        switch (iter % 10)
        {
            case 0:
                RefreshForInterval(1000); // 1Hz
                break;
            case 9: // every second expire HWKit history, update firmware and reconnect known devices
                _hardwareInfo.ExpireTracking();
                TryAutoUpgrade();
                TryConnectSessions();
                break;
        }
        if (iter == 49) // every 5 seconds look for new or removed ports
        {
            _timerIteration = 0;
            RefreshSessions();
            RetryProviders();
        }
    }

    void RefreshForInterval(int interval)
    {
        foreach (var session in _sessions.ToArray())
        {
            var screenInterval = session.Device != null && session.ScreenIndex > -1 && session.Screen != null ? session.Screen.Interval : 0;
            if (screenInterval == interval) session.Refresh();
        }
    }

    // A provider can be switched on while what it reads isn't there yet (Core Temp not
    // running when the service starts, say). Keep trying, so its paths appear once it is.
    void RetryProviders()
    {
        foreach (var provider in _providers)
        {
            if (provider.IsStarted && provider.Provider.Status != HardwareInfoProviderStatus.Started)
            {
                try { provider.Provider.Start(); } catch { /* try again next time */ }
            }
            // The description says what's wrong, so tell clients when that changes
            var description = provider.Description;
            if (description == provider.ReportedDescription) continue;
            provider.ReportedDescription = description;
            ProviderChanged?.Invoke(provider);
        }
    }

    void TryConnectSessions()
    {
        foreach (var session in _sessions)
        {
            // Nothing answered last time. A port known to be an Espmon board gets a few
            // more tries, spaced out (a board can miss the first one after a resume or a
            // service restart); anything else waits for an unplug, a flash or an
            // explicit connect.
            if (session.IdentFailed && !session.CanAutoRetry) continue;
            var device = session.Device ?? session.CandidateDevice;
            if (device == null || device.MacAddress.All(b => b == 0))
            {
                // Unknown port: only a USB port with a location-based serial gets one
                // try, since it may be a known device in a new port. If nothing answers,
                // IdentFailed stops further tries until it is unplugged.
                if (!session.CanProbe || session.Probed) continue;
                session.Probed = true;
            }
            if (session.Status is SessionStatus.Closed or SessionStatus.RequiresFlash)
            {
                try { session.Connect(); } catch { }
            }
        }
    }

    // ---- automatic firmware upgrade ------------------------------------------------

    /// <summary>
    /// Flashes per board before giving up, until the board reports the service's build
    /// (flashed by hand, say), the setting is turned off and on, or the service restarts.
    /// </summary>
    const int MaxAutoUpgradeAttempts = 3;
    static readonly TimeSpan AutoUpgradeRetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>Per serial number. Kept across unplugs so an interrupted flash can be finished.</summary>
    sealed class AutoUpgradeState
    {
        public int Attempts;
        public bool Running;
        public DateTime NotBefore;
        // What was being flashed, for finishing a flash that left the board unable to answer.
        public string Slug = string.Empty;
        public byte[] Mac = [];
        public string Error = string.Empty;
    }

    readonly Dictionary<string, AutoUpgradeState> _autoUpgrade = new(StringComparer.OrdinalIgnoreCase);
    CancellationTokenSource _stopping = new();

    /// <summary>Starts an automatic flash for each board that needs one. Runs once a second.</summary>
    void TryAutoUpgrade()
    {
        if (!_autoUpgradeFirmware) return;
        var now = DateTime.UtcNow;
        foreach (var session in _sessions.ToArray())
        {
            if (session.IsBusyFlashing) continue;
            _autoUpgrade.TryGetValue(session.SerialNumber, out var state);
            if (state is { Running: true }) continue;

            if (session.HasCurrentIdent && session.Build >= FirmwareBuild.Timestamp)
            {
                // Up to date (perhaps thanks to us, perhaps flashed by hand): forget the attempts.
                if (state != null) _autoUpgrade.Remove(session.SerialNumber);
                session.AutoUpgradeError = string.Empty;
                continue;
            }
            if (state != null && state.Attempts >= MaxAutoUpgradeAttempts)
            {
                // Given up. Say so on this board (also after it was unplugged and plugged
                // back in), but not on some other board that turned up in the same USB port.
                if (!session.HasCurrentIdent || session.MacAddress.AsSpan().SequenceEqual(state.Mac))
                {
                    session.AutoUpgradeError = state.Error.Length != 0
                        ? $"Automatic firmware update failed after {MaxAutoUpgradeAttempts} attempts: {state.Error}"
                        : $"Automatic firmware update gave up after {MaxAutoUpgradeAttempts} attempts: the device still reports older firmware after flashing.";
                }
                continue;
            }

            if (session.HasCurrentIdent)
            {
                // The firmware answered, so what it reports is what is on the board.
                // Only a strictly newer build is flashed: never a downgrade.
                if (session.Device == null) continue;
                var firmware = FirmwareEntry.Find(session.Slug);
                if (firmware == null) continue; // a board this version of Espmon has no firmware for
                state ??= new AutoUpgradeState();
                if (now < state.NotBefore) continue;
                state.Slug = firmware.Slug;
                state.Mac = session.MacAddress.ToArray();
                _autoUpgrade[session.SerialNumber] = state;
                _ = AutoUpgradeAsync(session, firmware, state, verifyMac: false);
            }
            else if (state != null && session.IdentFailed && state.Slug.Length != 0 && now >= state.NotBefore)
            {
                // An earlier automatic flash didn't finish and the board no longer answers
                // (the PC slept, say). Finish it, once esptool confirms it's the same board:
                // a location-based serial number only names the USB port.
                var firmware = FirmwareEntry.Find(state.Slug);
                if (firmware == null) { _autoUpgrade.Remove(session.SerialNumber); continue; }
                _ = AutoUpgradeAsync(session, firmware, state, verifyMac: true);
            }
        }
    }

    async Task AutoUpgradeAsync(SessionController session, FirmwareEntry firmware, AutoUpgradeState state, bool verifyMac)
    {
        state.Running = true;
        session.AutoUpgradeError = string.Empty;
        session.AutoUpgrading = true;
        var suspends = PowerGuard.SuspendCount;
        var stopping = _stopping.Token;
        try
        {
            if (verifyMac)
            {
                FlashProgress?.Invoke(session, "Checking the device before finishing its firmware update...", -1);
                var mac = await session.ReadMacAsync(stopping);
                if (mac == null || !mac.AsSpan().SequenceEqual(state.Mac))
                {
                    // Not the board we were flashing, or nothing answered. Leave it alone.
                    _autoUpgrade.Remove(session.SerialNumber);
                    return;
                }
            }
            FlashProgress?.Invoke(session, $"Updating firmware automatically (attempt {state.Attempts + 1} of {MaxAutoUpgradeAttempts})...", -1);
            await FlashAsync(session, firmware, stopping);
            // A flash that worked still counts: the attempts are only forgotten once the
            // board answers with the new build (TryAutoUpgrade). So firmware that keeps
            // reporting an older build is flashed at most MaxAutoUpgradeAttempts times.
            state.Attempts++;
            state.Error = string.Empty;
            state.NotBefore = DateTime.UtcNow + AutoUpgradeRetryDelay;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The service is stopping.
        }
        catch (Exception ex)
        {
            // A flash cut short by the PC sleeping doesn't count against the board.
            if (PowerGuard.SuspendCount == suspends) state.Attempts++;
            state.Error = FirstLine(ex.Message);
            state.NotBefore = DateTime.UtcNow + AutoUpgradeRetryDelay;
            Console.Error.WriteLine($"[Espmon.Service] automatic firmware update of {session.PortName} failed (attempt {state.Attempts} of {MaxAutoUpgradeAttempts}): {ex.Message}");
        }
        finally
        {
            state.Running = false;
            // TryAutoUpgrade reports giving up on its next pass.
            if (_sessions.Contains(session)) session.AutoUpgrading = false;
        }
    }

    static string FirstLine(string text)
    {
        var line = text.AsSpan().Trim();
        var end = line.IndexOfAny('\r', '\n');
        if (end > -1) line = line[..end];
        return line.Length > 200 ? string.Concat(line[..200], "...") : line.ToString();
    }

    // ---- helpers ----------------------------------------------------------------

    static void CheckRevision(ulong current, ulong expected, string kind, string name)
    {
        if (expected != 0 && expected != current)
        {
            throw new ServiceException(ServiceResult.ResultConflict, $"The {kind} '{name}' was changed by someone else.");
        }
    }

    static string ValidateName(string name, string kind)
    {
        name = name?.Trim() ?? string.Empty;
        if (name.Length == 0) throw new ServiceException(ServiceResult.ResultInvalid, $"The {kind} name cannot be empty.");
        if (Encoding.UTF8.GetByteCount(name) > 127) throw new ServiceException(ServiceResult.ResultInvalid, $"The {kind} name is too long.");
        if (name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) > -1 || name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) > -1)
        {
            throw new ServiceException(ServiceResult.ResultInvalid, $"The {kind} name '{name}' contains characters that cannot be used in a file name.");
        }
        return name;
    }

    static string UniqueName(string baseName, Func<string, bool> exists)
    {
        var name = baseName;
        for (var i = 2; exists(name); ++i) name = $"{baseName} {i}";
        return name;
    }

    void DeleteFile(string fileName)
    {
        try { File.Delete(Path.Combine(DataPath, fileName)); }
        catch (Exception ex) { Console.Error.WriteLine($"[Espmon.Service] could not delete {fileName}: {ex.Message}"); }
    }

    static void WriteJson(string path, IJsonElement json)
    {
        // Write then replace, so a crash mid-write can't leave a truncated file.
        var temp = path + ".tmp";
        using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
        {
            json.WriteTo(writer);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Reads a JSON file, creating it from an embedded default first if it doesn't exist.</summary>
    static T ReadJson<T>(string path, string defaultResource) where T : class
    {
        if (!File.Exists(path))
        {
            using var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(defaultResource)
                ?? throw new InvalidProgramException($"{defaultResource} not found in executable resources");
            using var to = File.Create(path);
            from.CopyTo(to);
        }
        using var reader = new StreamReader(path, Encoding.UTF8);
        return JsonObject.ReadFrom(reader) as T ?? throw new InvalidDataException($"{path} is not valid");
    }
}
