using Espmon.Service;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>
/// The application's mirror of the service: screens, devices, sessions,
/// providers, firmware and edit locks, loaded once and then kept current from
/// service events. UI-independent; use it on the UI thread.
/// </summary>
public sealed class ServiceStore
{
    readonly Dictionary<string, DeviceInfo> _devices = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(LockKind, string), LockInfo> _locks = new(LockKeyComparer.Instance);

    public ServiceStore(EspmonServiceClient client)
    {
        Client = client;
        client.ScreenChanged += OnScreenChanged;
        client.ScreenRemoved += OnScreenRemoved;
        client.DeviceChanged += OnDeviceChanged;
        client.DeviceRemoved += OnDeviceRemoved;
        client.SessionChanged += OnSessionChanged;
        client.SessionRemoved += OnSessionRemoved;
        client.ProviderChanged += OnProviderChanged;
        client.ProviderRemoved += OnProviderRemoved;
        client.LockChanged += OnLockChanged;
    }

    public EspmonServiceClient Client { get; }

    public ObservableCollection<ScreenListEntry> Screens { get; } = [];
    /// <summary>
    /// Attached ports, followed by remembered devices that aren't plugged in
    /// (<see cref="SessionEntry.IsOffline"/>), which <see cref="SyncOfflineDevices"/> keeps current.
    /// </summary>
    public ObservableCollection<SessionEntry> Sessions { get; } = [];
    public ObservableCollection<ProviderEntry> Providers { get; } = [];
    public FirmwareBoard[] Firmware { get; private set; } = [];

    /// <summary>A screen definition changed (old name or null if new, new info).</summary>
    public event Action<string?, ScreenInfo>? ScreenUpdated;
    public event Action<string>? ScreenDeleted;
    /// <summary>A device definition changed (old name or null if new, new info).</summary>
    public event Action<string?, DeviceInfo>? DeviceUpdated;
    public event Action<string>? DeviceDeleted;
    public event Action<LockInfo>? LockUpdated;

    public async Task LoadAsync()
    {
        await Client.SubscribeAsync(ServiceEvents.EventsAll);

        var locks = await Client.GetLocksAsync();
        _locks.Clear();
        foreach (var l in locks) _locks[(l.Kind, l.Name)] = l;

        Screens.Clear();
        foreach (var s in await Client.GetScreensAsync())
        {
            Screens.Add(new ScreenListEntry(s.Name, s.Revision) { LockOwner = OwnerOf(LockKind.LockScreen, s.Name) });
        }

        _devices.Clear();
        foreach (var d in await Client.GetDevicesAsync())
        {
            try { _devices[d.Name] = await Client.GetDeviceAsync(d.Name); }
            catch (EspmonServiceException) { /* deleted meanwhile */ }
        }

        Sessions.Clear();
        var sessions = (await Client.GetSessionsAsync()).Select(i => new SessionEntry(i)).ToList();
        var online = OnlineDeviceNames(sessions);
        sessions.AddRange(_devices.Keys.Where(n => !online.Contains(n)).Select(SessionEntry.ForOfflineDevice));
        foreach (var s in sessions.OrderBy(e => e))
        {
            Sessions.Add(s);
        }

        Providers.Clear();
        foreach (var p in await Client.GetProvidersAsync())
        {
            var entry = new ProviderEntry(this, p);
            Providers.Add(entry);
            _ = entry.RefreshPathsAsync();
        }

        Firmware = await Client.GetFirmwareAsync();
    }

    // ---- lookups --------------------------------------------------------------

    public ScreenListEntry? FindScreen(string name) => Screens.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public SessionEntry? FindSession(string serialNumber) => Sessions.FirstOrDefault(s => !s.IsOffline && s.SerialNumber.Equals(serialNumber, StringComparison.OrdinalIgnoreCase));

    /// <summary>The entry showing a device: its port if it's plugged in, otherwise its offline entry.</summary>
    public SessionEntry? FindDeviceEntry(string deviceName)
        => Sessions.FirstOrDefault(s => !s.IsOffline && s.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
           ?? Sessions.FirstOrDefault(s => s.IsOffline && s.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase));

    public DeviceInfo? FindDevice(string name) => _devices.TryGetValue(name, out var d) ? d : null;

    public LockInfo? FindLock(LockKind kind, string name) => _locks.TryGetValue((kind, name), out var l) ? l : null;

    /// <summary>The holder's name if someone other than this app has the lock.</summary>
    public string? OwnerOf(LockKind kind, string name)
    {
        var l = FindLock(kind, name);
        return l is { IsLocked: true } info && info.OwnerID != Client.ClientId ? info.OwnerName : null;
    }

    /// <summary>A name like "Screen", "Screen 2", ... that no screen uses yet.</summary>
    public string UniqueScreenName(string baseName = "Screen")
    {
        var name = baseName;
        for (var i = 2; FindScreen(name) != null; i++) name = $"{baseName} {i}";
        return name;
    }

    public async Task SetProviderStartedAsync(ProviderEntry entry, bool isStarted)
    {
        try
        {
            entry.Update(await Client.SetProviderStartedAsync(entry.Identifier, isStarted, entry.Info.Revision));
        }
        catch (EspmonConflictException ex) when (ex.Current is ProviderResponse current)
        {
            entry.Update(current.Provider);
        }
        catch (Exception)
        {
            entry.Update(entry.Info); // put the checkbox back
        }
    }

