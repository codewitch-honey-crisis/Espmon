using Espmon.Service.Device;

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;

namespace Espmon.Service;

/// <summary>
/// One attached serial port and the ESP32 on the other end of it. Runs the
/// device protocol from interface.h (unchanged): ident negotiation, screen
/// requests and data requests. Everything here runs on the controller thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SessionController : IDisposable
{
#if LOG_SERIAL && DEBUG
    const bool Logging = true;
#else
    const bool Logging = false;
#endif
    readonly EspSerialSession _transport;
    long _startIdentTicks;
    long _gotIdentTicks;
    long _lastIdentSendTicks;
    long _lastFrameTicks;
    int _autoRetries;
    long _autoRetryAfterTicks;

    // How long to keep asking a board who it is before giving up. The firmware only
    // resets its frame numbering after 5 s without hearing from us (main.cpp), and
    // until then it rejects a fresh connection's frames. That happens whenever we
    // reconnect within 5 s of the last connection (the service restarting, a dropped
    // link) and was what made the old 3.3 s window fail "sometimes". 8 s covers it,
    // and a board that rebooted as the port opened.
    static readonly TimeSpan IdentTimeout = TimeSpan.FromSeconds(8);
    static readonly TimeSpan IdentResendInterval = TimeSpan.FromSeconds(1);
    // A running board sends a frame at least every 100 ms (a data request or a NOP).
    // Hearing nothing valid for this long means the link is dead even though the port
    // is still open: typically the PC slept (or Modern Standby paused us) long enough
    // for the board to give up and reset its numbering, after which every frame
    // either side sends is rejected and neither side ever recovers on its own.
    static readonly TimeSpan LinkTimeout = TimeSpan.FromSeconds(4);
    // After a failed ident, how long to wait before each automatic retry. Only for a
    // port we know belongs to an Espmon board; see CanAutoRetry.
    static readonly TimeSpan[] AutoRetryDelays =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)];
    // A location-based serial (CH34x and other bridges without a USB serial number) only
    // names the USB socket, and whatever is plugged in now may not be ours, so it gets
    // fewer retries.
    const int LocationBasedAutoRetries = 2;
    int _needScreen = -1;
    bool _dataReady;
    // The value units the device was last sent as the screen's suffixes.
    (string, string, string, string)? _sentUnits;
    bool _needsFlash;
    RequestIdent _ident;
    bool _isDisposed;

    public PortController Parent { get; }
    public string PortName { get; }
    public string SerialNumber { get; }
    public DeviceController? Device { get; internal set; }
    /// <summary>USB vendor ID of the port's USB device (identifies the UART bridge), 0 if not USB.</summary>
    public ushort UsbVid { get; init; }
    /// <summary>USB product ID of the port's USB device, 0 if not USB.</summary>
    public ushort UsbPid { get; init; }
    /// <summary>
    /// For a port with a location-based serial number: the device last seen in this
    /// port. It is only a guess, used to decide whether to connect; <see cref="Device"/>
    /// stays null until the device's MAC confirms who it is.
    /// </summary>
    public DeviceController? CandidateDevice { get; internal set; }
    /// <summary>
    /// Set when nothing answered the ident. The port is released and the session is not
    /// reconnected automatically until it is unplugged (which makes a new session),
    /// flashed, or connected explicitly.
    /// </summary>
    internal bool IdentFailed { get; private set; }
    /// <summary>
    /// A USB port with a location-based serial number that matched no device. It may
    /// still be a known device plugged into a new port, so it gets one automatic try.
    /// </summary>
    internal bool CanProbe { get; init; }
    /// <summary>The port's serial number only says which USB socket it is (see <see cref="PortEntry.IsLocationBased"/>).</summary>
    internal bool IsLocationBased { get; init; }

    /// <summary>
    /// The last ident failed, but this port belongs to an Espmon board, so it is worth
    /// trying again: right after a resume or a service restart the board may simply
    /// not have been ready. Bounded, with growing delays, so a board that really needs
    /// flashing (or a CH34x socket now holding something else) is soon left alone.
    /// A port no device is known for is never retried (TryConnectSessions probes it once).
    /// </summary>
    internal bool CanAutoRetry
    {
        get
        {
            if (!IdentFailed || (Device ?? CandidateDevice) == null) return false;
            var max = IsLocationBased ? LocationBasedAutoRetries : AutoRetryDelays.Length;
            return _autoRetries <= max && Stopwatch.GetTimestamp() >= _autoRetryAfterTicks;
        }
    }
    /// <summary>Set once the automatic try for a <see cref="CanProbe"/> port has been made.</summary>
    internal bool Probed { get; set; }
    public SessionStatus Status { get; private set; } = SessionStatus.Closed;
    public int ScreenIndex { get; private set; } = -1;
    public ScreenController? Screen { get; private set; }

    // From the device's ident packet.
    public int Id { get; private set; } = -1;
    public int VersionMajor { get; private set; }
    public int VersionMinor { get; private set; }
    public ulong Build { get; private set; }
    public byte[] MacAddress { get; private set; } = new byte[6];
    public string DisplayName { get; private set; } = string.Empty;
    public string Slug { get; private set; } = string.Empty;
    public int HorizontalResolution { get; private set; }
    public int VerticalResolution { get; private set; }
    public bool IsMonochrome { get; private set; }
    public float Dpi { get; private set; }
    public float PixelSize { get; private set; }
    public DeviceInput Input { get; private set; }

    internal SessionController(PortController parent, string portName, string serialNumber, DeviceController? device)
    {
        Parent = parent;
        PortName = portName;
        SerialNumber = serialNumber;
        Device = device;
        _transport = new EspSerialSession(PortName, Logging, parent.SyncContext);
        _transport.ConnectionError += (_, _) => Disconnect();
        _transport.FrameError += (_, _) => Disconnect();
        _transport.FrameReceived += OnFrameReceived;
    }

    public FirmwareUpgrade Upgrade
    {
        get
        {
            if (VersionMajor != FirmwareBuild.VersionMajor) return FirmwareUpgrade.Required;
            if (VersionMinor < FirmwareBuild.VersionMinor || Build != FirmwareBuild.Timestamp) return FirmwareUpgrade.Suggested;
            return FirmwareUpgrade.NotRequired;
        }
    }

    public bool IsBusyFlashing => Status is SessionStatus.Flashing or SessionStatus.Resetting;

    /// <summary>
    /// True once the firmware answered the ident on the current connection, so the
    /// version, build, slug and MAC above describe what is on the board right now.
    /// </summary>
    internal bool HasCurrentIdent => Status switch
    {
        SessionStatus.Busy or SessionStatus.ReadyForData or SessionStatus.NeedScreen => true,
        // Only an ident that came back with an incompatible major version leaves it here
        // with the port still claimed; a board that didn't answer sets IdentFailed.
        SessionStatus.RequiresFlash => !IdentFailed && VersionMajor != 0,
        _ => false
    };

    bool _autoUpgrading;
    string _autoUpgradeError = string.Empty;

    /// <summary>The service is updating this board's firmware on its own (see PortController).</summary>
    public bool AutoUpgrading
    {
        get => _autoUpgrading;
        internal set { if (_autoUpgrading == value) return; _autoUpgrading = value; Parent.NotifySessionChanged(this); }
    }

    /// <summary>Why the last automatic update failed; empty if it didn't.</summary>
    public string AutoUpgradeError
    {
        get => _autoUpgradeError;
        internal set { value ??= string.Empty; if (_autoUpgradeError == value) return; _autoUpgradeError = value; Parent.NotifySessionChanged(this); }
    }

    void SetStatus(SessionStatus status)
    {
        if (Status == status) return;
        Status = status;
        Parent.NotifySessionChanged(this);
    }

    // ---- connect / disconnect ------------------------------------------

    public void Connect()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        switch (Status)
        {
            case SessionStatus.Closed:
            case SessionStatus.RequiresFlash:
                if (_transport.IsOpen) _transport.Close();
                IdentFailed = false;
                _dataReady = false;
                _needScreen = ScreenIndex;
                _startIdentTicks = 0;
                _gotIdentTicks = 0;
                _lastIdentSendTicks = 0;
                _lastFrameTicks = Stopwatch.GetTimestamp();
                _needsFlash = false;
                _transport.Open();
                SetStatus(SessionStatus.Connecting);
                break;
            case SessionStatus.Flashing:
            case SessionStatus.Resetting:
                throw new InvalidOperationException("The session is busy flashing or resetting.");
            default:
                break; // already connected or connecting
        }
    }

    public void Disconnect()
    {
        if (_isDisposed || Status == SessionStatus.Closed) return;
        if (_transport.IsOpen) _transport.Close();
        _dataReady = false;
        _startIdentTicks = 0;
        _gotIdentTicks = 0;
        _needsFlash = false;
        SetStatus(SessionStatus.Closed);
    }

    // ---- screens --------------------------------------------------------

    /// <summary>Switches to a screen in the device's list (wrapping) and sends it.</summary>
    public void SetScreenIndex(int index)
    {
        var device = Device;
        if (index < 0 || device == null || device.Screens.Count == 0) return;
        if (Status is not (SessionStatus.Busy or SessionStatus.NeedScreen)) return;
        var si = index % device.Screens.Count;
        device.ScreenIndex = si;
        ScreenIndex = si;
        Screen = device.Screens[si];
        Parent.SaveDeviceState(device);
        SendScreen();
        Parent.NotifySessionChanged(this);
    }

    /// <summary>Re-sends the current screen, e.g. after its definition changed.</summary>
    internal void ResendScreen()
    {
        if (Device != null && Screen != null && Device.Screens.Contains(Screen))
        {
            SetScreenIndex(ScreenIndex);
        }
        else if (Device != null && Device.Screens.Count > 0 && Status is SessionStatus.Busy or SessionStatus.NeedScreen)
        {
            // The current screen went away; fall back to the first one.
            SetScreenIndex(Math.Max(0, Math.Min(ScreenIndex, Device.Screens.Count - 1)));
        }
        else if (Screen != null)
        {
            Screen = null;
            ScreenIndex = -1;
            Parent.NotifySessionChanged(this);
        }
    }

    void SendScreen()
    {
        _dataReady = false;
        _sentUnits = null;
        if (_transport.IsOpen)
        {
            TrySend(Command.CmdClear, []);
        }
        Parent.NotifySessionClear(this);
        if (Screen == null) return;
        var format = Screen.GetFormat(ScreenIndex);
        if (WriteScreen(format))
        {
            _dataReady = false;
        }
        _sentUnits = Screen.GetUnits();
        Parent.NotifySessionScreen(this, format);
    }

    /// <summary>
    /// Firmware 4.1 and later apply a CMD_SCREEN for the screen already showing in place
    /// when no CMD_CLEAR came first: only what changed repaints, and the graph keeps its history.
    /// Older firmware resets every value label to "---" instead, so it gets a full resend.
    /// </summary>
    bool SupportsInPlaceScreenUpdate => VersionMajor > 4 || (VersionMajor == 4 && VersionMinor >= 1);

    /// <summary>
    /// The unit labels are part of the screen, not the data, but a value's unit can change
    /// from sample to sample (alt() switching operands, say). Call after sampling: if any
    /// unit changed, resends the screen so the device relabels (and re-lays out) its units.
    /// Returns false if the screen had to be resent from scratch and data should wait.
    /// </summary>
    bool SyncUnits(ScreenController screen)
    {
        var units = screen.GetUnits();
        if (_sentUnits is { } sent && sent == units) return true;
        if (!SupportsInPlaceScreenUpdate)
        {
            SendScreen();
            return false;
        }
        var format = screen.GetFormat(ScreenIndex);
        WriteScreen(format); // no CMD_CLEAR: the device updates in place
        _sentUnits = units;
        Parent.NotifySessionScreen(this, format);
        return true;
    }

    bool WriteScreen(ScreenFormat format)
    {
        var packet = ToDevice(format);
        Span<byte> tmp = stackalloc byte[ResponseScreen.StructMaxSize];
        return packet.TryWrite(tmp, out var written) && TrySend(Command.CmdScreen, tmp[..written]);
    }

    void SendData()
    {
        var screen = Screen;
        if (screen == null) return;
        var data = screen.GetData();
        if (!SyncUnits(screen)) return;
        var packet = ToDevice(data);
        Span<byte> tmp = stackalloc byte[ResponseData.StructMaxSize];
        if (packet.TryWrite(tmp, out var written) && TrySend(Command.CmdData, tmp[..written]))
        {
            _dataReady = false;
        }
        Parent.NotifySessionData(this, data);
    }

    bool TrySend(Command cmd, ReadOnlySpan<byte> payload)
    {
        try
        {
            _transport.Send((byte)cmd, payload);
            return true;
        }
        catch (Win32Exception)
        {
            Disconnect();
            return false;
        }
    }

    // ---- device protocol (interface.h) -----------------------------------

    void OnFrameReceived(object? sender, FrameReceivedEventArgs e)
    {
        if (!_transport.IsOpen) return;
        // Only in-order, intact frames get here, so this is proof the link works.
        _lastFrameTicks = Stopwatch.GetTimestamp();
        switch ((Command)e.Command)
        {
            case Command.CmdScreen:
                if (_gotIdentTicks > 0 && RequestScreen.TryRead(e.Data, out var screenReq, out _))
                {
                    _needScreen = screenReq.ScreenIndex;
                    _dataReady = false;
                }
                break;
            case Command.CmdData:
                if (RequestData.TryRead(e.Data, out var dataReq, out _) && dataReq.ScreenIndex == ScreenIndex)
                {
                    // For 100 ms screens, answer the request as it arrives so the board's
                    // clock alone sets the pace. Waiting for our own 100 ms timer made the
                    // two clocks beat against each other: replies sometimes sat for most of
                    // a tick, or a tick found no request and an update was skipped (jitter).
                    // Slower screens keep the timer's throttling. A pending screen change
                    // still goes first, via Refresh(). This runs on the same SyncContext as
                    // the timer, so no extra locking is needed.
                    if (Status == SessionStatus.Busy && _needScreen < 0 && ScreenIndex > -1 &&
                        Screen is { Interval: 100 })
                    {
                        SendData();
                    }
                    else
                    {
                        _dataReady = true;
                    }
                }
                break;
            case Command.CmdIdent:
                RequestIdent.TryRead(e.Data, out _ident, out _);
                _gotIdentTicks = Stopwatch.GetTimestamp();
                break;
        }
    }

    /// <summary>Called by the refresh timer at the screen's interval.</summary>
    internal void Refresh()
    {
        if (_isDisposed) return;
        WriteLog();
        if (Status is SessionStatus.Busy or SessionStatus.NeedScreen && _transport.IsOpen &&
            Stopwatch.GetElapsedTime(_lastFrameTicks) > LinkTimeout)
        {
            // Dead link on an open port. Close it; TryConnectSessions reconnects within a
            // second with fresh frame numbering, which the board accepts once its own 5 s
            // timeout has reset it (the ident window allows for that).
            Console.Error.WriteLine($"[Espmon.Service] {PortName}: nothing heard for {LinkTimeout.TotalSeconds:0} s, reconnecting");
            Disconnect();
            return;
        }
        switch (Status)
        {
            case SessionStatus.Connecting:
                if (_transport.IsOpen && _startIdentTicks == 0)
                {
                    _startIdentTicks = Stopwatch.GetTimestamp();
                    _lastIdentSendTicks = _startIdentTicks;
                    if (TrySend(Command.CmdIdent, [])) SetStatus(SessionStatus.Negotiating);
                }
                break;
            case SessionStatus.Busy:
                if (_needScreen > -1 && _transport.IsOpen && Device != null && Device.Screens.Count > 0)
                {
                    var si = _needScreen % Device.Screens.Count;
                    _needScreen = -1;
                    SetScreenIndex(si);
                }
                else if (_dataReady && ScreenIndex > -1 && _transport.IsOpen)
                {
                    SendData();
                }
                break;
            case SessionStatus.Negotiating:
                Negotiate();
                break;
        }
    }

    void Negotiate()
    {
        if (!_transport.IsOpen || _startIdentTicks == 0) return;
        if (_needsFlash)
        {
            SetStatus(SessionStatus.RequiresFlash);
            return;
        }
        if (_gotIdentTicks != 0 && !string.IsNullOrEmpty(_ident.Slug))
        {
            Id = _ident.ID;
            VersionMajor = _ident.VersionMajor;
            VersionMinor = _ident.VersionMinor;
            Build = _ident.Build;
            MacAddress = _ident.MacAddress;
            DisplayName = _ident.DisplayName;
            Slug = _ident.Slug;
            HorizontalResolution = _ident.HorizontalResolution;
            VerticalResolution = _ident.VerticalResolution;
            IsMonochrome = _ident.IsMonochrome;
            Dpi = _ident.Dpi;
            PixelSize = _ident.PixelSize;
            Input = (DeviceInput)_ident.InputType;
            _ident.Slug = "";
            _autoRetries = 0;

            var device = Parent.AttachDevice(this, MacAddress);
            Device = device;
            CandidateDevice = null;
            _dataReady = false;
            if (Upgrade == FirmwareUpgrade.Required)
            {
                _needsFlash = true;
                SetStatus(SessionStatus.RequiresFlash);
            }
            else
            {
                _needScreen = device.ScreenIndex < 0 || device.Screens.Count == 0 ? 0 : device.ScreenIndex % device.Screens.Count;
                SetStatus(SessionStatus.Busy);
            }
            Parent.NotifySessionChanged(this);
        }
        else if (Stopwatch.GetElapsedTime(_startIdentTicks) < IdentTimeout)
        {
            // Ask again every second, unless the last request is still unacknowledged:
            // the transport is already resending that one, and the firmware answers each
            // request it accepts, so extra copies would only queue up.
            if (Stopwatch.GetElapsedTime(_lastIdentSendTicks) >= IdentResendInterval && !_transport.IsAwaitingAck)
            {
                _lastIdentSendTicks = Stopwatch.GetTimestamp();
                TrySend(Command.CmdIdent, []);
            }
        }
        else
        {
            // No (or incompatible) firmware answered. Leave it to the
            // application to offer a flash. Release the port so it isn't
            // held (or re-opened every second) for something that isn't ours,
            // and so other tools can use it.
            _needsFlash = true;
            IdentFailed = true;
            var max = IsLocationBased ? LocationBasedAutoRetries : AutoRetryDelays.Length;
            if (_autoRetries < max)
            {
                _autoRetryAfterTicks = Stopwatch.GetTimestamp() + (long)(AutoRetryDelays[_autoRetries].TotalSeconds * Stopwatch.Frequency);
            }
            _autoRetries++;
            Console.Error.WriteLine($"[Espmon.Service] {PortName}: no answer to ident (attempt {_autoRetries})");
            if (_transport.IsOpen) _transport.Close();
            SetStatus(SessionStatus.RequiresFlash);
        }
    }

    /// <summary>Debug builds append the raw serial traffic to &lt;port&gt;_log.txt in the data folder.</summary>
    void WriteLog()
    {
#if LOG_SERIAL && DEBUG
        var data = _transport.GetNextLogData();
        if (data.Length == 0) return;
        var text = System.Text.Encoding.UTF8.GetString(data);
        try { File.AppendAllText(Path.Combine(Parent.DataPath, $"{PortName}_log.txt"), text); } catch { }
        Debug.WriteLine(text);
#endif
    }

    // ---- flashing ---------------------------------------------------------

    const string BoardsResource = "Espmon.Service.Firmware.boards.zip";

    public async Task FlashAsync(FirmwareEntry firmware, IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (IsBusyFlashing) throw new InvalidOperationException("The session is already flashing or resetting.");

        // A session whose ident failed had its port released; still reconnect it
        // afterwards, as the port would have been open before that change.
        var wasOpen = _transport.IsOpen || IdentFailed;
        if (wasOpen)
        {
            progress?.Report(("Closing...", -1));
            Disconnect();
        }
        SetStatus(SessionStatus.Flashing);
        // An interrupted flash leaves the board unusable until it is flashed again,
        // so hold off idle sleep until esptool is done.
        using var keepAwake = PowerGuard.KeepAwake();
        try
        {
            await WriteImageAsync(BoardsResource, firmware.Slug, firmware.Offsets, "firmware", progress, cancellationToken);
            _needsFlash = false;
            VersionMajor = 0; // unknown until the next ident
            SetStatus(SessionStatus.Closed);
        }
        catch
        {
            SetStatus(SessionStatus.Closed);
            throw;
        }
        if (wasOpen) Connect();
    }

    // How long a probe has to answer: it boots, runs its checks (about a second),
    // and replies. Each attempt reopens the port, which restarts our frame numbering;
    // the probe restarts its own after 5 s of not hearing a frame it could accept,
    // so attempts are spaced a bit wider than that.
    static readonly TimeSpan ProbeAttemptTimeout = TimeSpan.FromSeconds(6);
    const int ProbeAttempts = 4;
    // A board on the chip's own USB port drops off the bus while esptool resets it,
    // so the port may not open straight away.
    static readonly TimeSpan ProbePortTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Flashes the probe for this device's chip, asks it which board it is on, then
    /// flashes that board's firmware. Returns the firmware flashed.
    /// </summary>
    /// <exception cref="ServiceException">ResultNotFound when the chip has no probe, or the
    /// probe couldn't tell which board this is (the probe is left on the device then, and
    /// the user picks the board instead).</exception>
    public async Task<FirmwareEntry> AutoFlashAsync(IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (IsBusyFlashing) throw new InvalidOperationException("The session is already flashing or resetting.");

        var wasOpen = _transport.IsOpen || IdentFailed;
        if (wasOpen)
        {
            progress?.Report(("Closing...", -1));
            Disconnect();
        }
        // Flashing from here on, before anything is awaited, so the reconnect timer
        // leaves the port alone for the whole operation.
        SetStatus(SessionStatus.Flashing);
        using var keepAwake = PowerGuard.KeepAwake();
        FirmwareEntry firmware;
        var flashed = false;
        try
        {
            // Usually known already: the app asks for it when the flash panel opens.
            progress?.Report(("Detecting the device's chip...", -1));
            var target = await ReadChipTargetAsync(cancellationToken);
            if (target.Length == 0)
            {
                throw new ServiceException(ServiceResult.ResultNotFound, "Couldn't tell which chip this device has. Choose its board from the list.");
            }
            var probe = ProbeEntry.Find(target)
                ?? throw new ServiceException(ServiceResult.ResultNotFound, $"This version of Espmon can't autodetect {target} boards. Choose the board from the list.");

            flashed = true; // from here on the board may no longer run what it did
            await WriteImageAsync(ProbeEntry.ZipResource, probe.Target, probe.Offsets, "probe", progress, cancellationToken);
            // Whatever happens next, the board now runs the probe, not Espmon.
            _needsFlash = true;
            VersionMajor = 0;
            progress?.Report(("Asking the probe which board this is...", -1));
            var id = await RunProbeAsync(progress, cancellationToken);
            var found = FirmwareEntry.FindById(id);
            if (found == null || (found.Target.Length > 0 && !found.Target.Equals(target, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ServiceException(ServiceResult.ResultNotFound, id == ProbeProtocol.UnknownBoard
                    ? "The probe couldn't tell which board this is. Choose it from the list."
                    : $"The probe reported board {id}, which this version of Espmon has no {target} firmware for. Choose the board from the list.");
            }
            firmware = found;
            Console.Error.WriteLine($"[Espmon.Service] {PortName}: probe detected {firmware.DisplayName} ({firmware.Slug})");
            progress?.Report(($"Detected {firmware.DisplayName}", -1));
            await WriteImageAsync(BoardsResource, firmware.Slug, firmware.Offsets, "firmware", progress, cancellationToken);
            _needsFlash = false;
            SetStatus(SessionStatus.Closed);
        }
        catch
        {
            SetStatus(SessionStatus.Closed);
            // Nothing was written (no probe for the chip, say): the board still runs
            // what it did, so put the connection back the way it was.
            if (!flashed && wasOpen && !_isDisposed)
            {
                try { Connect(); } catch { }
            }
            throw;
        }
        if (wasOpen) Connect();
        return firmware;
    }

    /// <summary>Talks to a probe that was just flashed: the board id it reports (0 if it couldn't tell).</summary>
    async Task<int> RunProbeAsync(IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= ProbeAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 1) progress?.Report(("Asking the probe which board this is...", -1));
            // A transport of its own, with no sync context: the session's transport
            // would route the reply through the Espmon protocol handling.
            var transport = new EspSerialSession(PortName, false, null, ackTimeoutMs: 500);
            var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.FrameReceived += (_, e) =>
            {
                if (e.Command == ProbeProtocol.Command && ProbeProtocol.ReadBoardId(e.Data) is { } id) reply.TrySetResult(id);
            };
            try
            {
                var openStarted = Stopwatch.GetTimestamp();
                while (true)
                {
                    try
                    {
                        transport.Open();
                        break;
                    }
                    catch (Win32Exception) when (Stopwatch.GetElapsedTime(openStarted) < ProbePortTimeout)
                    {
                        await Task.Delay(250, cancellationToken);
                    }
                }
                // One request is enough: the transport resends it until the probe
                // acknowledges it, and the probe answers each request it accepts.
                transport.Send(ProbeProtocol.Command, []);
                var done = await Task.WhenAny(reply.Task, Task.Delay(ProbeAttemptTimeout, cancellationToken));
                if (done == reply.Task) return await reply.Task;
                cancellationToken.ThrowIfCancellationRequested();
                Console.Error.WriteLine($"[Espmon.Service] {PortName}: no answer from the probe (attempt {attempt})");
            }
            catch (Win32Exception ex)
            {
                Console.Error.WriteLine($"[Espmon.Service] {PortName}: probe port error (attempt {attempt}): {ex.Message}");
                await Task.Delay(1000, cancellationToken);
            }
            finally
            {
                try { transport.Close(); } catch { }
                ((IDisposable)transport).Dispose();
            }
        }
        throw new ServiceException(ServiceResult.ResultError, "The probe didn't answer. Try again, or choose the board from the list.");
    }

    /// <summary>
    /// Writes one image from an embedded zip: the files under folder\ in it
    /// (bootloader.bin, partition-table.bin, firmware.bin) at the given offsets.
    /// The caller owns the session's status.
    /// </summary>
    async Task WriteImageAsync(string resource, string folder, FirmwareOffsets offsets, string what,
        IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
    {
        var dataPath = Parent.DataPath;
        var files = new[] { "partition-table.bin", "bootloader.bin", "firmware.bin" };
        try
        {
            progress?.Report(($"Extracting {what}...", 0));
            using (var stm = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
                ?? throw new InvalidProgramException($"{resource} not found in executable resources"))
            using (var archive = new ZipArchive(stm))
            {
                var entries = archive.Entries
                    .Where(e => e.FullName.StartsWith(folder + "\\") || e.FullName.StartsWith(folder + "/"))
                    .ToDictionary(e => e.Name);
                for (var i = 0; i < files.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!entries.TryGetValue(files[i], out var entry)) throw new InvalidProgramException($"Files missing from {resource}");
                    entry.ExtractToFile(Path.Combine(dataPath, files[i]), overwrite: true);
                    progress?.Report(($"Extracting {what}...", (i + 1) * 100 / files.Length));
                }
            }

            progress?.Report(("Running Esptool...", 0));
            var args = $"--baud 921600 --port {PortName} write_flash " +
                $"0x{offsets.Partitions:X} \"{Path.Combine(dataPath, files[0])}\" " +
                $"0x{offsets.Bootloader:X} \"{Path.Combine(dataPath, files[1])}\" " +
                $"0x{offsets.Firmware:X} \"{Path.Combine(dataPath, files[2])}\"";
            await RunEsptoolAsync(args, progress, cancellationToken);
        }
        finally
        {
            foreach (var file in files)
            {
                try { File.Delete(Path.Combine(dataPath, file)); } catch { }
            }
        }
    }

    public async Task ResetAsync(IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (IsBusyFlashing) throw new InvalidOperationException("The session is already flashing or resetting.");
        // A session whose ident failed had its port released; still reconnect it
        // afterwards, as the port would have been open before that change.
        var wasOpen = _transport.IsOpen || IdentFailed;
        if (wasOpen)
        {
            progress?.Report(("Closing...", -1));
            Disconnect();
        }
        progress?.Report(("Resetting...", -1));
        SetStatus(SessionStatus.Resetting);
        try
        {
            await RunEsptoolAsync($"--port {PortName} --no-stub flash_id", null, cancellationToken);
        }
        finally
        {
            SetStatus(SessionStatus.Closed);
        }
        if (wasOpen) Connect();
    }

    string? _chipTarget;

    /// <summary>
    /// The chip on this port as ESP-IDF names it ("esp32s3"), so only firmware built for
    /// it is offered. From the firmware's ident when it answered with a board we have
    /// firmware for (no reset needed); otherwise esptool asks the ROM bootloader, which
    /// resets the board. Remembered for the life of the session (the port going away
    /// ends it). Empty if it couldn't be told.
    /// </summary>
    /// <exception cref="ServiceException">ResultUnavailable while the port is busy (connecting, flashing).</exception>
    internal async Task<string> DetectTargetAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_chipTarget != null) return _chipTarget;
        if (HasCurrentIdent)
        {
            // Running Espmon firmware: its slug says what it was built for. Don't
            // interrupt it with esptool even if the slug is one we don't know.
            var target = FirmwareEntry.Find(Slug)?.Target ?? string.Empty;
            if (target.Length > 0) _chipTarget = target;
            return target;
        }
        // esptool needs the port to itself. Closed and RequiresFlash (nothing answered)
        // leave it free; anything else is mid-connect or mid-flash, so ask again later.
        if (Status is not (SessionStatus.Closed or SessionStatus.RequiresFlash))
        {
            throw new ServiceException(ServiceResult.ResultUnavailable, "The device is busy.");
        }
        if (_transport.IsOpen) _transport.Close();
        var previous = Status;
        SetStatus(SessionStatus.Resetting);
        try
        {
            return await ReadChipTargetAsync(cancellationToken);
        }
        finally
        {
            // Back to how it was: a board that didn't answer still needs flashing.
            SetStatus(previous);
        }
    }

    /// <summary>
    /// The chip as remembered, or as esptool reports it (which resets the board). The
    /// caller owns the port and the session's status. Empty if it couldn't be told.
    /// </summary>
    async Task<string> ReadChipTargetAsync(CancellationToken cancellationToken)
    {
        if (_chipTarget != null) return _chipTarget;
        try
        {
            // Any command reports the chip it connected to; read_mac is the one ReadMacAsync
            // already relies on, and unlike chip_id it works on every chip.
            var output = await RunEsptoolAsync($"--port {PortName} read_mac", null, cancellationToken);
            var target = ChipTarget.FromEsptoolOutput(output);
            if (target.Length > 0) _chipTarget = target;
            return target;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not detect the chip on {PortName}: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary>
    /// Asks the chip's ROM bootloader for its factory MAC (the same one the firmware
    /// reports in its ident), so a board that no longer answers can still be identified.
    /// Null if it couldn't be read.
    /// </summary>
    internal async Task<byte[]?> ReadMacAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (IsBusyFlashing) throw new InvalidOperationException("The session is already flashing or resetting.");
        if (_transport.IsOpen) Disconnect();
        var previous = Status;
        SetStatus(SessionStatus.Resetting);
        try
        {
            var output = await RunEsptoolAsync($"--port {PortName} read_mac", null, cancellationToken);
            // "MAC: 24:0a:c4:12:34:56" (some chips print a second "BASE MAC:" line; take the first)
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("MAC:", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line[4..].Trim().Split(':');
                if (parts.Length != 6) continue;
                var mac = new byte[6];
                var ok = true;
                for (var i = 0; i < 6 && ok; i++) ok = byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out mac[i]);
                if (ok) return mac;
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
        finally
        {
            SetStatus(previous == SessionStatus.Resetting ? SessionStatus.Closed : previous);
        }
    }

    static async Task<string> RunEsptoolAsync(string args, IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "esptool.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("esptool.exe was not found next to the service", exe);
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        proc.Start();
        var stderr = proc.StandardError.ReadToEndAsync(cancellationToken);
        var stdout = new System.Text.StringBuilder();
        // esptool reports progress as "Writing at 0x00010000... (12 %)"
        string? line;
        while ((line = await proc.StandardOutput.ReadLineAsync(cancellationToken)) != null)
        {
            stdout.AppendLine(line);
            if (progress == null || !line.EndsWith(" %)")) continue;
            var idx = line.IndexOf("... ", StringComparison.Ordinal);
            if (idx > -1 && int.TryParse(line.AsSpan(idx + 5, line.Length - idx - 8), out var pct))
            {
                progress.Report((line[..(idx + 3)], pct));
            }
        }
        await proc.WaitForExitAsync(cancellationToken);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"esptool failed ({proc.ExitCode}): {await stderr}{Environment.NewLine}{stdout}");
        }
        return stdout.ToString();
    }

    // ---- conversion to the device wire format ----------------------------

    static ResponseColor ToDevice(uint color) => new()
    {
        A = (byte)(color >> 24),
        R = (byte)(color >> 16),
        G = (byte)(color >> 8),
        B = (byte)color
    };

    static ResponseScreenEntry ToDevice(ScreenEntryFormat entry) => new()
    {
        Label = entry.Label,
        Color = ToDevice(entry.Color),
        Value1 = new ResponseScreenValueEntry { Color = ToDevice(entry.Value1.Color), Suffix = entry.Value1.Suffix },
        Value2 = new ResponseScreenValueEntry { Color = ToDevice(entry.Value2.Color), Suffix = entry.Value2.Suffix }
    };

    static ResponseScreen ToDevice(ScreenFormat format) => new()
    {
        Header = new ResponseScreenHeader { Index = (sbyte)format.Index, Flags = format.Flags },
        Top = ToDevice(format.Top),
        Bottom = ToDevice(format.Bottom)
    };

    static ResponseValueEntry ToDevice(ScreenValuePair pair) => new()
    {
        Value1 = new ResponseValue { Value = pair.Value1.Value, Scaled = pair.Value1.Scaled },
        Value2 = new ResponseValue { Value = pair.Value2.Value, Scaled = pair.Value2.Scaled }
    };

    static ResponseData ToDevice(ScreenData data) => new() { Top = ToDevice(data.Top), Bottom = ToDevice(data.Bottom) };

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try { _transport.Close(); } catch { }
        ((IDisposable)_transport).Dispose();
    }
}
