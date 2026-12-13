using System.Runtime.InteropServices;

namespace HWKit.Plugins;

/// <summary>
/// The plugin side of the ABI. It wraps an ordinary HWKit provider in the function table
/// the host calls, so a plugin is written like any built-in provider: subclass
/// <see cref="HardwareInfoProviderBase"/> (or implement <see cref="IHardwareInfoProvider"/>)
/// and export one function that hands it to <see cref="Create"/>:
/// <code>
/// public static unsafe class Exports
/// {
///     [UnmanagedCallersOnly(EntryPoint = ProviderAbi.CreateEntryPoint)]
///     public static int Create(ProviderHostApi* host, ProviderApi* provider)
///         => ProviderExport.Create(host, provider, () => new MyProvider());
/// }
/// </code>
/// The export has to be in the plugin's own project: Native AOT only exports
/// [UnmanagedCallersOnly] methods from the project being published.
/// </summary>
public static unsafe class ProviderExport
{
    /// <summary>Creates the provider and fills in the function table. Never throws.</summary>
    public static int Create(ProviderHostApi* host, ProviderApi* api, Func<IHardwareInfoProvider> factory)
    {
        try
        {
            if (host == null || api == null) return ProviderAbi.Error;
            if (host->AbiVersion != ProviderAbi.Version || host->Size < sizeof(ProviderHostApi)) return ProviderAbi.VersionMismatch;
            var exported = new Exported(*host, factory());
            var handle = GCHandle.Alloc(exported);
            *api = new ProviderApi
            {
                AbiVersion = ProviderAbi.Version,
                Size = sizeof(ProviderApi),
                Context = GCHandle.ToIntPtr(handle),
                GetText = &GetText,
                GetStatus = &GetStatus,
                Start = &Start,
                Stop = &Stop,
                GetValue = &GetValue,
                GetSuggestions = &GetSuggestions,
                ApplySuggestion = &ApplySuggestion,
                Dispose = &Dispose
            };
            return ProviderAbi.Ok;
        }
        catch
        {
            return ProviderAbi.Error;
        }
    }

    /// <summary>One exported provider and the state the ABI needs around it.</summary>
    sealed class Exported
    {
        readonly ProviderHostApi _host;
        readonly object _sync = new();
        // Value ids are indexes into _getters. A revoked path keeps its slot, so an id
        // the host still holds never points at someone else's value.
        readonly List<Func<float>?> _getters = [];
        readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
        // Suggestion keys are objects; the host gets an index into this list instead.
        readonly List<object> _keys = [];
        readonly Dictionary<object, int> _keyIds = new(ReferenceEqualityComparer.Instance);

        public Exported(ProviderHostApi host, IHardwareInfoProvider provider)
        {
            _host = host;
            Provider = provider;
            provider.Published += OnPublished;
            provider.Revoked += OnRevoked;
            provider.StateChanged += OnStateChanged;
        }

        public IHardwareInfoProvider Provider { get; }
        public string LastError { get; set; } = string.Empty;

        public float GetValue(int id)
        {
            Func<float>? getter;
            lock (_sync) getter = id >= 0 && id < _getters.Count ? _getters[id] : null;
            return getter?.Invoke() ?? float.NaN;
        }

        public int KeyId(object key)
        {
            if (!_keyIds.TryGetValue(key, out var id))
            {
                id = _keys.Count;
                _keys.Add(key);
                _keyIds.Add(key, id);
            }
            return id;
        }

        public object? Key(int id) => id >= 0 && id < _keys.Count ? _keys[id] : null;

        public void Detach()
        {
            Provider.Published -= OnPublished;
            Provider.Revoked -= OnRevoked;
            Provider.StateChanged -= OnStateChanged;
        }

        void OnPublished(object? sender, HardwareInfoProviderPublishedEventArgs e)
        {
            int id;
            lock (_sync)
            {
                if (_ids.TryGetValue(e.InternalPath, out id))
                {
                    _getters[id] = e.Getter;
                }
                else
                {
                    id = _getters.Count;
                    _getters.Add(e.Getter);
                    _ids.Add(e.InternalPath, id);
                }
            }
            try
            {
                fixed (char* path = e.InternalPath)
                fixed (char* unit = e.Unit)
                {
                    _host.Published(_host.Context, id, path, unit);
                }
            }
            catch { /* the host's callbacks don't throw; nothing to do if one did */ }
        }