    // ---- events ---------------------------------------------------------------

    void OnScreenChanged(ScreenChangedEvent e)
    {
        var info = e.Screen;
        var entry = e.OldName.Length > 0 ? FindScreen(e.OldName) : null;
        entry ??= FindScreen(info.Name);
        if (entry == null)
        {
            Screens.Add(new ScreenListEntry(info.Name, info.Revision) { LockOwner = OwnerOf(LockKind.LockScreen, info.Name) });
        }
        else
        {
            entry.Name = info.Name;
            entry.Revision = info.Revision;
        }
        ScreenUpdated?.Invoke(e.OldName.Length > 0 ? e.OldName : null, info);
    }

    void OnScreenRemoved(string name)
    {
        var entry = FindScreen(name);
        if (entry != null) Screens.Remove(entry);
        ScreenDeleted?.Invoke(name);
    }

    void OnDeviceChanged(DeviceChangedEvent e)
    {
        if (e.OldName.Length > 0)
        {
            // Removing first also picks up a change of case only (the dictionary would keep the old key).
            _devices.Remove(e.OldName);
            // Rename in place, so a selected offline device stays selected.
            Sessions.FirstOrDefault(s => s.IsOffline && s.DeviceName.Equals(e.OldName, StringComparison.OrdinalIgnoreCase))?.RenameOffline(e.Device.Name);
        }
        _devices[e.Device.Name] = e.Device;
        SyncOfflineDevices();
        DeviceUpdated?.Invoke(e.OldName.Length > 0 ? e.OldName : null, e.Device);
    }

    void OnDeviceRemoved(string name)
    {
        _devices.Remove(name);
        SyncOfflineDevices();
        DeviceDeleted?.Invoke(name);
    }

    void OnSessionChanged(SessionInfo info)
    {
        var entry = FindSession(info.SerialNumber);
        if (entry == null) InsertOnline(new SessionEntry(info));
        else entry.Update(info);
        SyncOfflineDevices();
    }

    void OnSessionRemoved(string serialNumber)
    {
        var entry = FindSession(serialNumber);
        if (entry != null) Sessions.Remove(entry);
        SyncOfflineDevices();
    }

    // ---- remembered devices that aren't plugged in --------------------------------

    static HashSet<string> OnlineDeviceNames(IEnumerable<SessionEntry> entries)
        => entries.Where(s => !s.IsOffline && s.HasDevice).Select(s => s.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps exactly one offline entry for each remembered device no port is showing:
    /// adds one when a device is unplugged or created, and removes it once the device
    /// answers on a port (that port's entry then shows it) or is forgotten.
    /// </summary>
    void SyncOfflineDevices()
    {
        var online = OnlineDeviceNames(Sessions);
        for (var i = Sessions.Count - 1; i >= 0; --i)
        {
            var s = Sessions[i];
            if (s.IsOffline && (online.Contains(s.DeviceName) || !_devices.ContainsKey(s.DeviceName))) Sessions.RemoveAt(i);
        }
        var shown = Sessions.Where(s => s.IsOffline).Select(s => s.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in _devices.Keys.Where(n => !online.Contains(n) && !shown.Contains(n)).Order(StringComparer.OrdinalIgnoreCase))
        {
            var entry = SessionEntry.ForOfflineDevice(name);
            var index = Sessions.Count;
            while (index > 0 && Sessions[index - 1].IsOffline && Sessions[index - 1].CompareTo(entry) > 0) --index;
            Sessions.Insert(index, entry);
        }
    }

    /// <summary>New ports go above the offline devices.</summary>
    void InsertOnline(SessionEntry entry)
    {
        var index = 0;
        while (index < Sessions.Count && !Sessions[index].IsOffline) ++index;
        Sessions.Insert(index, entry);
    }

    public ProviderEntry? FindProvider(string identifier)
        => Providers.FirstOrDefault(p => p.Identifier.Equals(identifier, StringComparison.OrdinalIgnoreCase));

    void OnProviderChanged(ProviderInfo info)
    {
        var entry = FindProvider(info.Identifier);
        if (entry != null)
        {
            entry.Update(info);
            return;
        }
        // A provider was added (a plugin, from any Espmon window).
        entry = new ProviderEntry(this, info);
        Providers.Add(entry);
        _ = entry.RefreshPathsAsync();
    }

    void OnProviderRemoved(string identifier)
    {
        var entry = FindProvider(identifier);
        if (entry != null) Providers.Remove(entry);
    }

    void OnLockChanged(LockInfo info)
    {
        if (info.IsLocked) _locks[(info.Kind, info.Name)] = info;
        else _locks.Remove((info.Kind, info.Name));
        if (info.Kind == LockKind.LockScreen)
        {
            var entry = FindScreen(info.Name);
            if (entry != null) entry.LockOwner = OwnerOf(LockKind.LockScreen, info.Name);
        }
        LockUpdated?.Invoke(info);
    }

    sealed class LockKeyComparer : IEqualityComparer<(LockKind, string)>
    {
        public static readonly LockKeyComparer Instance = new();
        public bool Equals((LockKind, string) x, (LockKind, string) y) => x.Item1 == y.Item1 && string.Equals(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((LockKind, string) k) => HashCode.Combine(k.Item1, StringComparer.OrdinalIgnoreCase.GetHashCode(k.Item2));
    }
}
