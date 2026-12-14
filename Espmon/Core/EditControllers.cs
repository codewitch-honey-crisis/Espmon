using Espmon.Service;

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>Shared plumbing for editing the selected screen or device.</summary>
public abstract class EditController : INotifyPropertyChanged
{
    EditSession? _session;
    string? _name;

    protected EditController(ServiceStore store, LockKind kind)
    {
        Store = store;
        Kind = kind;
        store.LockUpdated += info => Session?.OnLockChanged(info);
        store.Client.AccessChanged += _ => Session?.OnAccessChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected ServiceStore Store { get; }
    protected EspmonServiceClient Client => Store.Client;
    public LockKind Kind { get; }

    /// <summary>The item being shown, or null.</summary>
    public string? Name { get => _name; protected set { _name = value; Notify(); } }

    /// <summary>Lock and save state for the item, or null when nothing is selected.</summary>
    public EditSession? Session { get => _session; private set { _session = value; Notify(); } }

    /// <summary>Raised when the shown item was deleted (by anyone).</summary>
    public event EventHandler? Deleted;

    /// <summary>
    /// Shows another item (or none). Saves and unlocks the current one first;
    /// returns false, changing nothing, if its draft is invalid and so can't be saved.
    /// </summary>
    public async Task<bool> SelectAsync(string? name)
    {
        if (Session != null && name != null && name.Equals(Name, StringComparison.OrdinalIgnoreCase)) return true;
        if (Session != null && !await Session.FinishAsync()) return false;
        Detach();
        Name = name;
        if (name == null) return true;
        await ReloadAsync();
        var session = new EditSession(Client, Kind, name, SaveAsync, ReloadAsync);
        var current = Store.FindLock(Kind, name);
        if (current != null) session.OnLockChanged(current.Value);
        Session = session;
        OnSelected();
        return true;
    }

    /// <summary>Throws away unsaved (typically invalid) changes and releases the lock.</summary>
    public Task DiscardAsync() => Session?.DiscardAsync() ?? Task.CompletedTask;

    /// <summary>Saves what can be saved and releases the lock, e.g. before closing.</summary>
    public Task<bool> FinishAsync() => Session?.FinishAsync() ?? Task.FromResult(true);

    /// <summary>The service connection was replaced: locks are gone, reload from the service.</summary>
    public async Task ResetAsync()
    {
        Session?.Reset();
        var name = Name;
        Detach();
        Name = null;
        if (name != null) await SelectAsync(name);
    }

    protected abstract Task ReloadAsync();
    protected abstract Task SaveAsync(CancellationToken cancellationToken);
    protected virtual void OnSelected() { }
    protected virtual void OnDetached() { }

    /// <summary>The draft changed because of the user.</summary>
    protected void OnDraftEdited(object? sender, EventArgs e) => Session?.NotifyEdited();

    /// <summary>Not editing here: drafts follow the saved version.</summary>
    protected bool FollowsService => Session == null || (!Session.HoldsLock && !Session.IsDirty);

    protected bool IsCurrent(string? name) => name != null && Name != null && name.Equals(Name, StringComparison.OrdinalIgnoreCase);

    protected void FollowRename(string? oldName, string newName)
    {
        if (oldName != null && IsCurrent(oldName) && !oldName.Equals(newName, StringComparison.Ordinal))
        {
            Name = newName;
            Session?.Rename(newName);
        }
    }

    protected void OnItemDeleted(string name)
    {
        if (!IsCurrent(name)) return;
        Session?.Reset();
        Detach();
        Name = null;
        Deleted?.Invoke(this, EventArgs.Empty);
    }

    void Detach()
    {
        Session = null;
        OnDetached();
    }

    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The screen editor's model: a local draft of the selected screen, its edit
/// session, and a live preview evaluated by the service at the screen's interval
/// (of the draft while editing, of the saved screen otherwise).
/// </summary>
public sealed class ScreenEditController : EditController
{
    ulong _revision;
    CancellationTokenSource? _preview;
    string? _previewError;

    public ScreenEditController(ServiceStore store) : base(store, LockKind.LockScreen)
    {
        Draft.Edited += OnDraftEdited;
        store.ScreenUpdated += OnScreenUpdated;
        store.ScreenDeleted += OnItemDeleted;
    }

    /// <summary>One instance for the app's lifetime, reloaded per screen, so bindings stay put.</summary>
    public ScreenDefinition Draft { get; } = new();

    /// <summary>The latest preview: what a device would show right now.</summary>
    public event Action<ScreenFormat, ScreenData>? PreviewUpdated;
    public event EventHandler? PreviewCleared;

    /// <summary>Why the preview can't be evaluated (an invalid expression), or null.</summary>
    public string? PreviewError { get => _previewError; private set { _previewError = value; Notify(); } }

    protected override async Task ReloadAsync()
    {
        if (Name == null) return;
        var info = await Client.GetScreenAsync(Name);
        _revision = info.Revision;
        Draft.Load(info.Json);
    }

    protected override async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (Name == null) return;
        var info = await Client.UpdateScreenAsync(Name, Draft.ToJson(), 0, cancellationToken);
        _revision = info.Revision;
    }

    protected override void OnSelected()
    {
        _preview?.Cancel();
        var cts = _preview = new CancellationTokenSource();
        _ = PreviewLoopAsync(cts.Token);
    }

    protected override void OnDetached()
    {
        _preview?.Cancel();
        _preview = null;
        PreviewError = null;
        PreviewCleared?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Stops the preview, e.g. while the Screens page is hidden.</summary>
    public void PausePreview()
    {
        _preview?.Cancel();
        _preview = null;
    }

    public void ResumePreview()
    {
        if (Name != null && _preview == null) OnSelected();
    }

    async Task PreviewLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var name = Name;
            if (name == null) return;
            try
            {
                // Preview the draft while it's being edited, so typing shows up immediately.
                var json = FollowsService ? null : Draft.ToJson();
                var result = await Client.EvaluateScreenAsync(name, json, cancellationToken);
                if (cancellationToken.IsCancellationRequested) return;
                PreviewError = null;
                PreviewUpdated?.Invoke(result.Format, result.Data);
            }
            catch (OperationCanceledException) { return; }
            catch (EspmonServiceException ex) when (ex.Result == ServiceResult.ResultInvalid)
            {
                PreviewError = ex.Message; // keep showing the last good preview
            }
            catch (Exception)
            {
                // Service hiccup or the screen vanished; the next round sorts it out.
            }
            try { await Task.Delay(Math.Max(100, Draft.Interval), cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    void OnScreenUpdated(string? oldName, ScreenInfo info)
    {
        FollowRename(oldName, info.Name);
        if (!IsCurrent(info.Name) || !FollowsService || info.Revision == _revision) return;
        _revision = info.Revision;
        Draft.Load(info.Json);
    }
}

/// <summary>The selected device's screen list, edited the same way as a screen.</summary>
public sealed class DeviceEditController : EditController
{
    public DeviceEditController(ServiceStore store) : base(store, LockKind.LockDevice)
    {
        Draft.Edited += OnDraftEdited;
        store.DeviceUpdated += OnDeviceUpdated;
        store.DeviceDeleted += OnItemDeleted;
        store.ScreenUpdated += OnScreenUpdated;
        store.ScreenDeleted += OnScreenDeleted;
    }

    public DeviceDefinition Draft { get; } = new();

    protected override Task ReloadAsync()
    {
        var info = Name == null ? null : Store.FindDevice(Name);
        if (info != null) Draft.Load(info.Value.Json);
        return Task.CompletedTask;
    }

    protected override async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (Name == null) return;
        await Client.UpdateDeviceAsync(Name, Draft.ToJson(), 0, cancellationToken);
    }

    void OnDeviceUpdated(string? oldName, DeviceInfo info)
    {
        FollowRename(oldName, info.Name);
        if (!IsCurrent(info.Name)) return;
        if (FollowsService) Draft.Load(info.Json);
        else Draft.RefreshSource(info.Json); // keep the user's screen list, take the rest (e.g. a new serial number)
    }

    // While editing, follow screen renames and deletes made elsewhere so the
    // draft never refers to a screen that doesn't exist. (When not editing, the
    // device's own update event brings the same change.)
    void OnScreenUpdated(string? oldName, ScreenInfo info)
    {
        if (oldName != null && !FollowsService) Draft.RenameScreen(oldName, info.Name);
    }

    void OnScreenDeleted(string name)
    {
        if (!FollowsService) Draft.RemoveScreen(name);
    }
}
