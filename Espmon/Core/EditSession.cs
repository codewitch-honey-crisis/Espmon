using Espmon.Service;

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>
/// Live editing of one screen or device, shared with other running copies of
/// the application through the service's edit locks:
/// <list type="bullet">
/// <item>The first edit takes the lock. If someone else has it, the edit is
/// reverted and the item shows as read-only until they're done.</item>
/// <item>Shortly after each edit the draft is saved, if it's valid, so
/// devices show the change right away. Invalid drafts aren't saved; the
/// service's message is shown instead.</item>
/// <item>Ten seconds after the last edit, if everything is saved, the lock is
/// released. While something is invalid the lock is kept, until it's fixed or
/// the user discards the changes.</item>
/// <item>Locks belong to the connection, so they vanish if the app exits or
/// crashes.</item>
/// </list>
/// All members must be used on the UI thread; timers resume on the
/// synchronization context the session was created on.
/// </summary>
public sealed class EditSession : INotifyPropertyChanged
{
    public static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public static TimeSpan SaveDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    readonly EspmonServiceClient _client;
    readonly Func<CancellationToken, Task> _save;
    readonly Func<Task> _revert;
    int _edits;              // bumped on every edit, to know whether a save covered the latest one
    bool _acquiring;
    bool _saving;
    bool _saveAgain;
    CancellationTokenSource? _saveDelay;
    CancellationTokenSource? _idle;
    bool _holdsLock;
    bool _lockedElsewhere;
    string? _lockOwner;
    bool _isDirty;
    string? _validationMessage;
    string? _error;

    /// <param name="save">Saves the current draft. Throws <see cref="EspmonServiceException"/>
    /// with <see cref="ServiceResult.ResultInvalid"/> when the draft isn't valid.</param>
    /// <param name="revert">Replaces the draft with the saved version.</param>
    public EditSession(EspmonServiceClient client, LockKind kind, string name, Func<CancellationToken, Task> save, Func<Task> revert)
    {
        _client = client;
        Kind = kind;
        Name = name;
        _save = save;
        _revert = revert;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The draft was replaced with the saved version: the lock couldn't be had, or the changes were discarded.</summary>
    public event EventHandler? Reverted;

    public LockKind Kind { get; }
    public string Name { get; private set; }

    /// <summary>This app holds the edit lock.</summary>
    public bool HoldsLock { get => _holdsLock; private set => Set(ref _holdsLock, value); }

    /// <summary>Someone else is editing: show the item read-only.</summary>
    public bool IsLockedElsewhere { get => _lockedElsewhere; private set => Set(ref _lockedElsewhere, value); }

    /// <summary>
    /// This Windows account may only view Espmon, not change it (it isn't in the editors'
    /// group). Follows <see cref="EspmonServiceClient.AccessLevel"/>; see <see cref="OnAccessChanged"/>.
    /// </summary>
    public bool IsViewOnly => !_client.IsEditor;

    /// <summary>Who holds the lock when <see cref="IsLockedElsewhere"/>.</summary>
    public string? LockOwner { get => _lockOwner; private set => Set(ref _lockOwner, value); }

    /// <summary>There are edits the service hasn't accepted yet.</summary>
    public bool IsDirty { get => _isDirty; private set => Set(ref _isDirty, value); }

    /// <summary>Why the draft can't be saved, or null if it can.</summary>
    public string? ValidationMessage { get => _validationMessage; private set { if (Set(ref _validationMessage, value)) Notify(nameof(IsValid)); } }
    public bool IsValid => _validationMessage == null;

    /// <summary>The last unexpected failure (service gone, item deleted, ...), or null.</summary>
    public string? Error { get => _error; private set => Set(ref _error, value); }

    /// <summary>The user changed the draft.</summary>
    public void NotifyEdited()
    {
        if (IsLockedElsewhere || IsViewOnly)
        {
            // The UI should be read-only; if an edit slipped through, undo it.
            _ = RevertAsync();
            return;
        }
        _edits++;
        IsDirty = true;
        Error = null;
        RestartIdle(IdleTimeout);
        if (HoldsLock) ScheduleSave(SaveDelay);
        else if (!_acquiring) _ = AcquireAsync();
    }

    /// <summary>Feed every <see cref="EspmonServiceClient.LockChanged"/> here.</summary>
    public void OnLockChanged(LockInfo info)
    {
        if (info.Kind != Kind || !info.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)) return;
        if (info.IsLocked && info.OwnerID != _client.ClientId)
        {
            LockOwner = info.OwnerName;
            IsLockedElsewhere = true;
            HoldsLock = false;
        }
        else if (!info.IsLocked)
        {
            IsLockedElsewhere = false;
            LockOwner = null;
            // A late "released" from our own earlier release mustn't undo a fresh acquire.
            if (!_acquiring) HoldsLock = false;
        }
    }

