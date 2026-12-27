using Espmon.Service;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>
/// Everything the main window shows. All state comes from Espmon.Service
/// through <see cref="ServiceStore"/>; the only thing done locally is drawing
/// device screens. Use on the UI thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MainViewModel : INotifyPropertyChanged
{
    static readonly ObservableCollection<ScreenListEntry> NoScreens = [];
    static readonly ObservableCollection<SessionEntry> NoSessions = [];
    static readonly ObservableCollection<ProviderEntry> NoProviders = [];

    readonly ServiceConnection _connection = new();
    ServiceStore? _store;
    ScreenEditController? _screenEditor;
    DeviceEditController? _deviceEditor;
    ScreenListEntry? _selectedScreen;
    SessionEntry? _selectedSession;
    // The device the selection was on when its entry went away (unplugged, or
    // plugged in and moved from its offline entry to its port). The selection
    // follows it to its new entry, even if the list clears its own selection
    // when the old entry is removed.
    string? _followDevice;
    ProviderEntry? _selectedProvider;
    int _devicePanelIndex;
    // The user opened the flash panel on purpose (the Flash button in the device list),
    // so it stays up whatever the port's status. Without this the panel shown only
    // follows the status. Cleared when the selection changes, after a flash, and on connect.
    bool _flashPanelRequested;
    bool _flashInProgress;
    // The chip of the device on the flash panel, so only firmware built for it is offered.
    // _targetSerial is the port it was (or is being) asked for; null to ask again.
    string? _targetSerial;
    // null until known; empty when it couldn't be told (every board is offered then).
    string? _chipTarget;
    bool _detectingTarget;
    // The service was busy with the port; asked again when its status next changes.
    bool _waitingForTarget;
    // The flash panel is showing an update the service started on its own.
    bool _showingAutoUpgrade;
    FlashLog? _flashLog;
    string _screensMessage = string.Empty;
    string _devicesMessage = string.Empty;
    string _flashMessage = string.Empty;
    string _connectMessage = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The service went away. The window offers to start it again.</summary>
    public event EventHandler? ServiceLost;

    /// <summary>The selected device was sent a new layout (or cleared, when null) — draw it.</summary>
    public event Action<ScreenFormat?>? DeviceScreenChanged;
    /// <summary>The selected device was sent values — draw them.</summary>
    public event Action<ScreenData>? DeviceDataChanged;

    /// <summary>
    /// Asked when leaving a screen or device whose draft is invalid (so can't be saved).
    /// Return true to discard the changes, false to stay.
    /// </summary>
    public Func<string, Task<bool>>? ConfirmDiscard { get; set; }

    public MainViewModel()
    {
        _connection.Lost += (_, _) => OnServiceLost();
    }

    public ObservableCollection<string> Log { get; } = [];

    // ---- connection -------------------------------------------------------------

    public bool IsConnected => _store != null;

    // ---- access -------------------------------------------------------------------

    /// <summary>
    /// This Windows account may change things. When false it may only look at screens and
    /// devices and switch which screen a device shows; the rest of the UI is disabled.
    /// </summary>
    public bool IsEditor => _store?.Client.IsEditor ?? true;

    /// <summary>The "view only" banner across the top of the window.</summary>
    public Visibility ViewOnlyVisibility => _store != null && !IsEditor ? Visibility.Visible : Visibility.Collapsed;

    void NotifyAccess()
    {
        Notify(nameof(IsEditor));
        Notify(nameof(ViewOnlyVisibility));
        Notify(nameof(CanAddProvider));
        Notify(nameof(CanForgetBrowsers));
        Notify(nameof(IsDeviceScreenListReadOnly));
        Notify(nameof(DeviceScreenListReadOnlyMessage));
        Notify(nameof(ConnectVisibility));
        Notify(nameof(ManualFlashVisibility));
        EnsureChipTarget();
    }

    /// <summary>Connects to the service and loads everything. False if it isn't running.</summary>
    public async Task<bool> ConnectAsync()
    {
        if (!await _connection.TryConnectAsync()) return false;
        var store = _store = _connection.Store!;
        var client = store.Client;
        QuerySelector.Client = client;

        var previousScreen = _selectedScreen?.Name;
        var previousSession = _selectedSession is { IsOffline: false } ps ? ps.SerialNumber : null;
        var previousDevice = _selectedSession is { HasDevice: true } pd ? pd.DeviceName : null;

        _screenEditor = new ScreenEditController(store);
        _screenEditor.Deleted += (_, _) => { _selectedScreen = null; Notify(nameof(SelectedScreenEntry)); };
        _deviceEditor = new DeviceEditController(store);
        _deviceEditor.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(EditController.Session)) HookDeviceSession(); };
        client.SessionScreen += e => { if (IsSelectedSession(e.SerialNumber)) DeviceScreenChanged?.Invoke(e.Format); };
        client.SessionCleared += serial => { if (IsSelectedSession(serial)) DeviceScreenChanged?.Invoke(null); };
        client.SessionData += e => { if (IsSelectedSession(e.SerialNumber)) DeviceDataChanged?.Invoke(e.Data); };
        client.FlashProgress += e =>
        {
            if (!IsSelectedSession(e.SerialNumber)) return;
            if (_flashLog == null) SyncAutoUpgrade();
            _flashLog?.Report(e.Action, e.Progress);
        };
        client.SessionChanged += info => { if (IsSelectedSession(info.SerialNumber)) OnSelectedSessionChanged(); };
        store.Sessions.CollectionChanged += (_, _) =>
        {
            if (_selectedSession != null && !store.Sessions.Contains(_selectedSession))
            {
                // The selected entry went away: a port was unplugged, or a device that
                // wasn't plugged in now is. Stay on the same device if it's still listed.
                _followDevice = _selectedSession.HasDevice ? _selectedSession.DeviceName : null;
                SelectedSessionEntry = _followDevice != null ? store.FindDeviceEntry(_followDevice) : null;
            }
            else if (_selectedSession == null && _followDevice != null && store.FindDeviceEntry(_followDevice) is { } follow)
            {
                // Its new entry arrived after the old one went.
                SelectedSessionEntry = follow;
            }
        };

        _selectedScreen = null;
        _selectedSession = null;
        _selectedProvider = null;
        Notify(null); // everything

        // Put the user back where they were before the service went away.
        var screen = (previousScreen != null ? store.FindScreen(previousScreen) : null) ?? store.Screens.FirstOrDefault();
        if (screen != null) SelectedScreenEntry = screen;
        if (previousSession != null) SelectedSessionEntry = store.FindSession(previousSession);
        if (_selectedSession == null && previousDevice != null) SelectedSessionEntry = store.FindDeviceEntry(previousDevice);

        client.SettingsChanged += settings => { _settings = settings; NotifySettings(); };
        client.WebPairingChanged += SetPairing;
        client.AccessChanged += _ => { NotifyAccess(); ProgramsEntry.Sync(client.IsEditor); };
        ProgramsEntry.Sync(client.IsEditor);
        await Run(async () =>
        {
            _settings = await client.GetSettingsAsync();
            SetPairing(await client.GetWebPairingAsync());
            NotifySettings();
        }, message => SettingsMessage = message);
        return true;
    }

    void OnServiceLost()
    {
        _store = null;
        QuerySelector.Client = null;
        _screenEditor?.Session?.Reset();
        _deviceEditor?.Session?.Reset();
        _flashInProgress = false;
        _showingAutoUpgrade = false;
        _flashLog = null;
        Notify(nameof(IsConnected));
        Notify(nameof(WebNotListeningVisibility));
        ServiceLost?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Before the window closes: save what can be saved and let go of locks.</summary>
    public async Task<bool> FinishEditingAsync()
    {
        if (_screenEditor != null && !await _screenEditor.FinishAsync()) return false;
        if (_deviceEditor != null && !await _deviceEditor.FinishAsync()) return false;
        return true;
    }

    public async Task DiscardAllAsync()
    {
        if (_screenEditor != null) await _screenEditor.DiscardAsync();
        if (_deviceEditor != null) await _deviceEditor.DiscardAsync();
    }

    public Task ShutdownAsync()
    {
        StopUpdateChecks();
        return _connection.DisconnectAsync();
    }

    // ---- screens ----------------------------------------------------------------

    public ObservableCollection<ScreenListEntry> ScreenItems => _store?.Screens ?? NoScreens;
    public ScreenEditController? ScreenEditor => _screenEditor;

    public ScreenListEntry? SelectedScreenEntry
    {
        get => _selectedScreen;
        set
        {
            if (value == _selectedScreen) return;
            _ = SelectScreenAsync(value);
        }
    }

    async Task SelectScreenAsync(ScreenListEntry? entry)
    {
        if (_screenEditor == null) return;
        var previous = _selectedScreen;
        _selectedScreen = entry;
        Notify(nameof(SelectedScreenEntry));
        if (await _screenEditor.SelectAsync(entry?.Name)) return;

        // The current screen has an invalid edit, so it can't be saved.
        if (ConfirmDiscard != null && await ConfirmDiscard($"The screen \"{previous?.Name}\" has changes that can't be saved because something in it isn't valid. Discard them?"))
        {
            await _screenEditor.DiscardAsync();
            await _screenEditor.SelectAsync(entry?.Name);
            return;
        }
        _selectedScreen = previous;
        Notify(nameof(SelectedScreenEntry)); // put the list selection back
    }

    public string ScreensMessage { get => _screensMessage; private set { _screensMessage = value; Notify(); } }

    public async Task NewScreenAsync()
    {
        if (_store == null) return;
        await Run(async () =>
        {
            var info = await _store.Client.CreateScreenAsync(_store.UniqueScreenName());
            SelectedScreenEntry = _store.FindScreen(info.Name);
        }, m => ScreensMessage = m);
    }

    public async Task DeleteScreenAsync(ScreenListEntry entry)
    {
        if (_store == null) return;
        if (IsSelectedScreen(entry)) await _screenEditor!.FinishAsync();
        await Run(() => _store.Client.DeleteScreenAsync(entry.Name, 0), m => ScreensMessage = m);
    }

    public async Task RenameScreenAsync(ScreenListEntry entry, string newName)
    {
        if (_store == null || newName == entry.Name) return;
        await Run(() => _store.Client.RenameScreenAsync(entry.Name, newName, 0), m => ScreensMessage = m);
        Notify(nameof(ScreenItems)); // restores the shown name if the rename was refused
    }

    public bool IsScreenNameTaken(ScreenListEntry entry, string name)
        => ScreenItems.Any(s => s != entry && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public async Task ImportScreensAsync(string path)
    {
        if (_store == null) return;
        await Run(async () =>
        {
            using var reader = new StreamReader(path);
            var created = await ScreenTransfer.ImportAsync(_store.Client, reader, path);
            ScreensMessage = created.Count == 0 ? "No screens were imported." : string.Empty;
        }, m => ScreensMessage = m);
    }

    public async Task ExportScreenAsync(ScreenListEntry entry, string path)
    {
        if (_store == null) return;
        if (IsSelectedScreen(entry)) await _screenEditor!.FinishAsync();
        await Run(async () =>
        {
            using var writer = new StreamWriter(path, false, new System.Text.UTF8Encoding(false));
            await ScreenTransfer.ExportAsync(_store.Client, entry.Name, writer);
        }, m => ScreensMessage = m);
    }

    public async Task ExportAllScreensAsync(string path)
    {
        if (_store == null) return;
        await Run(async () =>
        {
            using var writer = new StreamWriter(path, false, new System.Text.UTF8Encoding(false));
            await ScreenTransfer.ExportAllAsync(_store.Client, writer);
        }, m => ScreensMessage = m);
    }

    bool IsSelectedScreen(ScreenListEntry entry) => _selectedScreen != null && _selectedScreen.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The Screens page was hidden or shown: only poll the preview while it's visible.</summary>
    public void SetScreensVisible(bool visible)
    {
        if (visible) _screenEditor?.ResumePreview();
        else _screenEditor?.PausePreview();
    }

    // ---- devices ----------------------------------------------------------------

    public ObservableCollection<SessionEntry> SessionEntries => _store?.Sessions ?? NoSessions;
    public DeviceEditController? DeviceEditor => _deviceEditor;
    /// <summary>
    /// The boards offered on the flash panel: those built for the selected device's chip,
    /// none while that is being found out, and every board if it couldn't be. "Autodetect"
    /// always comes first and is the default choice (in place of a "Choose..." prompt).
    /// </summary>
    public FirmwareItem[] FirmwareEntries
    {
        get
        {
            if (_detectingTarget || _waitingForTarget) return [];
            var boards = _store?.Firmware ?? [];
            if (!string.IsNullOrEmpty(_chipTarget))
            {
                boards = boards.Where(b => b.Target.Equals(_chipTarget, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            if (boards.Length == 0) return [];
            return [FirmwareItem.Autodetect, .. boards.Select(b => new FirmwareItem(b.DisplayName, b.Slug))];
        }
    }

    /// <summary>
    /// False when the chip is known and the service has no probe for it, so Autodetect
    /// would fail (the service says so before flashing anything). Null when the chip isn't known.
    /// </summary>
    bool? CanAutodetect
    {
        get
        {
            if (string.IsNullOrEmpty(_chipTarget)) return null;
            var firmware = _store?.Firmware ?? [];
            return firmware.Any(b => b.Autodetect && b.Target.Equals(_chipTarget, StringComparison.OrdinalIgnoreCase));
        }
    }

    int _selectedFirmwareIndex = -1;

    /// <summary>The flash panel's board list selection: "Autodetect" by default.</summary>
    public int SelectedFirmwareIndex
    {
        get => _selectedFirmwareIndex;
        set
        {
            if (_selectedFirmwareIndex == value) return;
            _selectedFirmwareIndex = value;
            Notify();
        }
    }

    /// <summary>Puts the board list back to its default choice (after a flash, say).</summary>
    public void ResetFirmwareChoice()
    {
        var entries = FirmwareEntries;
        // Set and announce even when unchanged: the list may have cleared its own
        // selection when its items were replaced.
        _selectedFirmwareIndex = entries.Length > 0 ? 0 : -1;
        Notify(nameof(SelectedFirmwareIndex));
    }

    /// <summary>The board list and Flash button can be used: the chip is known (or can't be) and there's firmware for it.</summary>
    public bool IsFirmwareChoiceEnabled => !_detectingTarget && !_waitingForTarget && FirmwareEntries.Length > 0;

    /// <summary>False while esptool may be talking to the board for <see cref="EnsureChipTarget"/>.</summary>
    public bool IsNotDetectingTarget => !_detectingTarget;

    /// <summary>What the flash panel's board list is showing, and why.</summary>
    public string FirmwareTargetMessage
    {
        get
        {
            if (_detectingTarget) return "Detecting the device's chip...";
            if (_waitingForTarget) return "Waiting for the device...";
            if (_chipTarget == null) return string.Empty;
            if (_chipTarget.Length == 0) return "Couldn't tell which chip this device has, so every board is listed. Autodetect will try again; if you pick a board, make sure it's the right one.";
            var chip = ChipDisplayName(_chipTarget);
            if (FirmwareEntries.Length == 0) return $"This device has an {chip}, and this version of Espmon has no firmware for that chip.";
            return CanAutodetect == false
                ? $"Showing firmware for {chip} boards. This version of Espmon can't autodetect {chip} boards, so pick yours from the list."
                : $"Showing firmware for {chip} boards. Autodetect flashes a small probe first to find out which board this is, then its firmware.";
        }
    }

    /// <summary>"esp32s3" -> "ESP32-S3", "esp32" -> "ESP32".</summary>
    static string ChipDisplayName(string target)
    {
        var upper = target.ToUpperInvariant();
        return upper.StartsWith("ESP32") && upper.Length > 5 ? $"ESP32-{upper[5..]}" : upper;
    }

    void NotifyFirmwareChoice()
    {
        Notify(nameof(FirmwareEntries));
        Notify(nameof(IsFirmwareChoiceEnabled));
        Notify(nameof(IsNotDetectingTarget));
        Notify(nameof(FirmwareTargetMessage));
        // After the list: replacing its items clears its selection.
        ResetFirmwareChoice();
    }

    /// <summary>
    /// Once the flash panel is showing for a device, asks the service which chip it has.
    /// When no Espmon firmware answers on the port, that runs esptool, which resets the
    /// board; that's fine here, as it's about to be flashed. Asked once per selection.
    /// </summary>
    void EnsureChipTarget()
    {
        var s = _selectedSession;
        if (s == null || s.IsOffline || s.AutoUpgrading || _store == null || !IsEditor || _flashInProgress || _devicePanelIndex != 2) return;
        if (s.SerialNumber.Equals(_targetSerial, StringComparison.OrdinalIgnoreCase)) return;
        _ = DetectChipTargetAsync(_store, s);
    }

    async Task DetectChipTargetAsync(ServiceStore store, SessionEntry session)
    {
        var serial = session.SerialNumber;
        _targetSerial = serial;
        _chipTarget = null;
        _detectingTarget = true;
        _waitingForTarget = false;
        NotifyFirmwareChoice();
        string? target;
        try
        {
            target = await store.Client.DetectTargetAsync(serial);
        }
        catch (EspmonServiceException ex) when (ex.Result == ServiceResult.ResultUnavailable)
        {
            target = null; // connecting or flashing: ask again when its status changes
        }
        catch (Exception)
        {
            target = string.Empty; // offer every board rather than none
        }
        // The selection moved on (or was reset) while we waited.
        if (_selectedSession != session || !serial.Equals(_targetSerial, StringComparison.OrdinalIgnoreCase)) return;
        _detectingTarget = false;
        if (target == null)
        {
            _waitingForTarget = true;
            _targetSerial = null;
        }
        else
        {
            _chipTarget = target;
        }
        NotifyFirmwareChoice();
    }

    public SessionEntry? SelectedSessionEntry
    {
        get => _selectedSession;
        set
        {
            // The list drops its selection when the selected entry is removed; if that
            // device has another entry now, stay on it.
            var redirected = false;
            if (value == null && _followDevice != null && _store?.FindDeviceEntry(_followDevice) is { } follow)
            {
                value = follow;
                redirected = true;
            }
            if (value == _selectedSession)
            {
                // Put the list's selection back (after it has finished changing it).
                if (redirected) Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() => Notify(nameof(SelectedSessionEntry)));
                return;
            }
            _ = SelectSessionAsync(value);
        }
    }

    async Task SelectSessionAsync(SessionEntry? entry)
    {
        var previous = _selectedSession;
        _selectedSession = entry;
        // Cleared now, before anything is awaited, so a ShowFlashPanel() made right after
        // selecting (the Flash button in a row that wasn't selected) still holds.
        _flashPanelRequested = false;
        // Choosing anything other than the followed device stops following it.
        if (entry != null && !(entry.HasDevice && entry.DeviceName.Equals(_followDevice, StringComparison.OrdinalIgnoreCase))) _followDevice = null;
        Notify(nameof(SelectedSessionEntry));
        if (_deviceEditor != null && !await _deviceEditor.SelectAsync(entry is { HasDevice: true } ? entry.DeviceName : null))
        {
            if (ConfirmDiscard != null && await ConfirmDiscard($"The screen list of \"{previous?.Name}\" has changes that couldn't be saved. Discard them?"))
            {
                await _deviceEditor.DiscardAsync();
                await _deviceEditor.SelectAsync(entry is { HasDevice: true } ? entry.DeviceName : null);
            }
            else
            {
                _selectedSession = previous;
                _flashPanelRequested = false;
                Notify(nameof(SelectedSessionEntry));
                return;
            }
        }
        ConnectMessage = string.Empty;
        FlashMessage = string.Empty;
        DevicesMessage = string.Empty;
        _targetSerial = null;
        _chipTarget = null;
        _detectingTarget = false;
        _waitingForTarget = false;
        NotifyFirmwareChoice();
        Log.Clear();
        if (_showingAutoUpgrade) _flashLog = null;
        _showingAutoUpgrade = false;
        SyncAutoUpgrade();
        UpdateDevicePanel(selectionChanged: true);
        NotifySessionProperties();
        await ShowCurrentDeviceScreenAsync();
    }

    bool IsSelectedSession(string serialNumber)
        => _selectedSession is { IsOffline: false } && _selectedSession.SerialNumber.Equals(serialNumber, StringComparison.OrdinalIgnoreCase);

    void OnSelectedSessionChanged()
    {
        var oldDevice = _deviceEditor?.Name;
        var device = _selectedSession is { HasDevice: true } s ? s.DeviceName : null;
        // The device answered (or was forgotten): show its screen list.
        if (_deviceEditor != null && !string.Equals(oldDevice, device, StringComparison.OrdinalIgnoreCase)) _ = _deviceEditor.SelectAsync(device);
        SyncAutoUpgrade();
        UpdateDevicePanel(selectionChanged: false);
        NotifySessionProperties();
    }

    /// <summary>Starts the live view with whatever the device is showing now; events take it from there.</summary>
    async Task ShowCurrentDeviceScreenAsync()
    {
        var session = _selectedSession;
        DeviceScreenChanged?.Invoke(null);
        if (_store == null || session == null || session.ScreenName.Length == 0 || !session.IsReady) return;
        try
        {
            var current = await _store.Client.EvaluateScreenAsync(session.ScreenName);
            if (session != _selectedSession) return;
            var format = current.Format;
            format.Index = session.ScreenIndex;
            DeviceScreenChanged?.Invoke(format);
            DeviceDataChanged?.Invoke(current.Data);
        }
        catch (Exception) { /* the first events will fill it in */ }
    }

    void NotifySessionProperties()
    {
        // The panels' visibility also depends on whether a port is selected, which
        // DevicePanelIndex doesn't track: going from no selection to a closed port
        // leaves the index at 0, so its setter never raised these and the panel
        // stayed hidden.
        Notify(nameof(DevicePanel1Visibility));
        Notify(nameof(DevicePanel2Visibility));
        Notify(nameof(DevicePanel3Visibility));
        Notify(nameof(SelectedSessionScreenMetrics));
        Notify(nameof(ConnectVisibility));
        Notify(nameof(FlashPanelTitle));
        Notify(nameof(ManualFlashVisibility));
        Notify(nameof(SessionScreenListVisibility));
        Notify(nameof(SelectedDeviceScreenIndex));
        Notify(nameof(DeviceScreenListReadOnlyMessage));
        Notify(nameof(SelectedSessionEntry));
    }

    /// <summary>
    /// Shows an automatic firmware update of the selected device (the service starts
    /// these itself when "Automatically upgrade device firmware" is on) on the flash
    /// panel, with its progress, the same way as a flash started from here.
    /// </summary>
    void SyncAutoUpgrade()
    {
        if (_flashInProgress) return; // a flash started from here owns the log
        var running = _selectedSession is { AutoUpgrading: true };
        if (running && !_showingAutoUpgrade)
        {
            _showingAutoUpgrade = true;
            Log.Clear();
            _flashLog = new FlashLog(Log);
            FlashMessage = string.Empty;
        }
        else if (!running && _showingAutoUpgrade)
        {
            _showingAutoUpgrade = false;
            _flashLog = null;
            Log.Clear();
            // As after a flash from here: leave the flash panel for whatever the device does next.
            _flashPanelRequested = false;
            DevicePanelIndex = 0;
        }
    }

    /// <summary>Picks the panel for the selected port: connect (0), live view (1) or flash (2).</summary>
    void UpdateDevicePanel(bool selectionChanged)
    {
        SetDevicePanel(selectionChanged);
        EnsureChipTarget();
    }

    void SetDevicePanel(bool selectionChanged)
    {
        if (_flashInProgress) return;
        var s = _selectedSession;
        if (s == null) { DevicePanelIndex = 0; return; }
        // Not plugged in: the live view panel, which shows its screen list.
        if (s.IsOffline) { DevicePanelIndex = 1; return; }
        if (s.AutoUpgrading) { DevicePanelIndex = 2; return; }
        switch (s.Status)
        {
            case SessionStatus.RequiresFlash:
            case SessionStatus.Flashing:
            case SessionStatus.Resetting:
                DevicePanelIndex = 2;
                break;
            case SessionStatus.Closed:
                // Stay on the flash panel if the user opened it on purpose.
                DevicePanelIndex = _flashPanelRequested ? 2 : 0;
                break;
            default:
                // Connecting, negotiating or running. This used to stay on the flash panel
                // whenever it was already showing, which also caught the panel shown for
                // RequiresFlash/Flashing/Resetting: once a board passed through one of those
                // (a slow first ident, a flash, Retry Connection) the panel never left until
                // the device was selected again. Only a deliberate request keeps it now.
                DevicePanelIndex = _flashPanelRequested ? 2 : 1;
                break;
        }
    }

    public int DevicePanelIndex
    {
        get => _devicePanelIndex;
        set
        {
            if (value == _devicePanelIndex) return;
            _devicePanelIndex = value;
            Notify(nameof(DevicePanel1Visibility));
            Notify(nameof(DevicePanel2Visibility));
            Notify(nameof(DevicePanel3Visibility));
            EnsureChipTarget();
        }
    }

    public Visibility DevicePanel1Visibility => _devicePanelIndex == 0 && _selectedSession != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DevicePanel2Visibility => _devicePanelIndex == 1 && _selectedSession != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DevicePanel3Visibility => _devicePanelIndex == 2 && _selectedSession != null ? Visibility.Visible : Visibility.Collapsed;
    public string FlashPanelTitle => _selectedSession is { AutoUpgrading: true } ? "Updating firmware automatically" : "Flash firmware to device";
    /// <summary>The board list and buttons on the flash panel; hidden while the service flashes on its own.</summary>
    public Visibility ManualFlashVisibility => _selectedSession is { AutoUpgrading: true } || !IsEditor ? Visibility.Collapsed : Visibility.Visible;
    // Opening a port and flashing are for editors; a viewer sees the device once someone else has connected it.
    public Visibility ConnectVisibility => _selectedSession is { IsClosed: true, IsOffline: false } && IsEditor ? Visibility.Visible : Visibility.Collapsed;
    // A device that isn't plugged in can still have its screen list edited.
    public Visibility SessionScreenListVisibility => _selectedSession is { IsReady: true } or { IsOffline: true } ? Visibility.Visible : Visibility.Collapsed;

    public string? SelectedSessionScreenMetrics
        => _selectedSession == null ? null : $"{_selectedSession.HorizontalResolution}x{_selectedSession.VerticalResolution} @ {Math.Round(_selectedSession.Info.Dpi)} dpi";

    /// <summary>The screen the selected device is showing; setting it switches the device.</summary>
    public int SelectedDeviceScreenIndex
    {
        get => _selectedSession?.ScreenIndex ?? -1;
        set
        {
            var s = _selectedSession;
            if (s == null || s.IsOffline || _store == null || value < 0 || value == s.ScreenIndex) return;
            _ = Run(() => _store.Client.SetSessionScreenAsync(s.SerialNumber, value), m => DevicesMessage = m);
        }
    }

    EditSession? _deviceSession;

    void HookDeviceSession()
    {
        if (_deviceSession != null) _deviceSession.PropertyChanged -= DeviceSession_PropertyChanged;
        _deviceSession = _deviceEditor?.Session;
        if (_deviceSession != null) _deviceSession.PropertyChanged += DeviceSession_PropertyChanged;
        DeviceSession_PropertyChanged(null, new PropertyChangedEventArgs(null));
    }

    void DeviceSession_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Notify(nameof(IsDeviceScreenListReadOnly));
        Notify(nameof(DeviceScreenListReadOnlyMessage));
        if (_deviceSession?.ValidationMessage is { } message) DevicesMessage = message;
    }

    /// <summary>
    /// Someone else is editing the selected device's screen list, or this account may only
    /// view. Either way the device's current screen can still be switched.
    /// </summary>
    public bool IsDeviceScreenListReadOnly => _deviceEditor?.Session?.IsLockedElsewhere == true || (_store != null && !IsEditor);

    public string DeviceScreenListReadOnlyMessage
        => _store != null && !IsEditor
            ? "You can switch which screen this device shows, but not change its list."
            : _deviceEditor?.Session is { IsLockedElsewhere: true } session
                ? $"This device is being edited in another Espmon window{(string.IsNullOrEmpty(session.LockOwner) ? "" : $" ({session.LockOwner})")}."
                : string.Empty;

    public string DevicesMessage { get => _devicesMessage; private set { _devicesMessage = value; Notify(); } }
    public string ConnectMessage { get => _connectMessage; private set { _connectMessage = value; Notify(); } }
    public string FlashMessage { get => _flashMessage; private set { _flashMessage = value; Notify(); } }

    public async Task ConnectSelectedAsync()
    {
        var s = _selectedSession;
        if (s == null || s.IsOffline || _store == null) return;
        ConnectMessage = string.Empty;
        _flashPanelRequested = false;
        try
        {
            await _store.Client.ConnectSessionAsync(s.SerialNumber);
            if (s != _selectedSession) return;
            // Follow the port from here: the live view while it connects, the flash
            // panel if nothing answers, and back to the live view once it does.
            UpdateDevicePanel(selectionChanged: false);
        }
        catch (Exception ex)
        {
            ConnectMessage = $"Could not connect. {ex.Message}";
        }
    }

    public void ShowFlashPanel()
    {
        if (_selectedSession is not { IsOffline: false }) return;
        _flashPanelRequested = true;
        DevicePanelIndex = 2;
    }

    /// <summary>Flashes the selected port, retrying twice as the old app did (esptool can be flaky).</summary>
    public async Task FlashSelectedAsync(FirmwareItem board)
    {
        var s = _selectedSession;
        if (s == null || s.IsOffline || _store == null || _flashInProgress) return;
        _flashInProgress = true;
        FlashMessage = string.Empty;
        DevicePanelIndex = 2;
        Log.Clear();
        _flashLog = new FlashLog(Log);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (board.IsAutodetect) await _store.Client.AutoFlashAsync(s.SerialNumber);
                    else await _store.Client.FlashAsync(s.SerialNumber, board.Slug);
                    break;
                }
                catch (Exception ex) when (attempt < 3 && ex is not EspmonServiceException { Result: ServiceResult.ResultNotFound })
                {
                    Log.Add($"Retrying ({ex.Message})");
                }
            }
            Log.Clear();
            _flashInProgress = false;
            // Done: show whatever the device does next (it reconnects if its port was open).
            _flashPanelRequested = false;
            UpdateDevicePanel(selectionChanged: false);
        }
        catch (Exception ex)
        {
            Log.Clear();
            FlashMessage = $"Could not flash device. {ex.Message}";
            // Keep the flash panel (and the message on it) up to try again.
            _flashPanelRequested = true;
        }
        finally
        {
            _flashInProgress = false;
            _flashLog = null;
        }
    }

    /// <summary>Resets the board with esptool and connects again.</summary>
    public async Task ResetSelectedAsync()
    {
        var s = _selectedSession;
        if (s == null || s.IsOffline || _store == null || _flashInProgress) return;
        _flashInProgress = true;
        FlashMessage = string.Empty;
        // Reconnecting: leave the flash panel once the device answers.
        _flashPanelRequested = false;
        Log.Clear();
        _flashLog = new FlashLog(Log);
        try
        {
            await _store.Client.ResetAsync(s.SerialNumber);
            Log.Clear();
            await _store.Client.ConnectSessionAsync(s.SerialNumber);
        }
        catch (Exception ex)
        {
            FlashMessage = ex.Message;
            // Keep the flash panel (and the message on it) up.
            _flashPanelRequested = true;
        }
        finally
        {
            _flashInProgress = false;
            _flashLog = null;
            UpdateDevicePanel(selectionChanged: false);
        }
    }

    public async Task RenameDeviceAsync(SessionEntry entry, string newName)
    {
        if (_store == null || !entry.HasDevice || newName == entry.DeviceName) return;
        await Run(() => _store.Client.RenameDeviceAsync(entry.DeviceName, newName, 0), m => DevicesMessage = m);
        Notify(nameof(SessionEntries)); // restores the shown name if the rename was refused
    }

    public bool IsDeviceNameTaken(SessionEntry entry, string name)
        => SessionEntries.Any(s => s != entry && s.HasDevice && s.DeviceName.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Forgets the device. If it's plugged in, its port stays listed and can be connected
    /// again; if it isn't, it leaves the list.
    /// </summary>
    public async Task DeleteDeviceAsync(SessionEntry entry)
    {
        if (_store == null || !entry.HasDevice) return;
        if (entry == _selectedSession && _deviceEditor != null) await _deviceEditor.FinishAsync();
        await Run(async () =>
        {
            await _store.Client.DeleteDeviceAsync(entry.DeviceName, 0);
            await _store.Client.RefreshSessionsAsync();
        }, m => DevicesMessage = m);
    }

    /// <summary>The Devices page was opened: pick up newly plugged-in ports right away.</summary>
    public async Task RefreshDevicesAsync()
    {
        if (_store == null) return;
        await Run(() => _store.Client.RefreshSessionsAsync(), m => DevicesMessage = m);
    }

    // ---- providers --------------------------------------------------------------

    public ObservableCollection<ProviderEntry> ProviderEntries => _store?.Providers ?? NoProviders;

    public ProviderEntry? SelectedProviderEntry
    {
        get => _selectedProvider;
        set
        {
            if (value == _selectedProvider) return;
            _selectedProvider = value;
            Notify();
            Notify(nameof(ProviderPanelVisibility));
            _ = value?.RefreshPathsAsync();
        }
    }

    public Visibility ProviderPanelVisibility => _selectedProvider != null ? Visibility.Visible : Visibility.Collapsed;

    string _providersMessage = string.Empty;
    bool _addingProvider;

    public string ProvidersMessage { get => _providersMessage; private set { _providersMessage = value; Notify(); } }

    /// <summary>False while a provider is being added (the UAC prompt may be up).</summary>
    public bool CanAddProvider => _store != null && !_addingProvider && IsEditor;

    /// <summary>
    /// Adds a provider plugin through Espmon.Elevation, which asks for administrator
    /// permission. The new provider arrives as a ProviderChanged event and is selected.
    /// </summary>
    public async Task AddProviderAsync(string dllPath)
    {
        if (_store == null || _addingProvider) return;
        _addingProvider = true;
        Notify(nameof(CanAddProvider));
        var before = _store.Providers.Select(p => p.Identifier).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            ProvidersMessage = string.Empty;
            await Elevator.AddProviderAsync(dllPath);
            // The event may land just after the answer; give it a moment, then select the newcomer.
            for (var i = 0; i < 20 && _store.Providers.All(p => before.Contains(p.Identifier)); i++) await Task.Delay(50);
            var added = _store.Providers.FirstOrDefault(p => !before.Contains(p.Identifier));
            if (added != null) SelectedProviderEntry = added;
        }
        catch (OperationCanceledException)
        {
            // The user said no to the UAC prompt.
        }
        catch (Exception ex)
        {
            ProvidersMessage = $"Could not add the provider. {ex.Message}";
        }
        finally
        {
            _addingProvider = false;
            Notify(nameof(CanAddProvider));
        }
    }

    /// <summary>Removes a plugin provider. Built-in providers have no trash icon, and the service refuses them.</summary>
    public async Task RemoveProviderAsync(ProviderEntry entry)
    {
        if (_store == null || !entry.IsRemovable) return;
        if (entry == _selectedProvider) SelectedProviderEntry = null;
        await Run(() => _store.Client.RemoveProviderAsync(entry.Identifier, 0), m => ProvidersMessage = m);
    }

    // ---- settings -----------------------------------------------------------------
    // Kept by the service; these mirror it and change it.

    Settings _settings = new() { DevicesEnabled = true, WebEnabled = true };
    WebPairing _pairing;
    ImageSource? _pairQrImage;
    string _settingsMessage = string.Empty;

    public bool DevicesEnabled
    {
        get => _settings.DevicesEnabled;
        set
        {
            if (value == _settings.DevicesEnabled) return;
            var wanted = _settings;
            wanted.DevicesEnabled = value;
            _ = ApplySettingsAsync(wanted);
        }
    }

    public bool WebEnabled
    {
        get => _settings.WebEnabled;
        set
        {
            if (value == _settings.WebEnabled) return;
            var wanted = _settings;
            wanted.WebEnabled = value;
            _ = ApplySettingsAsync(wanted);
        }
    }

    public bool AutoUpgradeFirmware
    {
        get => _settings.AutoUpgradeFirmware;
        set
        {
            if (value == _settings.AutoUpgradeFirmware) return;
            var wanted = _settings;
            wanted.AutoUpgradeFirmware = value;
            _ = ApplySettingsAsync(wanted);
        }
    }

    public string SettingsMessage
    {
        get => _settingsMessage;
        private set { if (value == _settingsMessage) return; _settingsMessage = value; Notify(); }
    }

    /// <summary>Where the browser UI is, e.g. http://heavy.local/espmon/. Empty when it isn't running.</summary>
    public string WebUrl => _pairing.Url;
    public Uri? WebUri => Uri.TryCreate(_pairing.Url, UriKind.Absolute, out var uri) ? uri : null;
    /// <summary>The QR code's address (by IP), to type where the PC's name can't be looked up.</summary>
    public string WebIpUrl => _pairing.PairUrl is { Length: > 0 } link && link.LastIndexOf("pair?code=", StringComparison.Ordinal) is > 0 and var end ? link[..end] : string.Empty;
    public string PairingCode => _pairing.Code;
    /// <summary>A QR code of the pairing link: scanning it opens the browser UI already paired.</summary>
    public ImageSource? PairQrImage => _pairQrImage;
    public string PairedCountText => _pairing.PairedCount switch
    {
        0 => "No browsers are paired.",
        1 => "1 browser is paired.",
        var n => $"{n} browsers are paired."
    };
    public bool CanForgetBrowsers => _pairing.PairedCount > 0 && IsEditor;

    /// <summary>"Espmon 5.5.1": EspmonVersion from Directory.Build.props, which every project
    /// gets as its InformationalVersion.</summary>
    public static string VersionText { get; } = "Espmon " + (System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(MainViewModel).Assembly)?.InformationalVersion ?? "(unknown version)");
    public Visibility WebDetailsVisibility => _settings.WebEnabled && !string.IsNullOrEmpty(_pairing.Url) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WebNotListeningVisibility => _settings.WebEnabled && string.IsNullOrEmpty(_pairing.Url) && IsConnected ? Visibility.Visible : Visibility.Collapsed;

    async Task ApplySettingsAsync(Settings wanted)
    {
        var previous = _settings;
        _settings = wanted; // show the change right away
        NotifySettings();
        var store = _store;
        if (store == null)
        {
            _settings = previous;
            NotifySettings();
            return;
        }
        await Run(async () => _settings = await store.Client.SetSettingsAsync(wanted), message =>
        {
            if (message.Length != 0) _settings = previous;
            SettingsMessage = message;
        });
        NotifySettings();
    }

    /// <summary>Unpairs every browser (the window asks first).</summary>
    public async Task ForgetBrowsersAsync()
    {
        var store = _store;
        if (store == null) return;
        await Run(async () => SetPairing(await store.Client.ForgetBrowsersAsync()), message => SettingsMessage = message);
    }

    void SetPairing(WebPairing pairing)
    {
        var redraw = pairing.PairUrl != _pairing.PairUrl || _pairQrImage == null;
        _pairing = pairing;
        if (redraw) _pairQrImage = MakeQrImage(pairing.PairUrl);
        NotifySettings();
    }

    void NotifySettings()
    {
        Notify(nameof(DevicesEnabled));
        Notify(nameof(WebEnabled));
        Notify(nameof(AutoUpgradeFirmware));
        Notify(nameof(WebUrl));
        Notify(nameof(WebUri));
        Notify(nameof(WebIpUrl));
        Notify(nameof(PairingCode));
        Notify(nameof(PairQrImage));
        Notify(nameof(PairedCountText));
        Notify(nameof(CanForgetBrowsers));
        Notify(nameof(WebDetailsVisibility));
        Notify(nameof(WebNotListeningVisibility));
    }

    static ImageSource? MakeQrImage(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var modules = QrCode.Encode(text);
        const int scale = 8, quiet = 4; // the standard asks for 4 light modules around it
        int count = modules.GetLength(0);
        int size = (count + quiet * 2) * scale;
        var pixels = new byte[size * size * 4]; // BGRA
        for (int y = 0; y < size; y++)
        {
            int my = y / scale - quiet;
            for (int x = 0; x < size; x++)
            {
                int mx = x / scale - quiet;
                bool dark = my >= 0 && my < count && mx >= 0 && mx < count && modules[my, mx];
                byte value = dark ? (byte)0 : (byte)255;
                int i = (y * size + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
                pixels[i + 3] = 255;
            }
        }
        var bitmap = new WriteableBitmap(size, size);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(pixels, 0, pixels.Length);
        }
        bitmap.Invalidate();
        return bitmap;
    }

    // ---- updates ------------------------------------------------------------------
    // Checked against the GitHub releases, which the app reaches directly (not through
    // the service). Installing runs the downloaded Installer.exe through Espmon.Elevation.

    readonly UpdateChecker _updates = new();
    CancellationTokenSource? _updateChecks;
    AvailableUpdate? _update;
    bool _updating;
    bool _downloading;
    string _updateStatus = string.Empty;
    string _updateMessage = string.Empty;

    /// <summary>Checks now (after a short delay, so startup isn't slowed) and then every 12 hours.</summary>
    public void StartUpdateChecks()
    {
        if (_updateChecks != null) return;
        _updateChecks = new CancellationTokenSource();
        _ = CheckForUpdatesAsync(_updateChecks.Token);
    }

    public void StopUpdateChecks()
    {
        _updateChecks?.Cancel();
        _updateChecks = null;
    }

    async Task CheckForUpdatesAsync(CancellationToken cancel)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancel);
            while (true)
            {
                try
                {
                    var update = await _updates.CheckAsync(cancel);
                    if (!_updating && update != _update)
                    {
                        _update = update;
                        NotifyUpdate();
                    }
                }
                catch (Exception) when (!cancel.IsCancellationRequested)
                {
                    // Offline, GitHub unreachable or rate limited: nothing to tell the user, try again later.
                }
                await Task.Delay(UpdateChecker.CheckInterval, cancel);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>A later release is on GitHub. Drives the update button and the dot on Settings.</summary>
    public bool IsUpdateAvailable => _update != null;
    public Visibility UpdateVisibility => _update != null ? Visibility.Visible : Visibility.Collapsed;
    public bool CanInstallUpdate => _update != null && !_updating;
    public string UpdateButtonText => _updateStatus.Length != 0 ? _updateStatus : $"Update to version {_update?.Version}";
    public Visibility UpdateProgressVisibility => _updating ? Visibility.Visible : Visibility.Collapsed;

    public string UpdateMessage
    {
        get => _updateMessage;
        private set { if (value == _updateMessage) return; _updateMessage = value; Notify(); }
    }

    void SetUpdateStatus(string status)
    {
        _updateStatus = status;
        Notify(nameof(UpdateButtonText));
    }

    /// <summary>
    /// Downloads the update's installer and runs it elevated. True once the installer is
    /// running: the window should close then, so the installer can replace Espmon's files.
    /// False if it failed (<see cref="UpdateMessage"/> says why) or the UAC prompt was declined.
    /// </summary>
    public async Task<bool> InstallUpdateAsync()
    {
        var update = _update;
        if (update == null || _updating) return false;
        _updating = true;
        UpdateMessage = string.Empty;
        NotifyUpdate();
        var started = false;
        try
        {
            _downloading = true;
            SetUpdateStatus("Downloading\u2026");
            var progress = new Progress<double>(p => { if (_downloading) SetUpdateStatus($"Downloading\u2026 {p * 100:0}%"); });
            var (path, sha256) = await _updates.DownloadAsync(update, progress);
            _downloading = false;
            SetUpdateStatus("Waiting for permission\u2026");
            await Elevator.RunInstallerAsync(path, sha256);
            SetUpdateStatus("Closing for the installer\u2026");
            started = true;
            return true;
        }
        catch (OperationCanceledException ex) when (ex is not TaskCanceledException)
        {
            // The user said no to the UAC prompt; the button stays for next time.
            // (TaskCanceledException is an HTTP timeout, reported below.)
            return false;
        }
        catch (Exception ex)
        {
            UpdateMessage = $"Could not update. {ex.Message}";
            return false;
        }
        finally
        {
            _downloading = false;
            // Once the installer is running the button stays disabled, showing that we're closing.
            _updating = started;
            if (!started) _updateStatus = string.Empty;
            NotifyUpdate();
        }
    }

    void NotifyUpdate()
    {
        Notify(nameof(IsUpdateAvailable));
        Notify(nameof(UpdateVisibility));
        Notify(nameof(CanInstallUpdate));
        Notify(nameof(UpdateButtonText));
        Notify(nameof(UpdateProgressVisibility));
    }

    // ---- helpers ------------------------------------------------------------------

    /// <summary>Runs a service call and reports a failure as a message (a lost connection is handled elsewhere).</summary>
    static async Task Run(Func<Task> action, Action<string> report)
    {
        try
        {
            await action();
            report(string.Empty);
        }
        catch (EspmonServiceException ex)
        {
            report(ex.Message);
        }
        catch (IOException)
        {
            // The connection went away; ServiceLost takes it from here.
        }
        catch (Exception ex)
        {
            report(ex.Message);
        }
    }

    void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A board firmware can be flashed for (a class, so it binds cleanly in a ComboBox).</summary>
/// <param name="IsAutodetect">The "Autodetect" entry: probe the device for its board, then flash that.</param>
public sealed record FirmwareItem(string DisplayName, string Slug, bool IsAutodetect = false)
{
    public static readonly FirmwareItem Autodetect = new("Autodetect", string.Empty, true);
}
