using System.Runtime.InteropServices;

namespace HWKit.Plugins;

/// <summary>
/// A provider that lives in a plugin DLL, seen through the ABI in ProviderAbi.cs as an
/// ordinary <see cref="IHardwareInfoProvider"/>. The plugin has its own .NET runtime, so
/// nothing but plain data crosses: values are read by id, expressions travel as text and
/// suggestion keys as ints.
///
/// This class only loads. Which files are trusted, and where they come from, is up to the
/// host: check a file before calling <see cref="Load"/>.
/// </summary>
public sealed unsafe partial class NativeProvider : IHardwareInfoProvider
{
    ProviderApi _api;
    GCHandle _self;
    volatile bool _isDisposed;
    string _identifier = string.Empty;

    NativeProvider(string name) { Name = name; }

    /// <summary>The plugin's file name, for messages.</summary>
    public string Name { get; }

    /// <summary>
    /// Loads a plugin DLL and creates its provider. The DLL's own dependencies are looked for
    /// only next to it and in System32, never in the current directory or on PATH.
    /// The DLL stays loaded for the life of the process: a Native AOT library can't be
    /// unloaded. Loading the same file again reuses it, and makes another provider.
    /// Throws <see cref="InvalidDataException"/>, with a message fit to show a user, if it can't.
    /// </summary>
    public static NativeProvider Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        var name = Path.GetFileName(path);
        nint module;
        if (OperatingSystem.IsWindows())
        {
            const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x100, LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800;
            module = LoadLibraryExW(path, 0, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (module == 0)
            {
                throw new InvalidDataException($"{name} could not be loaded ({new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message}).");
            }
        }
        else
        {
            try { module = NativeLibrary.Load(path); }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
            {
                throw new InvalidDataException($"{name} could not be loaded ({ex.Message}).", ex);
            }
        }
        return Create(name, module);
    }

    /// <summary>Creates a provider from a plugin that is already loaded.</summary>
    public static NativeProvider Create(string name, nint module)
    {
        if (!NativeLibrary.TryGetExport(module, ProviderAbi.CreateEntryPoint, out var create))
        {
            throw new InvalidDataException($"{name} isn't a HWKit provider: it has no {ProviderAbi.CreateEntryPoint} function.");
        }
        return Create(name, (delegate* unmanaged<ProviderHostApi*, ProviderApi*, int>)create);
    }

    /// <summary>Creates a provider by calling a plugin's create function.</summary>
    public static NativeProvider Create(string name, delegate* unmanaged<ProviderHostApi*, ProviderApi*, int> create)
    {
        if (create == null) throw new ArgumentNullException(nameof(create));
        var provider = new NativeProvider(name);
        provider._self = GCHandle.Alloc(provider);
        try
        {
            var host = new ProviderHostApi
            {
                AbiVersion = ProviderAbi.Version,
                Size = sizeof(ProviderHostApi),
                Context = GCHandle.ToIntPtr(provider._self),
                Published = &OnPublished,
                Revoked = &OnRevoked,
                StateChanged = &OnStateChanged
            };
            ProviderApi api = default;
            var result = create(&host, &api);
            if (result == ProviderAbi.VersionMismatch)
            {
                throw new InvalidDataException($"{name} was built for a different version of HWKit.");
            }
            if (result != ProviderAbi.Ok) throw new InvalidDataException($"{name} could not create its provider (error {result}).");
            if (api.AbiVersion != ProviderAbi.Version || api.Size < sizeof(ProviderApi))
            {
                throw new InvalidDataException($"{name} was built for a different version of HWKit.");
            }
            if (api.GetText == null || api.GetStatus == null || api.Start == null || api.Stop == null ||
                api.GetValue == null || api.GetSuggestions == null || api.ApplySuggestion == null || api.Dispose == null)
            {
                throw new InvalidDataException($"{name} left part of its function table empty.");
            }
            provider._api = api;
            // Hosts key providers on their identifier and paths start with it, so read it
            // once: a plugin can't change it underneath the host.
            var identifier = provider.GetText(ProviderAbi.TextIdentifier);
            if (string.IsNullOrWhiteSpace(identifier) || identifier.Contains('/'))
            {
                throw new InvalidDataException($"{name} gave its provider an invalid identifier, \"{identifier}\".");
            }
            provider._identifier = identifier;
            return provider;
        }
        catch
        {
            // Once the plugin has a provider, let it free that too; before then, just our handle.
            if (provider._api.Dispose != null) provider.Dispose();
            else if (provider._self.IsAllocated) provider._self.Free();
            throw;
        }
    }

    // ---- IHardwareInfoProvider --------------------------------------------------

    public event EventHandler<HardwareInfoProviderPublishedEventArgs>? Published;
    public event EventHandler<HardwareInfoProviderRevokedEventArgs>? Revoked;
    public event EventHandler<EventArgs>? StateChanged;

    public string Identifier => _identifier;
    public string DisplayName => SafeText(ProviderAbi.TextDisplayName, _identifier);
    public string Description => SafeText(ProviderAbi.TextDescription, string.Empty);

