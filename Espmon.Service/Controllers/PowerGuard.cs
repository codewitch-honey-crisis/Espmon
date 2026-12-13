using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Espmon.Service;

/// <summary>
/// Keeps the PC from idling into sleep while a board is being flashed, and counts
/// suspends so a flash that failed because the PC went to sleep anyway can be told
/// apart from one that failed on its own.
/// </summary>
/// <remarks>
/// A power request only holds off <em>idle</em> sleep. Windows does not let anything
/// veto or delay a sleep the user asks for (Start &gt; Sleep, the power button, closing
/// the lid), so callers must still cope with a flash being cut short; see
/// <see cref="SuspendCount"/>. "powercfg /requests" lists the request while it is held.
/// </remarks>
[SupportedOSPlatform("windows")]
public static partial class PowerGuard
{
    static readonly object _sync = new();
    static int _holds;
    static IntPtr _request;
    static IntPtr _reasonText;
    static IntPtr _suspendNotification;
    static long _suspendCount;

    /// <summary>
    /// How many times the PC has started to suspend since the first <see cref="KeepAwake"/>.
    /// Read it before a flash and compare after: a change means the PC slept during it.
    /// </summary>
    public static long SuspendCount => Interlocked.Read(ref _suspendCount);

    /// <summary>Holds off idle sleep until the result is disposed. Calls nest; the request is shared.</summary>
    public static IDisposable KeepAwake()
    {
        lock (_sync)
        {
            RegisterSuspendNotification();
            if (_holds++ == 0) SetRequest();
        }
        return new Hold();
    }

    sealed class Hold : IDisposable
    {
        int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (_sync)
            {
                if (--_holds == 0) ClearRequest();
            }
        }
    }

    static void SetRequest()
    {
        try
        {
            if (_request == IntPtr.Zero)
            {
                // Kept for the life of the process: Windows shows this text in "powercfg /requests".
                if (_reasonText == IntPtr.Zero) _reasonText = Marshal.StringToHGlobalUni("Espmon is flashing firmware to a device");
                var reason = new REASON_CONTEXT
                {
                    Version = POWER_REQUEST_CONTEXT_VERSION,
                    Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                    SimpleReasonString = _reasonText
                };
                var handle = PowerCreateRequest(ref reason);
                if (handle == IntPtr.Zero || handle == INVALID_HANDLE_VALUE)
                {
                    Console.Error.WriteLine($"[Espmon.Service] could not create a power request ({Marshal.GetLastPInvokeError()}); the PC may idle to sleep while flashing.");
                    return;
                }
                _request = handle;
            }
            if (!PowerSetRequest(_request, PowerRequestSystemRequired))
            {
                Console.Error.WriteLine($"[Espmon.Service] could not hold off sleep ({Marshal.GetLastPInvokeError()}); the PC may idle to sleep while flashing.");
            }
        }
        catch (Exception ex)
        {
            // Never let this stop a flash.
            Console.Error.WriteLine($"[Espmon.Service] could not hold off sleep: {ex.Message}");
        }
    }

    static void ClearRequest()
    {
        if (_request == IntPtr.Zero) return;
        try
        {
            PowerClearRequest(_request, PowerRequestSystemRequired);
            CloseHandle(_request);
        }
        catch { }
        _request = IntPtr.Zero;
    }

    // Registered once, on first use, for the life of the process.
    static unsafe void RegisterSuspendNotification()
    {
        if (_suspendNotification != IntPtr.Zero) return;
        try
        {
            var sub = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint>)&PowerCallbackNative,
                Context = IntPtr.Zero
            };
            var rc = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref sub, out var handle);
            if (rc == 0) _suspendNotification = handle;
            else Console.Error.WriteLine($"[Espmon.Service] could not watch for suspend ({rc}).");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Espmon.Service] could not watch for suspend: {ex.Message}");
        }
    }

    // Runs on an OS power-management thread: return promptly and never throw into native code.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    static uint PowerCallbackNative(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type == PBT_APMSUSPEND) Interlocked.Increment(ref _suspendCount);
        }
        catch { }
        return 0;
    }

    #region interop
    const uint POWER_REQUEST_CONTEXT_VERSION = 0;
    const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x1;
    const int PowerRequestSystemRequired = 1;
    const uint DEVICE_NOTIFY_CALLBACK = 0x2;
    const uint PBT_APMSUSPEND = 0x4;
    static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    // REASON_CONTEXT: the union's other member (Detailed) is three pointers' worth,
    // so pad to its size.
    [StructLayout(LayoutKind.Sequential)]
    struct REASON_CONTEXT
    {
        public uint Version;
        public uint Flags;
        public IntPtr SimpleReasonString;
        public IntPtr Reserved1;
        public IntPtr Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(IntPtr powerRequest, int requestType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerClearRequest(IntPtr powerRequest, int requestType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("powrprof.dll", SetLastError = false)]
    private static partial uint PowerRegisterSuspendResumeNotification(
        uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registrationHandle);
    #endregion
}
