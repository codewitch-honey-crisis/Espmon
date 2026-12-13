using Espmon.Service;

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Espmon;

public abstract class ObservableEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    /// <summary>Everything may have changed.</summary>
    protected void NotifyAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

/// <summary>A screen in the Screens list.</summary>
public sealed partial class ScreenListEntry : ObservableEntry
{
    string _name;
    ulong _revision;
    string? _lockOwner;

    public ScreenListEntry(string name, ulong revision)
    {
        _name = name;
        _revision = revision;
    }

    public string Name { get => _name; internal set { _name = value; Notify(); } }
    public ulong Revision { get => _revision; internal set { _revision = value; Notify(); } }

    /// <summary>Who else is editing this screen, or null.</summary>
    public string? LockOwner { get => _lockOwner; internal set { _lockOwner = value; Notify(); Notify(nameof(IsLockedElsewhere)); } }
    public bool IsLockedElsewhere => _lockOwner != null;

    public override string ToString() => _name;
}

/// <summary>
/// An attached serial port and, once it has answered, its device. Also used for a
/// remembered device that isn't plugged in (<see cref="IsOffline"/>): that entry has
/// no port, only the device's name, so its screen list can still be edited.
/// </summary>
public sealed partial class SessionEntry : ObservableEntry, IComparable<SessionEntry>
{
    SessionInfo _info;

    public SessionEntry(SessionInfo info)
    {
        _info = info;
    }

    /// <summary>An entry for a remembered device with no port attached.</summary>
    public static SessionEntry ForOfflineDevice(string deviceName) => new(new SessionInfo
    {
        DeviceName = deviceName,
        Status = SessionStatus.Closed,
        ScreenIndex = -1,
        Upgrade = FirmwareUpgrade.NotRequired
    })
    { IsOffline = true };

    public SessionInfo Info => _info;

    /// <summary>A remembered device that isn't plugged in.</summary>
    public bool IsOffline { get; private init; }

    /// <summary>Renames an offline entry when its device is renamed.</summary>
    internal void RenameOffline(string deviceName)
    {
        if (!IsOffline) return;
        var info = _info;
        info.DeviceName = deviceName;
        Update(info);
    }

    internal void Update(SessionInfo info)
    {
        _info = info;
        NotifyAll();
    }

    public string SerialNumber => _info.SerialNumber;
    public string PortName => _info.PortName;
    public SessionStatus Status => _info.Status;
    public string DeviceName => _info.DeviceName;
    public bool HasDevice => _info.DeviceName.Length > 0;
    public string Name => HasDevice ? _info.DeviceName : _info.PortName;
    public int ScreenIndex => _info.ScreenIndex;
    public string ScreenName => _info.ScreenName;
    public string DisplayName => _info.DisplayName;
    public int HorizontalResolution => _info.HorizontalResolution;
    public int VerticalResolution => _info.VerticalResolution;
    public FirmwareUpgrade Upgrade => _info.Upgrade;
    /// <summary>The service is updating this board's firmware on its own ("Automatically upgrade device firmware").</summary>
    public bool AutoUpgrading => !IsOffline && _info.AutoUpgrading;
    /// <summary>Why the service gave up updating this board's firmware; empty if it didn't.</summary>
    public string AutoUpgradeError => IsOffline ? string.Empty : _info.AutoUpgradeError;

    public bool IsOpen => Status != SessionStatus.Closed;
    public bool IsClosed => Status == SessionStatus.Closed;
    public bool IsFlashing => Status is SessionStatus.Flashing or SessionStatus.Resetting;
    public bool IsReady => HasDevice && Status is SessionStatus.Busy or SessionStatus.ReadyForData or SessionStatus.NeedScreen;
    public bool CanFlash => !IsOffline && !AutoUpgrading && (!HasDevice || Upgrade != FirmwareUpgrade.NotRequired);

    /// <summary>The USB bridge chip (or native USB) behind the port, from its VID/PID.</summary>
    public UsbBridge Bridge => UsbBridges.Identify(_info.UsbVid, _info.UsbPid);
    /// <summary>Show the bridge only for a port no device has answered on yet.</summary>
    public bool ShowBridge => !IsOffline && !HasDevice && Bridge.IsKnown;
    public string BridgeToolTip => UsbBridges.ToolTip(_info.UsbVid, _info.UsbPid);

    public string ScreenMetrics
    {
        get
        {
            var mono = _info.IsMonochrome ? "(Monochrome) " : "";
            return $"{_info.HorizontalResolution}x{_info.VerticalResolution} {mono}at {(int)Math.Round(_info.Dpi)} DPI";
        }
    }

    public string Input => $"Input type is {_info.Input switch
    {
        DeviceInput.InputTouch => "Touch",
        DeviceInput.InputButton => "Button",
        _ => "None"
    }}";

    /// <summary>Attached ports first, then remembered devices that aren't plugged in, each by name.</summary>
    public int CompareTo(SessionEntry? other)
    {
        if (other == null) return 1;
        if (IsOffline != other.IsOffline) return IsOffline ? 1 : -1;
        return string.CompareOrdinal(Name, other.Name);
    }
}

/// <summary>A HWKit provider in the Providers list.</summary>
public sealed partial class ProviderEntry : ObservableEntry
{
    readonly ServiceStore _store;
    ProviderInfo _info;
    string[] _paths = [];

    public ProviderEntry(ServiceStore store, ProviderInfo info)
    {
        _store = store;
        _info = info;
    }

    public ProviderInfo Info => _info;
    public string Identifier => _info.Identifier;
    public string Name => _info.Name;
    public string Description => _info.Description;
    public string[] Paths => _paths;
    /// <summary>A plugin from the providers folder. Built-in providers can't be removed.</summary>
    public bool IsRemovable => _info.IsRemovable;

    public bool IsStarted
    {
        get => _info.IsStarted;
        set
        {
            if (value == _info.IsStarted) return;
            _ = _store.SetProviderStartedAsync(this, value);
        }
    }

    internal void Update(ProviderInfo info)
    {
        _info = info;
        NotifyAll();
        _ = RefreshPathsAsync();
    }

    public async Task RefreshPathsAsync()
    {
        try
        {
            _paths = IsStarted ? await _store.Client.GetProviderPathsAsync(Identifier) : [];
        }
        catch
        {
            _paths = [];
        }
        Notify(nameof(Paths));
    }
}