    public HardwareInfoProviderStatus Status
    {
        get
        {
            if (_isDisposed) return HardwareInfoProviderStatus.Stopped;
            return _api.GetStatus(_api.Context) != 0 ? HardwareInfoProviderStatus.Started : HardwareInfoProviderStatus.Stopped;
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_api.Start(_api.Context) != ProviderAbi.Ok) throw new InvalidOperationException(LastError("start"));
    }

    public void Stop()
    {
        if (_isDisposed) return;
        if (_api.Stop(_api.Context) != ProviderAbi.Ok) throw new InvalidOperationException(LastError("stop"));
    }

    public HardwareInfoSuggestion[] GetSuggestions(HardwareInfoSuggestionContext context)
    {
        if (_isDisposed) return [];
        var (text, hasError) = Describe(context);
        var result = new List<HardwareInfoSuggestion>();
        var sink = GCHandle.Alloc(result);
        try
        {
            fixed (char* expression = text)
            {
                _api.GetSuggestions(_api.Context, expression, hasError, GCHandle.ToIntPtr(sink), &OnSuggestion);
            }
        }
        finally
        {
            sink.Free();
        }
        return result.ToArray();
    }

    public HardwareInfoExpression? ApplySuggestion(HardwareInfoSuggestionContext context, object key)
    {
        if (_isDisposed || key is not int k) return null;
        var (text, hasError) = Describe(context);
        string? applied;
        fixed (char* expression = text)
        {
            var e = expression;
            applied = AbiStrings.Call((buffer, capacity) => _api.ApplySuggestion(_api.Context, e, hasError, k, (char*)buffer, capacity));
        }
        return string.IsNullOrWhiteSpace(applied) ? null : HardwareInfoExpression.Parse(applied);
    }

    /// <summary>
    /// Frees the plugin's provider. The DLL itself stays loaded: a Native AOT library can't
    /// be unloaded, so it goes when the process ends.
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try { _api.Dispose(_api.Context); } catch { }
        if (_self.IsAllocated) _self.Free();
    }

    // ---- helpers -----------------------------------------------------------------

    float GetValue(int id)
    {
        if (_isDisposed) return float.NaN;
        return _api.GetValue(_api.Context, id);
    }

    string GetText(int which)
        => AbiStrings.Call((buffer, capacity) => _api.GetText(_api.Context, which, (char*)buffer, capacity)) ?? string.Empty;

    string SafeText(int which, string fallback)
    {
        if (_isDisposed) return fallback;
        try
        {
            var text = GetText(which);
            return string.IsNullOrEmpty(text) ? fallback : text;
        }
        catch { return fallback; }
    }

    string LastError(string action)
    {
        var message = SafeText(ProviderAbi.TextLastError, string.Empty);
        return message.Length > 0 ? message : $"The provider in {Name} failed to {action}.";
    }

    static (string Text, int HasParseError) Describe(HardwareInfoSuggestionContext context)
        => (context.ParseException != null || context.Expression == null || context.Expression.IsEmpty
                ? string.Empty
                : context.Expression.ToString() ?? string.Empty,
            context.ParseException != null ? 1 : 0);

    static NativeProvider? From(nint context)
    {
        try { return GCHandle.FromIntPtr(context).Target as NativeProvider; }
        catch { return null; }
    }

    static string NormalizePath(char* path)
    {
        var internalPath = AbiStrings.Read(path);
        return internalPath.StartsWith('/') ? internalPath : "/" + internalPath;
    }

    // Callbacks from native code: nothing may escape them. A handler that throws is the
    // host's bug, and there's nowhere to report it from here, so it is dropped.

    [UnmanagedCallersOnly]
    static void OnPublished(nint context, int id, char* path, char* unit)
    {
        try
        {
            var provider = From(context);
            if (provider == null || provider._isDisposed) return;
            provider.Published?.Invoke(provider,
                new HardwareInfoProviderPublishedEventArgs(provider, NormalizePath(path), AbiStrings.Read(unit), () => provider.GetValue(id)));
        }
        catch { }
    }

    [UnmanagedCallersOnly]
    static void OnRevoked(nint context, char* path)
    {
        try
        {
            var provider = From(context);
            if (provider == null || provider._isDisposed) return;
            provider.Revoked?.Invoke(provider, new HardwareInfoProviderRevokedEventArgs(provider, NormalizePath(path)));
        }
        catch { }
    }

    [UnmanagedCallersOnly]
    static void OnStateChanged(nint context)
    {
        try
        {
            var provider = From(context);
            if (provider == null || provider._isDisposed) return;
            provider.StateChanged?.Invoke(provider, EventArgs.Empty);
        }
        catch { }
    }

    [UnmanagedCallersOnly]
    static void OnSuggestion(nint sink, int key, char* action, char* description, char* category)
    {
        try
        {
            if (GCHandle.FromIntPtr(sink).Target is not List<HardwareInfoSuggestion> list) return;
            list.Add(new HardwareInfoSuggestion(key, AbiStrings.Read(action), AbiStrings.Read(description),
                category == null ? null : AbiStrings.Read(category)));
        }
        catch { /* a malformed suggestion (e.g. empty action) is skipped */ }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadLibraryExW(string fileName, nint file, uint flags);
}
