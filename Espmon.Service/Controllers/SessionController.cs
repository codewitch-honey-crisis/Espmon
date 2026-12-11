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
    int _identRetries;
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
                    _dataReady = true;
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
        switch (Status)
        {
            case SessionStatus.Connecting:
                if (_transport.IsOpen && _startIdentTicks == 0)
                {
                    _startIdentTicks = Stopwatch.GetTimestamp();
                    _identRetries = 3;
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
        else if (Stopwatch.GetElapsedTime(_startIdentTicks).TotalSeconds > 3)
        {
            if (_identRetries > 0)
            {
                // Same cadence as before: after 3 seconds, retry on each tick.
                _identRetries--;
                TrySend(Command.CmdIdent, []);
            }
            else
            {
                // No (or incompatible) firmware answered. Leave it to the
                // application to offer a flash. Release the port so it isn't
                // held (or re-opened every second) for something that isn't ours,
                // and so other tools can use it.
                _needsFlash = true;
                IdentFailed = true;
                if (_transport.IsOpen) _transport.Close();
                SetStatus(SessionStatus.RequiresFlash);
            }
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
        var dataPath = Parent.DataPath;
        var files = new[] { "partition-table.bin", "bootloader.bin", "firmware.bin" };
        try
        {
            progress?.Report(("Extracting firmware...", 0));
            using (var stm = Assembly.GetExecutingAssembly().GetManifestResourceStream("Espmon.Service.Firmware.boards.zip")
                ?? throw new InvalidProgramException("boards not found in executable resources"))
            using (var archive = new ZipArchive(stm))
            {
                var entries = archive.Entries
                    .Where(e => e.FullName.StartsWith(firmware.Slug + "\\") || e.FullName.StartsWith(firmware.Slug + "/"))
                    .ToDictionary(e => e.Name);
                for (var i = 0; i < files.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!entries.TryGetValue(files[i], out var entry)) throw new InvalidProgramException("Files missing from boards");
                    entry.ExtractToFile(Path.Combine(dataPath, files[i]), overwrite: true);
                    progress?.Report(("Extracting firmware...", (i + 1) * 100 / files.Length));
                }
            }

            progress?.Report(("Running Esptool...", 0));
            var offsets = firmware.Offsets;
            var args = $"--baud 921600 --port {PortName} write_flash " +
                $"0x{offsets.Partitions:X} \"{Path.Combine(dataPath, files[0])}\" " +
                $"0x{offsets.Bootloader:X} \"{Path.Combine(dataPath, files[1])}\" " +
                $"0x{offsets.Firmware:X} \"{Path.Combine(dataPath, files[2])}\"";
            await RunEsptoolAsync(args, progress, cancellationToken);
            _needsFlash = false;
            VersionMajor = 0; // unknown until the next ident
            SetStatus(SessionStatus.Closed);
        }
        catch
        {
            SetStatus(SessionStatus.Closed);
            throw;
        }
        finally
        {
            foreach (var file in files)
            {
                try { File.Delete(Path.Combine(dataPath, file)); } catch { }
            }
        }
        if (wasOpen) Connect();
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

    static async Task RunEsptoolAsync(string args, IProgress<(string Action, int Progress)>? progress, CancellationToken cancellationToken)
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