        void OnRevoked(object? sender, HardwareInfoProviderRevokedEventArgs e)
        {
            lock (_sync)
            {
                if (_ids.TryGetValue(e.InternalPath, out var id)) _getters[id] = null;
            }
            try
            {
                fixed (char* path = e.InternalPath) _host.Revoked(_host.Context, path);
            }
            catch { }
        }

        void OnStateChanged(object? sender, EventArgs e)
        {
            try { _host.StateChanged(_host.Context); } catch { }
        }
    }

    static Exported? From(nint context)
    {
        try { return GCHandle.FromIntPtr(context).Target as Exported; }
        catch { return null; }
    }

    [UnmanagedCallersOnly]
    static int GetText(nint context, int which, char* buffer, int capacity)
    {
        try
        {
            var e = From(context);
            if (e == null) return 0;
            var text = which switch
            {
                ProviderAbi.TextIdentifier => e.Provider.Identifier,
                ProviderAbi.TextDisplayName => e.Provider.DisplayName,
                ProviderAbi.TextDescription => e.Provider.Description,
                ProviderAbi.TextLastError => e.LastError,
                _ => string.Empty
            };
            return AbiStrings.CopyOut(text, buffer, capacity);
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    static int GetStatus(nint context)
    {
        try { return From(context)?.Provider.Status == HardwareInfoProviderStatus.Started ? 1 : 0; }
        catch { return 0; }
    }

    [UnmanagedCallersOnly]
    static int Start(nint context) => Run(context, p => p.Start());

    [UnmanagedCallersOnly]
    static int Stop(nint context) => Run(context, p => p.Stop());

    static int Run(nint context, Action<IHardwareInfoProvider> action)
    {
        var e = From(context);
        if (e == null) return ProviderAbi.Error;
        try
        {
            action(e.Provider);
            e.LastError = string.Empty;
            return ProviderAbi.Ok;
        }
        catch (Exception ex)
        {
            e.LastError = ex.Message;
            return ProviderAbi.Error;
        }
    }

    [UnmanagedCallersOnly]
    static float GetValue(nint context, int id)
    {
        try { return From(context)?.GetValue(id) ?? float.NaN; }
        catch { return float.NaN; }
    }

    [UnmanagedCallersOnly]
    static int GetSuggestions(nint context, char* expression, int hasParseError, nint sink,
        delegate* unmanaged<nint, int, char*, char*, char*, void> add)
    {
        try
        {
            var e = From(context);
            if (e == null || add == null) return ProviderAbi.Error;
            var suggestions = e.Provider.GetSuggestions(MakeContext(AbiStrings.Read(expression), hasParseError != 0));
            foreach (var s in suggestions)
            {
                var key = e.KeyId(s.Key);
                fixed (char* action = s.Action)
                fixed (char* description = s.Description)
                fixed (char* category = s.Category) // null stays null
                {
                    add(sink, key, action, description, category);
                }
            }
            return ProviderAbi.Ok;
        }
        catch
        {
            return ProviderAbi.Error;
        }
    }

    [UnmanagedCallersOnly]
    static int ApplySuggestion(nint context, char* expression, int hasParseError, int key, char* buffer, int capacity)
    {
        try
        {
            var e = From(context);
            var k = e?.Key(key);
            if (e == null || k == null) return 0;
            var result = e.Provider.ApplySuggestion(MakeContext(AbiStrings.Read(expression), hasParseError != 0), k);
            return result == null ? 0 : AbiStrings.CopyOut(result.ToString(), buffer, capacity);
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    static void Dispose(nint context)
    {
        try
        {
            var handle = GCHandle.FromIntPtr(context);
            if (handle.Target is Exported e)
            {
                e.Detach();
                try { e.Provider.Dispose(); } catch { }
            }
            handle.Free();
        }
        catch { }
    }

    /// <summary>
    /// Rebuilds the suggestion context on this side. Only the expression and whether it
    /// failed to parse cross the boundary: the live matches and the other providers are
    /// objects in the host's runtime, so a plugin sees them as empty.
    /// </summary>
    static HardwareInfoSuggestionContext MakeContext(string expression, bool hasParseError)
    {
        HardwareInfoExpression? parsed = null;
        HardwareInfoParseException? parseError = null;
        if (hasParseError)
        {
            parseError = new HardwareInfoParseException("The expression has a syntax error.", default);
        }
        else if (!string.IsNullOrWhiteSpace(expression))
        {
            try { parsed = HardwareInfoExpression.Parse(expression); }
            catch (HardwareInfoParseException ex) { parseError = ex; }
        }
        return new HardwareInfoSuggestionContext(parsed ?? new HardwareInfoEmptyExpression(), [], parseError, []);
    }
}
