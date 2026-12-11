using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace HWKit
{
    // Turbo-aware clock support for Win32Provider.
    //
    // PROCESSOR_POWER_INFORMATION.CurrentMhz does not reflect turbo/boost on most modern
    // CPUs: it tends to sit at or below the base clock. Task Manager instead derives the
    // effective clock from the "% Processor Performance" counter (APERF/MPERF based, so it
    // goes above 100% under turbo) multiplied by the base clock. We do the same here, via
    // PDH, with no driver and no elevation. Works on Intel and AMD.
    //
    // For the boost ceiling (/cpu/{i}/boostclock) we take the highest of:
    //   * the rated base clock (MaxMhz),
    //   * the CPUID leaf 0x16 "maximum frequency" (Intel only; NaN elsewhere),
    //   * the highest effective clock observed on a busy thread since Start.
    // So the value is never below what the gauge is currently showing, and on CPUs with no
    // CPUID answer (AMD) it converges on the real boost clock as soon as something loads
    // the CPU.
    public partial class Win32Provider
    {
        // Ignore effective-clock readings outside this window when tracking the peak; they
        // are counter glitches, not real clocks.
        const float MaxPlausibleMhz = 10000f;
        const double MaxPlausiblePerfPct = 600.0;
        // Only threads at least this busy over the sample interval feed the peak, so idle
        // threads' noisy readings don't.
        const float PeakMinLoadPct = 10f;

        // ---- PDH interop ----
        const uint PDH_FMT_DOUBLE = 0x00000200;
        const uint PDH_FMT_NOCAP100 = 0x00008000;   // without this, values are capped at 100
        const uint PDH_MORE_DATA = 0x800007D2;
        const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
        const uint PDH_CSTATUS_NEW_DATA = 0x00000001;
        const string ProcessorPerformanceCounter = @"\Processor Information(*)\% Processor Performance";

        [StructLayout(LayoutKind.Explicit)]
        private struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double DoubleValue;   // union; 8-aligned after CStatus
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE_ITEM_W
        {
            public nint szName;
            public PDH_FMT_COUNTERVALUE FmtValue;
        }

        [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint PdhOpenQuery(string? dataSource, nint userData, out nint query);

        [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint PdhAddEnglishCounter(nint query, string fullCounterPath, nint userData, out nint counter);

        [LibraryImport("pdh.dll")]
        private static partial uint PdhCollectQueryData(nint query);

        [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
        private static unsafe partial uint PdhGetFormattedCounterArray(
            nint counter, uint format, uint* bufferSize, uint* itemCount, void* itemBuffer);

        [LibraryImport("pdh.dll")]
        private static partial uint PdhCloseQuery(nint query);

        // ---- affinity interop (for per-core CPUID) ----
        [LibraryImport("kernel32.dll")]
        private static partial nint GetCurrentThread();

        [LibraryImport("kernel32.dll")]
        private static partial nuint SetThreadAffinityMask(nint thread, nuint mask);

        // Worker/start thread only.
        nint _pdhQuery;
        nint _pdhPerfCounter;
        byte[]? _pdhBuffer;

        void OpenClockCounters()
        {
            CloseClockCounters();
            try
            {
                if (PdhOpenQuery(null, 0, out var q) != 0) return;
                if (PdhAddEnglishCounter(q, ProcessorPerformanceCounter, 0, out var c) != 0)
                {
                    PdhCloseQuery(q);
                    return;
                }
                // Rate counter: the first collection only establishes a baseline.
                PdhCollectQueryData(q);
                _pdhQuery = q;
                _pdhPerfCounter = c;
            }
            catch
            {
                // pdh.dll missing or the counter set is disabled; fall back to CurrentMhz.
                CloseClockCounters();
            }
        }

        void CloseClockCounters()
        {
            if (_pdhQuery != 0)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
            }
            _pdhQuery = 0;
            _pdhPerfCounter = 0;
            _pdhBuffer = null;
        }

        // Returns "% Processor Performance" per logical processor (group 0), indexed by
        // processor number, NaN where unavailable. Null if the counter isn't available.
        unsafe double[]? ReadProcessorPerformance(int n)
        {
            if (_pdhQuery == 0 || n <= 0) return null;
            try
            {
                if (PdhCollectQueryData(_pdhQuery) != 0) return null;

                const uint fmt = PDH_FMT_DOUBLE | PDH_FMT_NOCAP100;
                uint size = 0, count = 0;
                uint st = PdhGetFormattedCounterArray(_pdhPerfCounter, fmt, &size, &count, null);
                if (st != PDH_MORE_DATA || size == 0) return null;

                if (_pdhBuffer == null || _pdhBuffer.Length < size)
                    _pdhBuffer = new byte[size];

                var result = new double[n];
                Array.Fill(result, double.NaN);

                fixed (byte* buf = _pdhBuffer)
                {
                    st = PdhGetFormattedCounterArray(_pdhPerfCounter, fmt, &size, &count, buf);
                    if (st != 0) return null;

                    var items = (PDH_FMT_COUNTERVALUE_ITEM_W*)buf;
                    for (uint i = 0; i < count; i++)
                    {
                        var item = items[i];
                        uint cs = item.FmtValue.CStatus;
                        if (cs != PDH_CSTATUS_VALID_DATA && cs != PDH_CSTATUS_NEW_DATA) continue;
                        if (item.szName == 0) continue;

                        // Instance names are "group,index", plus "_Total" and "g,_Total".
                        var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)item.szName);
                        int comma = name.IndexOf(',');
                        if (comma <= 0) continue;
                        if (!int.TryParse(name[..comma], out int group) || group != 0) continue;
                        if (!int.TryParse(name[(comma + 1)..], out int idx)) continue;
                        if (idx < 0 || idx >= n) continue;

                        double v = item.FmtValue.DoubleValue;
                        if (double.IsFinite(v) && v >= 0 && v <= MaxPlausiblePerfPct)
                            result[idx] = v;
                    }
                }
                return result;
            }
            catch
            {
                return null;
            }
        }

        // CPUID leaf 0x16 EBX[15:0]: "Processor Maximum Frequency (MHz)". Intel only (AMD
        // doesn't implement the leaf). Run on every group-0 logical processor and take the
        // max, since on hybrid parts the answer can depend on which core type executes it.
        static float ReadCpuidMaxMhz(int procCount)
        {
            try
            {
                if (!X86Base.IsSupported) return float.NaN;
                var (maxLeaf, ebx, ecx, edx) = X86Base.CpuId(0, 0);
                bool intel = ebx == 0x756E6547 && edx == 0x49656E69 && ecx == 0x6C65746E; // "GenuineIntel"
                if (!intel || maxLeaf < 0x16) return float.NaN;

                int best = 0;
                int n = Math.Min(procCount, nint.Size * 8);
                nint thread = GetCurrentThread();
                nuint old = 0;
                bool pinned = false;
                try
                {
                    for (int p = 0; p < n; p++)
                    {
                        nuint prev = SetThreadAffinityMask(thread, (nuint)1 << p);
                        if (prev == 0) continue;            // processor not available to us
                        if (!pinned) { old = prev; pinned = true; }
                        Thread.Yield();                     // make sure we've migrated
                        int mhz = X86Base.CpuId(0x16, 0).Ebx & 0xFFFF;
                        if (mhz > best) best = mhz;
                    }
                }
                finally
                {
                    if (pinned) SetThreadAffinityMask(thread, old);
                }

                if (best == 0)
                {
                    // Couldn't pin; take whatever the current core says.
                    best = X86Base.CpuId(0x16, 0).Ebx & 0xFFFF;
                }
                return best > 0 ? best : float.NaN;
            }
            catch
            {
                return float.NaN;
            }
        }

        // Effective clock for logical processor p: base * %perf/100 when the counter is
        // available, else the (non-turbo-aware) CurrentMhz as before.
        static float EffectiveMhz(int p, PROCESSOR_POWER_INFORMATION[] power, double[]? perfPct)
        {
            if (p < 0 || p >= power.Length) return float.NaN;
            uint baseMhz = power[p].MaxMhz;
            if (perfPct != null && p < perfPct.Length && baseMhz > 0)
            {
                double pct = perfPct[p];
                if (double.IsFinite(pct)) return (float)(baseMhz * pct / 100.0);
            }
            return power[p].CurrentMhz;
        }

        static float MaxIgnoringNaN(float a, float b)
        {
            if (float.IsNaN(a)) return b;
            if (float.IsNaN(b)) return a;
            return a > b ? a : b;
        }
    }
}
