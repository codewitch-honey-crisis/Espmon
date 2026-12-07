namespace Espmon.Service;

/// <summary>
/// Edit locks on screens and devices. A lock belongs to one client
/// connection, so a crashed or closed application can never leave anything
/// locked. Used only on the controller thread.
/// </summary>
sealed class EditLocks
{
    readonly record struct Key(LockKind Kind, string Name);

    sealed class KeyComparer : IEqualityComparer<Key>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals(Key x, Key y) => x.Kind == y.Kind && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(Key k) => HashCode.Combine(k.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(k.Name));
    }

    readonly Dictionary<Key, ClientConnection> _locks = new(KeyComparer.Instance);

    /// <summary>Raised with the new state of a lock whenever it changes.</summary>
    public event Action<LockInfo>? Changed;

    public LockInfo Get(LockKind kind, string name)
    {
        _locks.TryGetValue(new Key(kind, name), out var owner);
        return ToInfo(kind, name, owner);
    }

    public IEnumerable<LockInfo> All => _locks.Select(kvp => ToInfo(kvp.Key.Kind, kvp.Key.Name, kvp.Value)).ToList();

    /// <summary>Takes the lock for <paramref name="client"/>. Holding it already is fine.</summary>
    public LockInfo Acquire(ClientConnection client, LockKind kind, string name)
    {
        var key = new Key(kind, name);
        if (_locks.TryGetValue(key, out var owner))
        {
            if (owner != client) throw Locked(kind, name, owner);
            return ToInfo(kind, name, owner);
        }
        _locks[key] = client;
        var info = ToInfo(kind, name, client);
        Changed?.Invoke(info);
        return info;
    }

    /// <summary>Releases the lock if <paramref name="client"/> holds it.</summary>
    public LockInfo Release(ClientConnection client, LockKind kind, string name)
    {
        var key = new Key(kind, name);
        if (_locks.TryGetValue(key, out var owner))
        {
            if (owner != client) throw Locked(kind, name, owner);
            _locks.Remove(key);
            Changed?.Invoke(ToInfo(kind, name, null));
        }
        return ToInfo(kind, name, null);
    }

    /// <summary>Throws ResultLocked if someone other than <paramref name="client"/> holds the lock.</summary>
    public void CheckWritable(ClientConnection client, LockKind kind, string name)
    {
        if (_locks.TryGetValue(new Key(kind, name), out var owner) && owner != client)
        {
            throw Locked(kind, name, owner);
        }
    }

    /// <summary>The entity was renamed: a lock on it follows the new name.</summary>
    public void Rename(LockKind kind, string oldName, string newName)
    {
        var oldKey = new Key(kind, oldName);
        if (!_locks.TryGetValue(oldKey, out var owner)) return;
        _locks.Remove(oldKey);
        Changed?.Invoke(ToInfo(kind, oldName, null));
        _locks[new Key(kind, newName)] = owner;
        Changed?.Invoke(ToInfo(kind, newName, owner));
    }

    /// <summary>The entity was deleted: drop any lock on it.</summary>
    public void Remove(LockKind kind, string name)
    {
        if (_locks.Remove(new Key(kind, name))) Changed?.Invoke(ToInfo(kind, name, null));
    }

    /// <summary>The client went away: release everything it held.</summary>
    public void ReleaseAll(ClientConnection client)
    {
        foreach (var key in _locks.Where(kvp => kvp.Value == client).Select(kvp => kvp.Key).ToList())
        {
            _locks.Remove(key);
            Changed?.Invoke(ToInfo(key.Kind, key.Name, null));
        }
    }

    static LockInfo ToInfo(LockKind kind, string name, ClientConnection? owner) => new()
    {
        Kind = kind,
        Name = name,
        IsLocked = owner != null,
        OwnerID = owner?.Id ?? 0,
        OwnerName = owner?.Name ?? string.Empty
    };

    static LockedException Locked(LockKind kind, string name, ClientConnection owner)
        => new(ToInfo(kind, name, owner));
}

/// <summary>Someone else holds the edit lock. Carries the lock so the response can name the holder.</summary>
sealed class LockedException : Exception
{
    public LockInfo Lock { get; }
    public LockedException(LockInfo info)
        : base($"The {(info.Kind == LockKind.LockScreen ? "screen" : "device")} '{info.Name}' is being edited by {(string.IsNullOrEmpty(info.OwnerName) ? "someone else" : info.OwnerName)}.")
    {
        Lock = info;
    }
}