    /// <summary>
    /// Feed every <see cref="EspmonServiceClient.AccessChanged"/> here. Losing editing ends
    /// the edit: the service has already dropped this connection's lock, so whatever wasn't
    /// saved is thrown away and the saved version shown.
    /// </summary>
    public void OnAccessChanged()
    {
        Notify(nameof(IsViewOnly));
        if (!IsViewOnly) return;
        var hadEdit = HoldsLock || IsDirty || _acquiring;
        CancelTimers();
        _acquiring = false;
        HoldsLock = false;
        IsDirty = false;
        ValidationMessage = null;
        if (hadEdit) _ = RevertAsync();
    }

    /// <summary>The item was renamed; the lock follows it.</summary>
    public void Rename(string newName) => Name = newName;

    /// <summary>Throws the draft away and gives the lock back.</summary>
    public async Task DiscardAsync()
    {
        CancelTimers();
        _edits++;
        IsDirty = false;
        ValidationMessage = null;
        await ReleaseAsync();
        await RevertAsync();
    }

    /// <summary>
    /// Leaving this item (another one was selected, or the app is closing):
    /// saves what's pending and releases the lock. Returns false, keeping the
    /// lock, if the draft is invalid; the caller should offer to discard.
    /// </summary>
    public async Task<bool> FinishAsync()
    {
        CancelTimers();
        if (IsDirty && HoldsLock) await SaveNowAsync();
        if (IsDirty) return false;
        await ReleaseAsync();
        return true;
    }

    /// <summary>The connection to the service was lost or replaced; its locks are gone.</summary>
    public void Reset()
    {
        CancelTimers();
        _acquiring = false;
        _saving = false;
        HoldsLock = false;
        IsLockedElsewhere = false;
        LockOwner = null;
        IsDirty = false;
        ValidationMessage = null;
    }

    async Task AcquireAsync()
    {
        _acquiring = true;
        try
        {
            await _client.AcquireLockAsync(Kind, Name);
            HoldsLock = true;
            IsLockedElsewhere = false;
        }
        catch (EspmonLockedException ex)
        {
            LockOwner = ex.Lock.OwnerName;
            IsLockedElsewhere = true;
            AbandonEdits();
            return;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AbandonEdits();
            return;
        }
        finally
        {
            _acquiring = false;
        }
        if (IsDirty) ScheduleSave(TimeSpan.Zero);
    }

    void AbandonEdits()
    {
        CancelTimers();
        IsDirty = false;
        ValidationMessage = null;
        _ = RevertAsync();
    }

    async Task RevertAsync()
    {
        try { await _revert(); }
        catch (Exception) { /* the item may be gone; its delete event clears the selection */ }
        Reverted?.Invoke(this, EventArgs.Empty);
    }

    async void ScheduleSave(TimeSpan delay)
    {
        _saveDelay?.Cancel();
        var cts = _saveDelay = new CancellationTokenSource();
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token);
        }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested) return;
        await SaveNowAsync();
    }

    async Task SaveNowAsync()
    {
        if (!HoldsLock || !IsDirty) return;
        if (_saving)
        {
            _saveAgain = true;
            return;
        }
        _saving = true;
        var edits = _edits;
        try
        {
            await _save(CancellationToken.None);
            ValidationMessage = null;
            if (edits == _edits) IsDirty = false;
        }
        catch (EspmonLockedException ex)
        {
            // Shouldn't happen while we hold the lock, but if it does, the other editor wins.
            HoldsLock = false;
            LockOwner = ex.Lock.OwnerName;
            IsLockedElsewhere = true;
            AbandonEdits();
        }
        catch (EspmonServiceException ex) when (ex.Result == ServiceResult.ResultInvalid)
        {
            ValidationMessage = ex.Message;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            _saving = false;
        }
        if (_saveAgain)
        {
            _saveAgain = false;
            await SaveNowAsync();
        }
    }

    void RestartIdle(TimeSpan delay)
    {
        _idle?.Cancel();
        var cts = _idle = new CancellationTokenSource();
        _ = IdleAsync(delay, cts);
    }

    async Task IdleAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        try { await Task.Delay(delay, cts.Token); }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested || !HoldsLock) return;
        // Valid but unsaved (a save failed for some other reason): try it now.
        if (IsDirty && IsValid && !_saving && !_acquiring) await SaveNowAsync();
        if (cts.IsCancellationRequested || !HoldsLock) return;
        if (_saving || _acquiring || (IsDirty && IsValid))
        {
            // Still on its way; look again shortly.
            RestartIdle(TimeSpan.FromSeconds(1));
            return;
        }
        // Invalid: keep the lock until the user fixes it or discards.
        if (IsDirty) return;
        await ReleaseAsync();
    }

    async Task ReleaseAsync()
    {
        if (!HoldsLock) return;
        HoldsLock = false;
        try { await _client.ReleaseLockAsync(Kind, Name); }
        catch (Exception) { /* the lock goes with the connection anyway */ }
    }

    void CancelTimers()
    {
        _saveDelay?.Cancel();
        _idle?.Cancel();
        _saveAgain = false;
    }

    bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }

    void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
