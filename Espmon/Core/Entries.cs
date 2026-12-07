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

/// <summary>An attached serial port and, once it has answered, its device.</summary>
public sealed partial class SessionEntry : ObservableEntry, IComparable<SessionEntry>
{
    SessionInfo _info;

    public SessionEntry(SessionInfo info)
    {
        _info = info;
    }

    public SessionInfo Info => _info;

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

    public bool IsOpen => Status != SessionStatus.Closed;
    public bool IsClosed => Status == SessionStatus.Closed;
    public bool IsFlashing => Status is SessionStatus.Flashing or SessionStatus.Resetting;
    public bool IsReady => HasDevice && Status is SessionStatus.Busy or SessionStatus.ReadyForData or SessionStatus.NeedScreen;
    public bool CanFlash => !HasDevice || Upgrade != FirmwareUpgrade.NotRequired;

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

    public int CompareTo(SessionEntry? other) => other == null ? 1 : string.CompareOrdinal(Name, other.Name);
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
