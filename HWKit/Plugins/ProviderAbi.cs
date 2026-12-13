using System.Runtime.InteropServices;

namespace HWKit.Plugins;

// The C ABI between a host and a provider plugin.
//
// A plugin is a Native AOT shared library (a .dll) with its own copy of the .NET runtime,
// so no .NET object can cross between it and the host. Everything crosses as plain data:
// ints, floats, UTF-16 strings and function pointers in the two tables below.
//
// The plugin exports one function:
//
//   int hwkit_provider_create(ProviderHostApi* host, ProviderApi* provider)
//
// The host fills in *host, calls it, and the plugin fills in *provider. It returns
// ProviderAbi.Ok, or an error code. A host may call it more than once (each call makes a
// new provider), because a Native AOT library can't be unloaded and loaded again.
//
// On the plugin side, ProviderExport does all of this for an ordinary IHardwareInfoProvider.
// On the host side, NativeProvider turns the table back into an IHardwareInfoProvider.
//
// Rules for both sides:
// - A string passed in (char*) is UTF-16, NUL-terminated, and only valid during the call.
//   Copy it if you need it later. A null char* means "none".
// - A string passed out goes into a buffer the caller supplies (char* buffer, int capacity
//   in chars). The function returns the length it needs, including the NUL. If that is more
//   than capacity, nothing useful was written and the caller calls again with a bigger buffer.
// - No exception may leave a function in these tables. An exception that crosses into
//   native code ends the process.
// - The host callbacks may be called from any thread. The provider functions are called
//   from whichever thread the host uses for its providers, except GetValue, which may come
//   from any thread.

/// <summary>Constants for the provider plugin ABI.</summary>
public static class ProviderAbi
{
    /// <summary>
    /// Bumped whenever either table changes shape. A host refuses a plugin built against a
    /// different version, and <see cref="ProviderExport"/> refuses a host likewise.
    /// </summary>
    public const int Version = 1;

    /// <summary>The name of the function every plugin exports.</summary>
    public const string CreateEntryPoint = "hwkit_provider_create";

    public const int Ok = 0;
    public const int Error = -1;
    public const int VersionMismatch = -2;

    /// <summary>Which string <see cref="ProviderApi.GetText"/> returns.</summary>
    public const int TextIdentifier = 0;
    public const int TextDisplayName = 1;
    public const int TextDescription = 2;
    /// <summary>The message of the last error a provider function reported, or empty.</summary>
    public const int TextLastError = 3;
}

/// <summary>What the host gives a plugin: callbacks for the provider's events.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ProviderHostApi
{
    public int AbiVersion;
    /// <summary>sizeof(ProviderHostApi), so later versions can add members at the end.</summary>
    public int Size;
    /// <summary>The host's own pointer. Pass it back as the first argument of every callback.</summary>
    public nint Context;

    /// <summary>
    /// (context, valueId, internalPath, unit). The provider has a new value. The host
    /// reads it later with <see cref="ProviderApi.GetValue"/>(valueId). internalPath is the
    /// path inside the provider, such as "/gpu/0/load"; the host puts "/identifier" in front.
    /// </summary>
    public delegate* unmanaged<nint, int, char*, char*, void> Published;

    /// <summary>(context, internalPath). A value published earlier is gone.</summary>
    public delegate* unmanaged<nint, char*, void> Revoked;

    /// <summary>(context). The provider started or stopped.</summary>
    public delegate* unmanaged<nint, void> StateChanged;
}

/// <summary>What a plugin gives the host: one HWKit provider as a table of functions.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ProviderApi
{
    public int AbiVersion;
    /// <summary>sizeof(ProviderApi).</summary>
    public int Size;
    /// <summary>The plugin's own pointer. The host passes it back as the first argument.</summary>
    public nint Context;

    /// <summary>(context, which, buffer, capacity) → required length. which is ProviderAbi.Text*.</summary>
    public delegate* unmanaged<nint, int, char*, int, int> GetText;

    /// <summary>(context) → 1 if started, 0 if stopped.</summary>
    public delegate* unmanaged<nint, int> GetStatus;

    /// <summary>(context) → Ok or Error. On Error, GetText(TextLastError) says why.</summary>
    public delegate* unmanaged<nint, int> Start;

    /// <summary>(context) → Ok or Error.</summary>
    public delegate* unmanaged<nint, int> Stop;

    /// <summary>(context, valueId) → the value now, or NaN. Must be cheap: it is polled.</summary>
    public delegate* unmanaged<nint, int, float> GetValue;

    /// <summary>
    /// (context, expression, hasParseError, sink, add) → Ok or Error.
    /// expression is the query being edited, as text (empty when there is none).
    /// The plugin calls add(sink, key, action, description, category) once per suggestion,
    /// before returning; category may be null. A key identifies the suggestion to
    /// <see cref="ApplySuggestion"/>.
    /// </summary>
    public delegate* unmanaged<nint, char*, int, nint, delegate* unmanaged<nint, int, char*, char*, char*, void>, int> GetSuggestions;

    /// <summary>
    /// (context, expression, hasParseError, key, buffer, capacity) → required length.
    /// Writes the expression that results from applying the suggestion, as text.
    /// Returns 0 (and writes nothing) when the suggestion doesn't apply.
    /// </summary>
    public delegate* unmanaged<nint, char*, int, int, char*, int, int> ApplySuggestion;

    /// <summary>(context). The host is done with the provider; free everything.</summary>
    public delegate* unmanaged<nint, void> Dispose;
}

/// <summary>Helpers for the string rules above, used on both sides.</summary>
public static unsafe class AbiStrings
{
    /// <summary>Copies a string out to a caller's buffer. Returns the length needed, NUL included.</summary>
    public static int CopyOut(string? value, char* buffer, int capacity)
    {
        value ??= string.Empty;
        var needed = value.Length + 1;
        if (buffer != null && capacity >= needed)
        {
            value.AsSpan().CopyTo(new Span<char>(buffer, capacity));
            buffer[value.Length] = '\0';
        }
        return needed;
    }

    /// <summary>Reads a NUL-terminated UTF-16 string. Null reads as empty.</summary>
    public static string Read(char* value) => value == null ? string.Empty : new string(value);

    /// <summary>
    /// Calls a function that copies a string out, growing the buffer until it fits.
    /// Returns null if the function returns 0 or less (nothing to report).
    /// </summary>
    public static string? Call(Func<IntPtr, int, int> call)
    {
        var capacity = 256;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var buffer = new char[capacity];
            int needed;
            fixed (char* p = buffer) needed = call((IntPtr)p, capacity);
            if (needed <= 0) return null;
            if (needed <= capacity) return new string(buffer, 0, needed - 1);
            capacity = needed;
        }
        throw new InvalidOperationException("The provider kept asking for a bigger buffer.");
    }
}
