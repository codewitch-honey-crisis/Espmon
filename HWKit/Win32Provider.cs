using Microsoft.Win32.SafeHandles;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace HWKit
{
    // Single native hardware provider covering /cpu, /ram, /disk, and /net (the network
    // half lives in Win32Provider.Net.cs). Replaces the
    // separate CimCpuProvider / CimRamProvider / CimDiskProvider. No CIM/WMI.
    //
    // One background sampler serves CPU, disk, and network; each domain parks on its own
    // idle timer, so accessing one doesn't force refreshes of the others. RAM is read inline
    // (GlobalMemoryStatusEx is sub-microsecond) and needs no worker.
    //
    // Metric conventions:
    //   * "load" means USED percent, consistently for /ram, /disk/{i}, and each volume.
    //   * ram and each disk volume expose the same set: total / free / used / load.
    //   * Attributes with no native equivalent are omitted entirely (physical-disk slot,
    //     spindle speed, and Storage-Spaces allocated size).
    [SupportedOSPlatform("windows")]
    public partial class Win32Provider : HardwareInfoProviderBase
    {
        const long IdleMs = 5000;
        const int SeedIntervalMs = 120; // gap between the two startup CPU samples that seed load

        // RAM scaling kept identical to the former CimRamProvider (values held in KB).
        const float _multiplicand = 1000f;
        const float _divisor = (1024 * 1024);

        readonly object _gate = new();
        readonly AutoResetEvent _wake = new(false);
        readonly ManualResetEventSlim _stop = new(false);

        Thread? _worker;
        volatile bool _started;

        // Per-domain activity timestamps; the worker refreshes a domain only while it's
        // been accessed within IdleMs, and parks when neither has.
        long _cpuLastAccess;
        long _diskLastAccess;

        // CPU state
        int _procCount;
        CpuEntry[]? _cpuEntries;
        CpuCoreEntry[]? _coreEntries;
        SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[]? _prevPerf;
        int[]? _procToPackage;   // logical processor -> package index (group 0 only)

        // Disk state
        PhysicalDiskInfo[]? _disks;     // one per published slot; swapped under _gate
        DiskSlot[]? _diskSlots;         // worker-thread only: identity + I/O counter history
        int _systemDiskSlot = -1;       // slot holding the Windows volume, set at Start

        protected override string GetDisplayName() => "Windows Native Hardware Provider";
        protected override string GetIdentifier() => "win32";
        protected override string GetDescription()
            => "Provides CPU, RAM, disk, and network metrics via native Win32/NT APIs";
        protected override HardwareInfoProviderStatus GetState()
            => _started ? HardwareInfoProviderStatus.Started : HardwareInfoProviderStatus.Stopped;

        void TouchCpu()
        {
            if (!_started) return;
            Volatile.Write(ref _cpuLastAccess, Environment.TickCount64);
            _wake.Set();
        }
        void TouchDisk()
        {
            if (!_started) return;
            Volatile.Write(ref _diskLastAccess, Environment.TickCount64);
            _wake.Set();
        }

        // ========================================================================
        // CPU
        // ========================================================================
        // Per-package. MaxFrequency is static; the rest are aggregates over the
        // package's threads, recomputed each sample. All times are percentages of
        // that package's total elapsed CPU time.
        private struct CpuEntry
        {
            public float MaxFrequency;     // rated base clock (no turbo)
            public float RatedBoost;       // CPUID 0x16 max frequency, NaN if unavailable
            public float PeakFrequency;    // highest effective clock observed on a busy thread
            public float Load;             // busy % == Privileged + User
            public float Idle;
            public float Privileged;      // kernel time with idle removed
            public float User;
            public float Dpc;              // subset of Privileged
            public float Interrupt;        // subset of Privileged
            public float InterruptRate;    // interrupts/sec
            public CpuEntry(float maxFrequency, float ratedBoost)
            {
                MaxFrequency = maxFrequency;
                RatedBoost = ratedBoost;
                PeakFrequency = float.NaN;
                Load = Idle = Privileged = User = Dpc = Interrupt = InterruptRate = float.NaN;
            }
            // Never below base, the rated boost, or anything we've actually seen.
            public readonly float BoostFrequency
                => MaxIgnoringNaN(MaxIgnoringNaN(MaxFrequency, RatedBoost), PeakFrequency);
        }

        private struct CpuCoreEntry
        {
            public int CpuIndex;
            public int ThreadIndex;
            public float Frequency;
            public float Load;             // busy % == Privileged + User
            public float Idle;
            public float Privileged;      // kernel time with idle removed
            public float User;
            public float Dpc;              // subset of Privileged
            public float Interrupt;        // subset of Privileged
            public float InterruptRate;    // interrupts/sec
        }

        sealed class CoreEntryAccessor
        {
            readonly Win32Provider _owner;
            readonly int _index;
            public CoreEntryAccessor(Win32Provider owner, int index)
            {
                ArgumentNullException.ThrowIfNull(owner, nameof(owner));
                _owner = owner;
                _index = index;
            }
            float Read(Func<CpuCoreEntry, float> selector)
            {
                _owner.TouchCpu();
                lock (_owner._gate)
                {
                    var entries = _owner._coreEntries;
                    if (entries == null || _index < 0 || _index >= entries.Length)
                        return float.NaN;
                    return selector(entries[_index]);
                }
            }
            public float Frequency => Read(e => e.Frequency);
            public float Load => Read(e => e.Load);
            public float Idle => Read(e => e.Idle);
            public float Privileged => Read(e => e.Privileged);
            public float User => Read(e => e.User);
            public float Dpc => Read(e => e.Dpc);
            public float Interrupt => Read(e => e.Interrupt);
            public float InterruptRate => Read(e => e.InterruptRate);
        }

        sealed class CpuEntryAccessor
        {
            readonly Win32Provider _owner;
            readonly int _index;
            public CpuEntryAccessor(Win32Provider owner, int index)
            {
                ArgumentNullException.ThrowIfNull(owner, nameof(owner));
                _owner = owner;
                _index = index;
            }
            float Read(Func<CpuEntry, float> selector)
            {
                _owner.TouchCpu();
                lock (_owner._gate)
                {
                    var entries = _owner._cpuEntries;
                    if (entries == null || _index < 0 || _index >= entries.Length)
                        return float.NaN;
                    return selector(entries[_index]);
                }
            }
            public float MaxFrequency => Read(e => e.MaxFrequency);
            public float BoostFrequency => Read(e => e.BoostFrequency);
            public float Load => Read(e => e.Load);
            public float Idle => Read(e => e.Idle);
            public float Privileged => Read(e => e.Privileged);
            public float User => Read(e => e.User);
            public float Dpc => Read(e => e.Dpc);
            public float Interrupt => Read(e => e.Interrupt);
            public float InterruptRate => Read(e => e.InterruptRate);
        }

        const int ProcessorInformation = 11;                   // POWER_INFORMATION_LEVEL
        const int SystemProcessorPerformanceInformation = 8;   // SYSTEM_INFORMATION_CLASS

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
        {
            public long IdleTime;      // 100ns; KernelTime already includes IdleTime
            public long KernelTime;
            public long UserTime;
            public long DpcTime;
            public long InterruptTime;
            public uint InterruptCount;
        }

        [LibraryImport("powrprof.dll")]
        private static unsafe partial uint CallNtPowerInformation(
            int informationLevel, void* inputBuffer, uint inputBufferLength,
            void* outputBuffer, uint outputBufferLength);

        [LibraryImport("ntdll.dll")]
        private static unsafe partial int NtQuerySystemInformation(
            int systemInformationClass, void* systemInformation,
            uint systemInformationLength, uint* returnLength);

        static unsafe PROCESSOR_POWER_INFORMATION[] ReadPowerInfo(int n)
        {
            if (n <= 0) return Array.Empty<PROCESSOR_POWER_INFORMATION>();
            var arr = new PROCESSOR_POWER_INFORMATION[n];
            fixed (PROCESSOR_POWER_INFORMATION* p = arr)
            {
                uint size = (uint)(n * sizeof(PROCESSOR_POWER_INFORMATION));
                uint status = CallNtPowerInformation(ProcessorInformation, null, 0, p, size);
                if (status != 0) return Array.Empty<PROCESSOR_POWER_INFORMATION>();
            }
            return arr;
        }

        // Fills dst[0..n) with per-logical-processor perf records; returns the count
        // actually reported, or 0 on failure. dst is deliberately oversized by the
        // caller so an unexpected stride can't produce STATUS_INFO_LENGTH_MISMATCH.
        static unsafe int ReadPerf(int n, SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[] dst)
        {
            if (n <= 0 || dst.Length == 0) return 0;
            int stride = sizeof(SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION);
            fixed (SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION* p = dst)
            {
                uint ret = 0;
                int status = NtQuerySystemInformation(
                    SystemProcessorPerformanceInformation, p, (uint)(dst.Length * stride), &ret);
                if (status != 0) return 0;
                return Math.Min(n, (int)(ret / (uint)stride));
            }
        }

        // Percent of an interval. NaN when the interval is empty -- there is no data,
        // and 0 would be a lie indistinguishable from a genuinely idle thread.
        static float Pct(long part, long total)
        {
            if (total <= 0) return float.NaN;
            if (part < 0) part = 0;
            double v = 100.0 * part / total;
            return (float)(v > 100.0 ? 100.0 : v);
        }

        static int FirstProcessorOf(CpuTopology.Package pkg)
        {
            int best = int.MaxValue;
            foreach (var a in pkg.Affinities)
            {
                if (a.Group != 0 || a.Mask == 0) continue;
                int bit = System.Numerics.BitOperations.TrailingZeroCount(a.Mask);
                if (bit < best) best = bit;
            }
            return best == int.MaxValue ? -1 : best;
        }

        void SeedCpuStatic()
        {
            _procCount = Environment.ProcessorCount;

            var packages = CpuTopology.GetPackages();
            var power = ReadPowerInfo(_procCount);
            float ratedBoost = ReadCpuidMaxMhz(_procCount);

            var cpuEntries = new CpuEntry[packages.Count];
            for (int pi = 0; pi < packages.Count; pi++)
            {
                int firstProc = FirstProcessorOf(packages[pi]);
                float maxMhz = (firstProc >= 0 && firstProc < power.Length)
                    ? power[firstProc].MaxMhz : float.NaN;
                cpuEntries[pi] = new CpuEntry(maxMhz, ratedBoost);
            }

            // Baseline for the turbo-aware effective clock (rate counter).
            OpenClockCounters();

            // Map each logical processor to its package. Group 0 only, matching the
            // scope of both FirstProcessorOf and SystemProcessorPerformanceInformation.
            var map = new int[_procCount];
            for (int p = 0; p < _procCount; p++)
            {
                map[p] = 0;
                for (int pi = 0; pi < packages.Count; pi++)
                    if (packages[pi].Contains(0, p)) { map[p] = pi; break; }
            }
            _procToPackage = map;

            _prevPerf = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[_procCount * 2];
            ReadPerf(_procCount, _prevPerf);

            lock (_gate) { _cpuEntries = cpuEntries; }
        }

        void RunCpuSample()
        {
            int n = _procCount;
            var power = ReadPowerInfo(n);
            var perfPct = ReadProcessorPerformance(n);   // null -> fall back to CurrentMhz
            var prev = _prevPerf;
            var map = _procToPackage;

            var cur = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[n * 2];
            int reported = ReadPerf(n, cur);

            int count = reported > 0 ? reported : n;
            var list = new CpuCoreEntry[count];

            // Package accumulators, in raw 100ns ticks. Percentages are derived from
            // these sums so a package's threads are weighted by their actual interval.
            int pkgCount = _cpuEntries?.Length ?? 1;
            var aIdle = new long[pkgCount];
            var aKern = new long[pkgCount];   // privileged, idle removed
            var aUser = new long[pkgCount];
            var aDpc = new long[pkgCount];
            var aIntr = new long[pkgCount];
            var aCount = new long[pkgCount];
            var aTotal = new long[pkgCount];
            var aPeak = new float[pkgCount];
            Array.Fill(aPeak, float.NaN);

            for (int p = 0; p < count; p++)
            {
                var e = new CpuCoreEntry
                {
                    CpuIndex = (map != null && p < map.Length) ? map[p] : 0,
                    ThreadIndex = p,
                    Frequency = EffectiveMhz(p, power, perfPct),
                    Load = float.NaN,
                    Idle = float.NaN,
                    Privileged = float.NaN,
                    User = float.NaN,
                    Dpc = float.NaN,
                    Interrupt = float.NaN,
                    InterruptRate = float.NaN,
                };

                if (prev != null && p < prev.Length && reported > 0)
                {
                    long dIdle = cur[p].IdleTime - prev[p].IdleTime;
                    long dKernel = cur[p].KernelTime - prev[p].KernelTime;  // includes idle
                    long dUser = cur[p].UserTime - prev[p].UserTime;
                    long dDpc = cur[p].DpcTime - prev[p].DpcTime;
                    long dIntr = cur[p].InterruptTime - prev[p].InterruptTime;
                    uint dCount = unchecked(cur[p].InterruptCount - prev[p].InterruptCount);

                    long total = dKernel + dUser;
                    long priv = dKernel - dIdle;    // kernel with idle taken out
                    if (priv < 0) priv = 0;

                    e.Idle = Pct(dIdle, total);
                    e.Privileged = Pct(priv, total);
                    e.User = Pct(dUser, total);
                    e.Dpc = Pct(dDpc, total);
                    e.Interrupt = Pct(dIntr, total);
                    e.Load = Pct(priv + dUser, total);   // == total - dIdle

                    // total ticks are wall time for this thread, so seconds fall out of it
                    // and we need no separate clock.
                    e.InterruptRate = total > 0
                        ? (float)(dCount / (total / 10_000_000.0))
                        : float.NaN;

                    int k = e.CpuIndex;
                    if (k >= 0 && k < pkgCount && total > 0)
                    {
                        aIdle[k] += dIdle;
                        aKern[k] += priv;
                        aUser[k] += dUser;
                        aDpc[k] += dDpc;
                        aIntr[k] += dIntr;
                        aCount[k] += dCount;
                        aTotal[k] += total;

                        // Peak tracking: only from threads busy enough for the reading
                        // to mean something.
                        float f = e.Frequency;
                        if (e.Load >= PeakMinLoadPct && float.IsFinite(f)
                            && f > 0 && f <= MaxPlausibleMhz)
                            aPeak[k] = MaxIgnoringNaN(aPeak[k], f);
                    }
                }

                list[p] = e;
            }

            if (reported > 0) _prevPerf = cur;

            lock (_gate)
            {
                if (_coreEntries == null || _coreEntries.Length != list.Length)
                    _coreEntries = new CpuCoreEntry[list.Length];
                Array.Copy(list, _coreEntries, list.Length);

                var cpus = _cpuEntries;
                if (cpus != null)
                {
                    for (int k = 0; k < cpus.Length && k < pkgCount; k++)
                    {
                        long t = aTotal[k];
                        cpus[k].Idle = Pct(aIdle[k], t);
                        cpus[k].Privileged = Pct(aKern[k], t);
                        cpus[k].User = Pct(aUser[k], t);
                        cpus[k].Dpc = Pct(aDpc[k], t);
                        cpus[k].Interrupt = Pct(aIntr[k], t);
                        cpus[k].Load = Pct(aKern[k] + aUser[k], t);
                        cpus[k].InterruptRate = t > 0
                            ? (float)(aCount[k] / (t / 10_000_000.0))
                            : float.NaN;
                        cpus[k].PeakFrequency = MaxIgnoringNaN(cpus[k].PeakFrequency, aPeak[k]);
                    }
                }
            }
        }

        // ========================================================================
        // RAM (inline, no worker)
        // ========================================================================
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        // KB values so the published-value arithmetic matches the former CimRamProvider.
        private static bool ReadKb(out float totalKb, out float freeKb, out float freeVirtualKb)
        {
            var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref m))
            {
                totalKb = freeKb = freeVirtualKb = float.NaN;
                return false;
            }
            totalKb = m.ullTotalPhys / 1024f;
            freeKb = m.ullAvailPhys / 1024f;
            freeVirtualKb = m.ullAvailPageFile / 1024f;
            return true;
        }

        private float SafeTotal
        {
            get
            {
                if (!_started || !ReadKb(out var total, out _, out _)) return float.NaN;
                return total * _multiplicand / _divisor;
            }
        }
        private float SafeFree
        {
            get
            {
                if (!_started || !ReadKb(out _, out var free, out _)) return float.NaN;
                return free * _multiplicand / _divisor;
            }
        }
        private float SafeUsed
        {
            get
            {
                if (!_started || !ReadKb(out var total, out var free, out _)) return float.NaN;
                return (total - free) * _multiplicand / _divisor;
            }
        }
        private float SafeFreeVirtual
        {
            get
            {
                if (!_started || !ReadKb(out _, out _, out var freeVirtual)) return float.NaN;
                return freeVirtual * _multiplicand / _divisor;
            }
        }
        private float SafeLoad // used %
        {
            get
            {
                if (!_started || !ReadKb(out var total, out var free, out _)) return float.NaN;
                if (total <= 0) return float.NaN;
                return 100 - ((float)Math.Round(free * 100 / total));
            }
        }

        // ========================================================================
        // DISK
        // ========================================================================
        class PhysicalDiskInfo
        {
            // False when the drive that owned this slot at Start can't be found; every
            // value then reads NaN rather than showing some other drive's numbers.
            public bool Present { get; set; } = true;
            // Throughput in MB/s (1024*1024, same scale as the disk sizes), operations
            // per second, and active time %. NaN until two samples exist.
            public float ReadRate { get; set; } = float.NaN;
            public float WriteRate { get; set; } = float.NaN;
            public float ReadOps { get; set; } = float.NaN;
            public float WriteOps { get; set; } = float.NaN;
            public float Active { get; set; } = float.NaN;
            // Highest ReadRate / WriteRate seen since Start.
            public float ReadPeak { get; set; } = float.NaN;
            public float WritePeak { get; set; } = float.NaN;
            public ulong Size { get; set; }
            public ushort? HealthStatus { get; set; }
            public ushort? MediaType { get; set; }
            public ulong? PhysicalSectorSize { get; set; }
            public ulong? LogicalSectorSize { get; set; }
            public VolumeInfo[] Volumes { get; set; } = Array.Empty<VolumeInfo>();
        }

        class VolumeInfo
        {
            public ulong Size { get; set; }
            public ulong SizeRemaining { get; set; }
        }

        sealed class DiskAccessor
        {
            // Pass as the index to follow whichever slot holds the system drive.
            public const int SystemSlot = -2;
            readonly Win32Provider _owner;
            readonly int _index;
            public DiskAccessor(Win32Provider owner, int index)
            {
                ArgumentNullException.ThrowIfNull(owner, nameof(owner));
                _owner = owner;
                _index = index;
            }
            static float ValueOrNaN<T>(T? value)
            {
                if (value == null) return float.NaN;
                try { return Convert.ToSingle(value); } catch { return float.NaN; }
            }
            static float ValueOrZero<T>(T? value)
            {
                if (value == null) return 0f;
                try { return Convert.ToSingle(value); } catch { return 0f; }
            }
            float Read(Func<PhysicalDiskInfo, float> selector)
            {
                _owner.TouchDisk();
                lock (_owner._gate)
                {
                    var entries = _owner._disks;
                    int index = _index == SystemSlot ? _owner._systemDiskSlot : _index;
                    if (entries == null || index < 0 || index >= entries.Length)
                        return float.NaN;
                    if (!entries[index].Present) return float.NaN;
                    try { return selector(entries[index]); } catch { return float.NaN; }
                }
            }
            public float Load => Read(d => // used %
            {
                double totalSize = 0, totalRemaining = 0;
                for (int i = 0; i < d.Volumes.Length; i++)
                {
                    var v = d.Volumes[i];
                    if (v == null) continue;
                    totalSize += v.Size;
                    totalRemaining += v.SizeRemaining;
                }
                if (totalSize <= 0) return float.NaN;
                return (float)((1.0 - (totalRemaining / totalSize)) * 100.0);
            });
            public float Health => Read(d => ValueOrNaN(d.HealthStatus));
            public float Type => Read(d => ValueOrNaN(d.MediaType));
            public float Size => Read(d => ValueOrZero(d.Size) / (1024.0f * 1024.0f));
            public float PhysicalSectorSize => Read(d => ValueOrNaN(d.PhysicalSectorSize)); // bytes
            public float LogicalSectorSize => Read(d => ValueOrNaN(d.LogicalSectorSize)); // bytes
            public float ReadRate => Read(d => d.ReadRate);
            public float WriteRate => Read(d => d.WriteRate);
            public float ReadOps => Read(d => d.ReadOps);
            public float WriteOps => Read(d => d.WriteOps);
            public float Active => Read(d => d.Active);
            public float ReadPeak => Read(d => d.ReadPeak);
            public float WritePeak => Read(d => d.WritePeak);
        }

        sealed class VolumeAccessor
        {
            readonly Win32Provider _owner;
            readonly int _diskIndex;
            readonly int _volumeIndex;
            public VolumeAccessor(Win32Provider owner, int diskIndex, int volumeIndex)
            {
                ArgumentNullException.ThrowIfNull(owner, nameof(owner));
                _owner = owner;
                _diskIndex = diskIndex;
                _volumeIndex = volumeIndex;
            }
            float Read(Func<VolumeInfo, float> selector)
            {
                _owner.TouchDisk();
                lock (_owner._gate)
                {
                    var entries = _owner._disks;
                    if (entries == null || _diskIndex < 0 || _diskIndex >= entries.Length)
                        return float.NaN;
                    var vols = entries[_diskIndex].Volumes;
                    if (vols == null || _volumeIndex < 0 || _volumeIndex >= vols.Length)
                        return float.NaN;
                    var v = vols[_volumeIndex];
                    if (v == null) return float.NaN;
                    try { return selector(v); } catch { return float.NaN; }
                }
            }
            public float Total => Read(v => v.Size / (1024.0f * 1024.0f));
            public float Free => Read(v => v.SizeRemaining / (1024.0f * 1024.0f));
            public float Used => Read(v => (v.Size - v.SizeRemaining) / (1024.0f * 1024.0f));
            public float Load => Read(v => // used %
                v.Size > 0 ? (1f - (float)v.SizeRemaining / v.Size) * 100f : float.NaN);
        }

        const uint FILE_SHARE_READ = 0x1;
        const uint FILE_SHARE_WRITE = 0x2;
        const uint OPEN_EXISTING = 3;
        const int MAX_PHYSICAL_DRIVE = 64;

        const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        const uint IOCTL_STORAGE_PREDICT_FAILURE = 0x002D1100;
        const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

        const int StorageAccessAlignmentProperty = 6;
        const int StorageDeviceSeekPenaltyProperty = 7;
        const int PropertyStandardQuery = 0;

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode,
            void* lpInBuffer, uint nInBufferSize, void* lpOutBuffer, uint nOutBufferSize,
            uint* lpBytesReturned, IntPtr lpOverlapped);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static unsafe partial IntPtr FindFirstVolumeW(char* lpszVolumeName, uint cchBufferLength);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool FindNextVolumeW(IntPtr hFindVolume, char* lpszVolumeName, uint cchBufferLength);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool FindVolumeClose(IntPtr hFindVolume);

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool GetVolumePathNamesForVolumeNameW(
            string lpszVolumeName, char* lpszVolumePathNames, uint cchBufferLength, uint* lpcchReturnLength);

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool GetDiskFreeSpaceExW(
            string lpDirectoryName, ulong* lpFreeBytesAvailableToCaller,
            ulong* lpTotalNumberOfBytes, ulong* lpTotalNumberOfFreeBytes);

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_PROPERTY_QUERY
        {
            public int PropertyId;
            public int QueryType;
            public byte AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR
        {
            public uint Version;
            public uint Size;
            public uint BytesPerCacheLine;
            public uint BytesOffsetForCacheAlignment;
            public uint BytesPerLogicalSector;
            public uint BytesPerPhysicalSector;
        }

        static SafeFileHandle OpenDevice(string path)
            => CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

        static unsafe bool TryGetDiskLength(SafeFileHandle h, out ulong length)
        {
            length = 0;
            long len;
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_DISK_GET_LENGTH_INFO, null, 0, &len, 8, &ret, IntPtr.Zero);
            if (ok) length = (ulong)len;
            return ok;
        }

        static unsafe bool TryGetSectorSizes(SafeFileHandle h, out ulong logical, out ulong physical)
        {
            logical = physical = 0;
            var q = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageAccessAlignmentProperty,
                QueryType = PropertyStandardQuery
            };
            STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR d;
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY,
                &q, (uint)sizeof(STORAGE_PROPERTY_QUERY),
                &d, (uint)sizeof(STORAGE_ACCESS_ALIGNMENT_DESCRIPTOR), &ret, IntPtr.Zero);
            if (!ok) return false;
            logical = d.BytesPerLogicalSector;
            physical = d.BytesPerPhysicalSector;
            return true;
        }

        // MediaType: 3 = HDD, 4 = SSD, derived from seek penalty (NVMe reports as SSD).
        static unsafe bool TryGetMediaType(SafeFileHandle h, out ushort mediaType)
        {
            mediaType = 0;
            var q = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageDeviceSeekPenaltyProperty,
                QueryType = PropertyStandardQuery
            };
            byte* outBuf = stackalloc byte[16]; // Version(4) Size(4) IncursSeekPenalty(BOOLEAN @8)
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY,
                &q, (uint)sizeof(STORAGE_PROPERTY_QUERY), outBuf, 16, &ret, IntPtr.Zero);
            if (!ok || ret < 9) return false;
            bool incursSeekPenalty = outBuf[8] != 0;
            mediaType = (ushort)(incursSeekPenalty ? 3 : 4);
            return true;
        }

        // Binary health via predict-failure: 0 = Healthy, 2 = Unhealthy; false (-> NaN)
        // when the device doesn't support the IOCTL.
        static unsafe bool TryGetHealth(SafeFileHandle h, out ushort health)
        {
            health = 0;
            byte* outBuf = stackalloc byte[516]; // DWORD PredictFailure; BYTE VendorSpecific[512]
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_PREDICT_FAILURE,
                null, 0, outBuf, 516, &ret, IntPtr.Zero);
            if (!ok || ret < 4) return false;
            uint predictFailure = *(uint*)outBuf;
            health = (ushort)(predictFailure != 0 ? 2 : 0);
            return true;
        }

        const uint IOCTL_DISK_PERFORMANCE = 0x00070020; // FILE_ANY_ACCESS, so the 0-access handle works
        const int StorageDeviceProperty = 0;

        // Cumulative counters from the partition manager (DISK_PERFORMANCE). All times
        // are 100ns units. Requires disk performance counters to be enabled, which is
        // the default on Windows 8 and later ("diskperf -y" if not).
        private struct DiskPerf
        {
            public long BytesRead;
            public long BytesWritten;
            public long IdleTime;
            public long QueryTime;
            public uint ReadCount;
            public uint WriteCount;
        }

        static unsafe bool TryGetDiskPerformance(SafeFileHandle h, out DiskPerf perf)
        {
            perf = default;
            // DISK_PERFORMANCE is 88 bytes; read by offset like the other descriptors here.
            byte* buf = stackalloc byte[128];
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_DISK_PERFORMANCE, null, 0, buf, 128, &ret, IntPtr.Zero);
            if (!ok || ret < 64) return false;
            perf.BytesRead = *(long*)(buf + 0);
            perf.BytesWritten = *(long*)(buf + 8);
            // ReadTime @16, WriteTime @24 unused
            perf.IdleTime = *(long*)(buf + 32);
            perf.ReadCount = *(uint*)(buf + 40);
            perf.WriteCount = *(uint*)(buf + 44);
            // QueueDepth @48, SplitCount @52
            perf.QueryTime = *(long*)(buf + 56);
            return true;
        }

        static unsafe string ReadDescriptorString(byte* buf, uint length, uint offset)
        {
            if (offset == 0 || offset >= length) return "";
            int end = (int)offset;
            while (end < length && buf[end] != 0) end++;
            return System.Text.Encoding.ASCII.GetString(buf + offset, end - (int)offset).Trim();
        }

        // Vendor|product|serial from STORAGE_DEVICE_DESCRIPTOR. Used only to recognise
        // the same drive across refreshes, never published.
        static unsafe bool TryGetIdentity(SafeFileHandle h, out string identity)
        {
            identity = "";
            var q = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageDeviceProperty,
                QueryType = PropertyStandardQuery
            };
            const uint cap = 1024;
            byte* buf = stackalloc byte[(int)cap];
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY,
                &q, (uint)sizeof(STORAGE_PROPERTY_QUERY), buf, cap, &ret, IntPtr.Zero);
            if (!ok || ret < 28) return false;
            string vendor = ReadDescriptorString(buf, ret, *(uint*)(buf + 12));
            string product = ReadDescriptorString(buf, ret, *(uint*)(buf + 16));
            string serial = ReadDescriptorString(buf, ret, *(uint*)(buf + 24));
            identity = $"{vendor}|{product}|{serial}";
            return true;
        }

        static unsafe uint[] GetVolumeDiskNumbers(string volumeGuidPath)
        {
            string dev = volumeGuidPath.TrimEnd('\\');
            using SafeFileHandle h = OpenDevice(dev);
            if (h.IsInvalid) return Array.Empty<uint>();

            byte* buf = stackalloc byte[8 + 24 * 32]; // up to 32 DISK_EXTENTs (24 bytes each)
            uint ret;
            bool ok = DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                null, 0, buf, (uint)(8 + 24 * 32), &ret, IntPtr.Zero);
            if (!ok || ret < 8) return Array.Empty<uint>();

            uint count = *(uint*)buf;
            if (count == 0) return Array.Empty<uint>();
            if (count > 32) count = 32;

            var nums = new uint[count];
            for (int e = 0; e < count; e++)
                nums[e] = *(uint*)(buf + 8 + e * 24); // DiskNumber is first field of each extent
            return nums;
        }

        static unsafe string ReadVolumeName(char* buf) => new string(buf);

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool GetVolumeNameForVolumeMountPointW(
            string lpszVolumeMountPoint, char* lpszVolumeName, uint cchBufferLength);

        // PhysicalDrive number holding the Windows volume (its first extent), or null.
        static unsafe uint? GetSystemDiskNumber()
        {
            string? root = System.IO.Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrEmpty(root)) return null;
            if (!root.EndsWith('\\')) root += "\\";
            const int cap = 260;
            char* buf = stackalloc char[cap];
            if (!GetVolumeNameForVolumeMountPointW(root, buf, cap)) return null;
            var numbers = GetVolumeDiskNumbers(new string(buf));
            return numbers.Length > 0 ? numbers[0] : null;
        }

        private struct VolumeRec
        {
            public uint[] DiskNumbers;
            public ulong Size;
            public ulong SizeRemaining;
        }

        static unsafe List<VolumeRec> EnumerateVolumes()
        {
            var vols = new List<VolumeRec>();

            // Buffers allocated once and reused; stackalloc lives for the whole method frame.
            const int cap = 260;
            char* nameBuf = stackalloc char[cap];
            char* pathBuf = stackalloc char[cap];

            IntPtr find = FindFirstVolumeW(nameBuf, cap);
            if (find == new IntPtr(-1)) return vols;

            try
            {
                do
                {
                    string volumeGuidPath = ReadVolumeName(nameBuf);

                    uint pathLen = 0;
                    if (!GetVolumePathNamesForVolumeNameW(volumeGuidPath, pathBuf, cap, &pathLen))
                        continue;

                    string root = new string(pathBuf); // first mount point
                    if (string.IsNullOrEmpty(root))
                        continue;

                    ulong total = 0, free = 0;
                    if (!GetDiskFreeSpaceExW(root, null, &total, &free) || total == 0)
                        continue;

                    var diskNumbers = GetVolumeDiskNumbers(volumeGuidPath);
                    if (diskNumbers.Length == 0)
                        continue;

                    vols.Add(new VolumeRec { DiskNumbers = diskNumbers, Size = total, SizeRemaining = free });
                }
                while (FindNextVolumeW(find, nameBuf, cap));
            }
            finally
            {
                FindVolumeClose(find);
            }

            return vols;
        }

        // A published /disk/{i} slot. Slots are fixed at Start, in PhysicalDriveN order.
        // Each refresh matches the drives currently present back to their slots by
        // identity, so a slot keeps following its own drive even if Windows renumbers
        // PhysicalDriveN after a removable drive comes or goes, and a slot whose drive
        // has disappeared reads NaN instead of quietly showing a different drive.
        sealed class DiskSlot
        {
            public string Identity = "";
            public uint DiskNumber;
            public bool HasPrev;
            public DiskPerf Prev;
            public float ReadPeak = float.NaN;
            public float WritePeak = float.NaN;
        }

        const float BytesPerMB = 1024f * 1024f;
        // Samples shorter than this don't feed the peaks: the 120ms seed sample at Start
        // would otherwise record short bursts that a 1s sample can never reach.
        const long MinPeakIntervalTicks = 5_000_000; // 500ms in 100ns units

        static float MaxOrNaN(float peak, float value)
            => float.IsNaN(peak) ? value : (float.IsNaN(value) ? peak : Math.Max(peak, value));

        static void ApplyPerf(DiskSlot slot, PhysicalDiskInfo info, bool hasPerf, in DiskPerf cur)
        {
            if (!hasPerf)
            {
                slot.HasPrev = false;
                return;
            }
            if (slot.HasPrev)
            {
                var prev = slot.Prev;
                long dt = cur.QueryTime - prev.QueryTime;
                long dRead = cur.BytesRead - prev.BytesRead;
                long dWrite = cur.BytesWritten - prev.BytesWritten;
                // A counter going backwards means the device was reset; skip one sample.
                if (dt > 0 && dRead >= 0 && dWrite >= 0)
                {
                    double sec = dt / 10_000_000.0;
                    info.ReadRate = (float)(dRead / sec / BytesPerMB);
                    info.WriteRate = (float)(dWrite / sec / BytesPerMB);
                    info.ReadOps = (float)(unchecked(cur.ReadCount - prev.ReadCount) / sec);
                    info.WriteOps = (float)(unchecked(cur.WriteCount - prev.WriteCount) / sec);
                    double idle = (double)(cur.IdleTime - prev.IdleTime) / dt;
                    info.Active = (float)Math.Clamp(100.0 * (1.0 - idle), 0.0, 100.0);
                    if (dt >= MinPeakIntervalTicks)
                    {
                        slot.ReadPeak = MaxOrNaN(slot.ReadPeak, info.ReadRate);
                        slot.WritePeak = MaxOrNaN(slot.WritePeak, info.WriteRate);
                    }
                }
            }
            slot.Prev = cur;
            slot.HasPrev = true;
        }

        void RunDiskQuery(bool initial = false)
        {
            var volumes = EnumerateVolumes();

            var result = new List<PhysicalDiskInfo>();
            var numbers = new List<uint>();
            var identities = new List<string>();
            var perfs = new List<(bool Ok, DiskPerf Perf)>();
            var diskNumberToIndex = new Dictionary<uint, int>();

            for (uint n = 0; n < MAX_PHYSICAL_DRIVE; n++)
            {
                using SafeFileHandle h = OpenDevice($@"\\.\PhysicalDrive{n}");
                if (h.IsInvalid) continue;

                var info = new PhysicalDiskInfo();

                if (TryGetDiskLength(h, out var size))
                    info.Size = size;
                if (TryGetSectorSizes(h, out var logical, out var physical))
                {
                    info.LogicalSectorSize = logical;
                    info.PhysicalSectorSize = physical;
                }
                if (TryGetMediaType(h, out var media))
                    info.MediaType = media;
                if (TryGetHealth(h, out var health))
                    info.HealthStatus = health;

                // Size is part of the identity so drives with no serial number (some
                // USB bridges) still have a fair chance of being told apart.
                TryGetIdentity(h, out var identity);
                bool perfOk = TryGetDiskPerformance(h, out var perf);

                diskNumberToIndex[n] = result.Count;
                result.Add(info);
                numbers.Add(n);
                identities.Add($"{identity}|{info.Size}");
                perfs.Add((perfOk, perf));
            }

            foreach (var vr in volumes)
            {
                foreach (var dn in vr.DiskNumbers)
                {
                    if (!diskNumberToIndex.TryGetValue(dn, out int idx)) continue;
                    var disk = result[idx];
                    var grown = new VolumeInfo[disk.Volumes.Length + 1];
                    disk.Volumes.CopyTo(grown, 0);
                    grown[disk.Volumes.Length] = new VolumeInfo { Size = vr.Size, SizeRemaining = vr.SizeRemaining };
                    disk.Volumes = grown;
                }
            }

            DiskSlot[]? slots;
            if (initial)
            {
                slots = new DiskSlot[result.Count];
                for (int i = 0; i < slots.Length; i++)
                    slots[i] = new DiskSlot { Identity = identities[i], DiskNumber = numbers[i] };
                _diskSlots = slots;

                int systemSlot = -1;
                uint? systemDisk = null;
                try { systemDisk = GetSystemDiskNumber(); } catch { }
                if (systemDisk != null)
                    systemSlot = numbers.IndexOf(systemDisk.Value);
                lock (_gate) { _systemDiskSlot = systemSlot; }
            }
            else
            {
                slots = _diskSlots;
                if (slots == null) return;
            }

            // Match each slot to a drive found this pass: same identity at the same
            // PhysicalDrive number first, then same identity anywhere.
            var arr = new PhysicalDiskInfo[slots.Length];
            var claimed = new bool[result.Count];
            for (int s = 0; s < slots.Length; s++)
            {
                var slot = slots[s];
                int match = -1;
                for (int f = 0; f < result.Count && match < 0; f++)
                    if (!claimed[f] && numbers[f] == slot.DiskNumber && identities[f] == slot.Identity)
                        match = f;
                for (int f = 0; f < result.Count && match < 0; f++)
                    if (!claimed[f] && identities[f] == slot.Identity)
                        match = f;

                if (match < 0)
                {
                    slot.HasPrev = false;
                    arr[s] = new PhysicalDiskInfo { Present = false };
                    continue;
                }
                claimed[match] = true;

                if (slot.DiskNumber != numbers[match])
                {
                    // Counters belong to the old device object; start the delta over.
                    slot.DiskNumber = numbers[match];
                    slot.HasPrev = false;
                }

                var info = result[match];
                ApplyPerf(slot, info, perfs[match].Ok, perfs[match].Perf);
                info.ReadPeak = slot.ReadPeak;
                info.WritePeak = slot.WritePeak;
                arr[s] = info;
            }

            lock (_gate) { _disks = arr; }
        }

        // ========================================================================
        // Shared lifecycle
        // ========================================================================
        void Worker()
        {
            while (_started)
            {
                _wake.WaitOne();
                while (_started)
                {
                    long now = Environment.TickCount64;
                    bool cpuActive = now - Volatile.Read(ref _cpuLastAccess) < IdleMs;
                    bool diskActive = now - Volatile.Read(ref _diskLastAccess) < IdleMs;
                    bool netActive = now - Volatile.Read(ref _netLastAccess) < IdleMs;
                    if (!cpuActive && !diskActive && !netActive) break; // park

                    if (cpuActive) { try { RunCpuSample(); } catch { } }
                    if (diskActive) { try { RunDiskQuery(); } catch { } }
                    if (netActive) { try { RunNetSample(); } catch { } }

                    if (_stop.Wait(1000)) break;
                }
            }
        }

        protected override void OnStart()
        {
            if (_started) return;

            _stop.Reset();
            _started = true;

            // CPU and disk: baseline, then a second sample after a short interval so
            // load and disk rates are real at once. The initial disk pass also fixes
            // the set of published disk slots.
            SeedCpuStatic();
            RunDiskQuery(initial: true);
            try { RunNetSample(initial: true); } catch { }
            Thread.Sleep(SeedIntervalMs);
            RunCpuSample();
            RunDiskQuery();
            try { RunNetSample(); } catch { }

            // No accessor activity yet -> stay parked until something reads.
            Volatile.Write(ref _cpuLastAccess, 0);
            Volatile.Write(ref _diskLastAccess, 0);
            Volatile.Write(ref _netLastAccess, 0);

            // ---- publish CPU ----
            var cpuSnapshot = _cpuEntries;
            if (cpuSnapshot != null)
            {
                for (int i = 0; i < cpuSnapshot.Length; i++)
                {
                    var acc = new CpuEntryAccessor(this, i);
                    Publish($"/cpu/{i}/maxclock", "MHz", new Func<float>(() => acc.MaxFrequency));
                    Publish($"/cpu/{i}/boostclock", "MHz", new Func<float>(() => acc.BoostFrequency));
                    Publish($"/cpu/{i}/load", "%", new Func<float>(() => acc.Load));
                    Publish($"/cpu/{i}/idle", "%", new Func<float>(() => acc.Idle));
                    Publish($"/cpu/{i}/privileged", "%", new Func<float>(() => acc.Privileged));
                    Publish($"/cpu/{i}/user", "%", new Func<float>(() => acc.User));
                    Publish($"/cpu/{i}/dpc", "%", new Func<float>(() => acc.Dpc));
                    Publish($"/cpu/{i}/interrupt", "%", new Func<float>(() => acc.Interrupt));
                    Publish($"/cpu/{i}/interrupts", "/s", new Func<float>(() => acc.InterruptRate));
                }
            }
            var coreSnapshot = _coreEntries;
            if (coreSnapshot != null)
            {
                for (int i = 0; i < coreSnapshot.Length; i++)
                {
                    CpuCoreEntry entry = coreSnapshot[i];
                    var acc = new CoreEntryAccessor(this, i);
                    string b = $"/cpu/{entry.CpuIndex}/thread/{entry.ThreadIndex}";
                    Publish($"{b}/clock", "MHz", new Func<float>(() => acc.Frequency));
                    Publish($"{b}/load", "%", new Func<float>(() => acc.Load));
                    Publish($"{b}/idle", "%", new Func<float>(() => acc.Idle));
                    Publish($"{b}/privileged", "%", new Func<float>(() => acc.Privileged));
                    Publish($"{b}/user", "%", new Func<float>(() => acc.User));
                    Publish($"{b}/dpc", "%", new Func<float>(() => acc.Dpc));
                    Publish($"{b}/interrupt", "%", new Func<float>(() => acc.Interrupt));
                    Publish($"{b}/interrupts", "/s", new Func<float>(() => acc.InterruptRate));
                }
            }

            // ---- publish RAM ----
            Publish("/ram/total", "MB", new Func<float>(() => SafeTotal));
            Publish("/ram/free", "MB", new Func<float>(() => SafeFree));
            Publish("/ram/used", "MB", new Func<float>(() => SafeUsed));
            Publish("/ram/free/virtual", "MB", new Func<float>(() => SafeFreeVirtual));
            Publish("/ram/load", "%", new Func<float>(() => SafeLoad));

            // ---- publish DISK ----
            var disks = _disks;
            if (disks != null)
            {
                // /disk/system mirrors the slot holding the Windows volume. It isn't
                // numeric, so the '/disk/[0-9]+/' patterns never count it twice.
                if (_systemDiskSlot >= 0)
                    PublishDisk("system", new DiskAccessor(this, DiskAccessor.SystemSlot));

                for (int i = 0; i < disks.Length; i++)
                {
                    PublishDisk(i.ToString(System.Globalization.CultureInfo.InvariantCulture), new DiskAccessor(this, i));

                    var vols = disks[i].Volumes;
                    for (int j = 0; j < vols.Length; j++)
                    {
                        var vacc = new VolumeAccessor(this, i, j);
                        Publish($"/disk/{i}/volume/{j}/total", "MB", new Func<float>(() => vacc.Total));
                        Publish($"/disk/{i}/volume/{j}/free", "MB", new Func<float>(() => vacc.Free));
                        Publish($"/disk/{i}/volume/{j}/used", "MB", new Func<float>(() => vacc.Used));
                        Publish($"/disk/{i}/volume/{j}/load", "%", new Func<float>(() => vacc.Load));
                    }
                }
            }

            // ---- publish NET ----
            PublishNet();

            _worker = new Thread(Worker) { IsBackground = true, Name = "win32_hw_refresh" };
            _worker.Start();
        }

        void PublishDisk(string name, DiskAccessor acc)
        {
            string b = $"/disk/{name}";
            Publish($"{b}/health", "STAT", new Func<float>(() => acc.Health));
            Publish($"{b}/type", "", new Func<float>(() => acc.Type));
            Publish($"{b}/load", "%", new Func<float>(() => acc.Load));
            Publish($"{b}/total", "MB", new Func<float>(() => acc.Size));
            Publish($"{b}/sector_size", "bytes", new Func<float>(() => acc.PhysicalSectorSize));
            Publish($"{b}/logical_sector_size", "bytes", new Func<float>(() => acc.LogicalSectorSize));
            Publish($"{b}/read", "MB/s", new Func<float>(() => acc.ReadRate));
            Publish($"{b}/write", "MB/s", new Func<float>(() => acc.WriteRate));
            Publish($"{b}/read/peak", "MB/s", new Func<float>(() => acc.ReadPeak));
            Publish($"{b}/write/peak", "MB/s", new Func<float>(() => acc.WritePeak));
            Publish($"{b}/reads", "/s", new Func<float>(() => acc.ReadOps));
            Publish($"{b}/writes", "/s", new Func<float>(() => acc.WriteOps));
            Publish($"{b}/active", "%", new Func<float>(() => acc.Active));
        }

        protected override void OnStop()
        {
            if (!_started) return;
            _started = false;
            _stop.Set();
            _wake.Set();
            _worker?.Join();
            _worker = null;

            lock (_gate)
            {
                _cpuEntries = null;
                _coreEntries = null;
                _prevPerf = null;
                _procToPackage = null;
                _disks = null;
                CloseClockCounters();
                _systemDiskSlot = -1;
            }
            _diskSlots = null;
            ClearNet();
        }

        private static readonly object _allThreadClocksKey = new object();
        // Suggestion table. Each row gets a fresh identity object as its key; the
        // expression is looked up by that identity in ApplySuggestion. Add a row here
        // and both overrides pick it up -- there is no second place to edit.
        sealed record SuggestionDef(object Key, string Title, string Description, string Expression, string? Category);

        static readonly SuggestionDef[] _suggestionDefs = BuildSuggestions();
        static readonly HardwareInfoSuggestion[] _suggestionList =
            Array.ConvertAll(_suggestionDefs, d => new HardwareInfoSuggestion(d.Key, d.Title, d.Description,d.Category));

        static SuggestionDef[] BuildSuggestions()
        {
            static SuggestionDef D(string? cat, string title, string desc, string expr)
                => new(new object(), title, desc, expr, cat);

            return
            [
                // ---- CPU: per-package ----
                D("CPU","CPU loads",
                  "Retrieves the overall load for each CPU as a percentage, aggregated across its threads",
                  "'^/win32/cpu/[0-9]+/load$'"),
                D("CPU","CPU idle time",
                  "Retrieves the proportion of time each CPU spent idle as a percentage",
                  "'^/win32/cpu/[0-9]+/idle$'"),
                D("CPU","CPU privileged time",
                  "Retrieves the proportion of time each CPU spent in kernel mode as a percentage",
                  "'^/win32/cpu/[0-9]+/privileged$'"),
                D("CPU","CPU user time",
                  "Retrieves the proportion of time each CPU spent in user mode as a percentage",
                  "'^/win32/cpu/[0-9]+/user$'"),
                D("CPU","CPU DPC time",
                  "Retrieves the proportion of time each CPU spent servicing deferred procedure calls as a percentage, a subset of privileged time",
                  "'^/win32/cpu/[0-9]+/dpc$'"),
                D("CPU","CPU interrupt time",
                  "Retrieves the proportion of time each CPU spent servicing hardware interrupts as a percentage, a subset of privileged time",
                  "'^/win32/cpu/[0-9]+/interrupt$'"),
                D("CPU","CPU interrupt rates",
                  "Retrieves the hardware interrupts serviced per second by each CPU",
                  "'^/win32/cpu/[0-9]+/interrupts$'"),
                D("CPU","Maximum CPU frequency",
                  "Retrieves the highest of the CPUs' rated maximum frequencies in MHz, not including turbo frequencies",
                  "max('^/win32/cpu/[0-9]+/maxclock$')"),
                D("CPU","Maximum CPU boost frequency",
                  "Retrieves the highest CPU boost/turbo frequency in MHz: the rated maximum where the CPU reports one (Intel), raised to the highest clock observed under load since startup",
                  "max('^/win32/cpu/[0-9]+/boostclock$')"),
                D("CPU","Busiest CPU",
                  "Retrieves the load of the most heavily loaded CPU as a percentage",
                  "max('^/win32/cpu/[0-9]+/load$')"),
                D("CPU","Average CPU load",
                  "Retrieves the mean load across all CPUs as a whole-number percentage",
                  "round(avg('^/win32/cpu/[0-9]+/load$'))"),

                // ---- CPU: per-thread ----
                D("Thread","All thread loads",
                  "Retrieves the load for every thread across all CPUs as percentages",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/load$'"),
                D("Thread","All thread frequencies",
                  "Retrieves the active frequency for every thread across all CPUs in MHz",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/clock$'"),
                D("Thread","Busiest thread",
                  "Retrieves the load of the most heavily loaded thread across all CPUs as a percentage",
                  "max('^/win32/cpu/[0-9]+/thread/[0-9]+/load$')"),
                D("Thread","Fastest thread frequency",
                  "Retrieves the highest active frequency across all threads in MHz",
                  "max('^/win32/cpu/[0-9]+/thread/[0-9]+/clock$')"),
                D("Thread","Thread idle time",
                  "Retrieves the proportion of time every thread spent idle as percentages",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/idle$'"),
                D("Thread","Thread privileged time",
                  "Retrieves the proportion of time every thread spent in kernel mode as percentages",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/privileged$'"),
                D("Thread","Thread user time",
                  "Retrieves the proportion of time every thread spent in user mode as percentages",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/user$'"),
                D("Thread","Thread DPC time",
                  "Retrieves the proportion of time every thread spent servicing deferred procedure calls as percentages",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/dpc$'"),
                D("Thread","Thread interrupt time",
                  "Retrieves the proportion of time every thread spent servicing hardware interrupts as percentages",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/interrupt$'"),
                D("Thread","Thread interrupt rates",
                  "Retrieves the hardware interrupts serviced per second by every thread",
                  "'^/win32/cpu/[0-9]+/thread/[0-9]+/interrupts$'"),

                // ---- RAM ----
                D("RAM","Total physical memory",
                  "Retrieves the installed physical memory in MB",
                  "/win32/ram/total"),
                D("RAM","Used physical memory",
                  "Retrieves the physical memory currently in use in MB",
                  "/win32/ram/used"),
                D("RAM","Free physical memory",
                  "Retrieves the unused physical memory in MB",
                  "/win32/ram/free"),
                D("RAM","Memory load",
                  "Retrieves the proportion of physical memory in use as a percentage",
                  "/win32/ram/load"),
                D("RAM","Free virtual memory",
                  "Retrieves the unused page file memory in MB",
                  "/win32/ram/free/virtual"),

                // ---- DISK: physical ----
                D("Disk","Disk loads",
                  "Retrieves the proportion of capacity in use on each physical disk as a percentage",
                  "'^/win32/disk/[0-9]+/load$'"),
                D("Disk","Disk health",
                  "Retrieves the reported health status of each physical disk",
                  "'^/win32/disk/[0-9]+/health$'"),
                D("Disk","Disk capacities",
                  "Retrieves the total capacity of each physical disk in MB",
                  "'^/win32/disk/[0-9]+/total$'"),
                D("Disk","Disk media types",
                  "Retrieves the media type of each physical disk",
                  "'^/win32/disk/[0-9]+/type$'"),
                D("Disk","Disk physical sector sizes",
                  "Retrieves the physical sector size of each disk",
                  "'^/win32/disk/[0-9]+/sector_size$'"),
                D("Disk","Disk logical sector sizes",
                  "Retrieves the logical sector size of each disk",
                  "'^/win32/disk/[0-9]+/logical_sector_size$'"),
                D("Disk","Fullest disk",
                  "Retrieves the load of the most heavily used physical disk as a percentage",
                  "max('^/win32/disk/[0-9]+/load$')"),

                // ---- DISK: activity ----
                D("Disk activity","Disk read rates",
                  "Retrieves the rate data is being read from each physical disk in MB/s",
                  "'^/win32/disk/[0-9]+/read$'"),
                D("Disk activity","Disk write rates",
                  "Retrieves the rate data is being written to each physical disk in MB/s",
                  "'^/win32/disk/[0-9]+/write$'"),
                D("Disk activity","Peak disk read rates",
                  "Retrieves the highest read rate seen on each physical disk since the provider started, in MB/s",
                  "'^/win32/disk/[0-9]+/read/peak$'"),
                D("Disk activity","Peak disk write rates",
                  "Retrieves the highest write rate seen on each physical disk since the provider started, in MB/s",
                  "'^/win32/disk/[0-9]+/write/peak$'"),
                D("Disk activity","Disk read operations",
                  "Retrieves the read operations per second on each physical disk",
                  "'^/win32/disk/[0-9]+/reads$'"),
                D("Disk activity","Disk write operations",
                  "Retrieves the write operations per second on each physical disk",
                  "'^/win32/disk/[0-9]+/writes$'"),
                D("Disk activity","Disk active time",
                  "Retrieves the proportion of time each physical disk was busy as a percentage",
                  "'^/win32/disk/[0-9]+/active$'"),
                D("Disk activity","Busiest disk",
                  "Retrieves the active time of the busiest physical disk as a percentage",
                  "max('^/win32/disk/[0-9]+/active$')"),
                D("Disk activity","System disk read rate",
                  "Retrieves the rate data is being read from the disk holding Windows in MB/s",
                  "/win32/disk/system/read"),
                D("Disk activity","System disk write rate",
                  "Retrieves the rate data is being written to the disk holding Windows in MB/s",
                  "/win32/disk/system/write"),
                D("Disk activity","Total disk read rate",
                  "Retrieves the combined read rate across all physical disks in MB/s",
                  "sum('^/win32/disk/[0-9]+/read$')"),
                D("Disk activity","Total disk write rate",
                  "Retrieves the combined write rate across all physical disks in MB/s",
                  "sum('^/win32/disk/[0-9]+/write$')"),

                // ---- NET ----
                D("Network","Download rate",
                  "Retrieves the download rate of the adapter carrying the default route in Mb/s",
                  "/win32/net/default/down"),
                D("Network","Upload rate",
                  "Retrieves the upload rate of the adapter carrying the default route in Mb/s",
                  "/win32/net/default/up"),
                D("Network","Download link speed",
                  "Retrieves the negotiated receive speed of the adapter carrying the default route in Mb/s",
                  "/win32/net/default/down/max"),
                D("Network","Upload link speed",
                  "Retrieves the negotiated transmit speed of the adapter carrying the default route in Mb/s",
                  "/win32/net/default/up/max"),
                D("Network","Peak download rate",
                  "Retrieves the highest download rate seen on the default route since the provider started, in Mb/s",
                  "/win32/net/default/down/peak"),
                D("Network","Peak upload rate",
                  "Retrieves the highest upload rate seen on the default route since the provider started, in Mb/s",
                  "/win32/net/default/up/peak"),
                D("Network","Wired download rate",
                  "Retrieves the download rate of the first connected wired adapter in Mb/s",
                  "/win32/net/wired/down"),
                D("Network","Wired upload rate",
                  "Retrieves the upload rate of the first connected wired adapter in Mb/s",
                  "/win32/net/wired/up"),
                D("Network","Wireless download rate",
                  "Retrieves the download rate of the first connected wireless adapter in Mb/s",
                  "/win32/net/wireless/down"),
                D("Network","Wireless upload rate",
                  "Retrieves the upload rate of the first connected wireless adapter in Mb/s",
                  "/win32/net/wireless/up"),
                D("Network","Adapter download rates",
                  "Retrieves the download rate of every physical adapter in Mb/s",
                  "'^/win32/net/(?!default/|wired/|wireless/)[^/]+/down$'"),
                D("Network","Adapter upload rates",
                  "Retrieves the upload rate of every physical adapter in Mb/s",
                  "'^/win32/net/(?!default/|wired/|wireless/)[^/]+/up$'"),
                D("Network","Total download rate",
                  "Retrieves the combined download rate across all physical adapters in Mb/s",
                  "sum('^/win32/net/(?!default/|wired/|wireless/)[^/]+/down$')"),
                D("Network","Total upload rate",
                  "Retrieves the combined upload rate across all physical adapters in Mb/s",
                  "sum('^/win32/net/(?!default/|wired/|wireless/)[^/]+/up$')"),

                // ---- DISK: volumes ----
                D("Volume","Volume capacities",
                  "Retrieves the total size of every volume in MB",
                  "'^/win32/disk/[0-9]+/volume/[0-9]+/total$'"),
                D("Volume","Used space per volume",
                  "Retrieves the space in use on every volume in MB",
                  "'^/win32/disk/[0-9]+/volume/[0-9]+/used$'"),
                D("Volume","Free space per volume",
                  "Retrieves the unused space on every volume in MB",
                  "'^/win32/disk/[0-9]+/volume/[0-9]+/free$'"),
                D("Volume","Volume loads",
                  "Retrieves the proportion of capacity in use on every volume as a percentage",
                  "'^/win32/disk/[0-9]+/volume/[0-9]+/load$'"),
                D("Volume","Fullest volume",
                  "Retrieves the load of the most heavily used volume as a percentage",
                  "max('^/win32/disk/[0-9]+/volume/[0-9]+/load$')"),
            ];
        }

        public override HardwareInfoSuggestion[] GetSuggestions(HardwareInfoSuggestionContext context)
        {
            if ((context.Expression == null || context.Expression.IsEmpty) && context.ParseException == null)
                return _suggestionList;
            return base.GetSuggestions(context);
        }

        public override HardwareInfoExpression? ApplySuggestion(HardwareInfoSuggestionContext context, object key)
        {
            if ((context.Expression == null || context.Expression.IsEmpty) && context.ParseException == null)
            {
                foreach (var d in _suggestionDefs)
                    if (ReferenceEquals(d.Key, key))
                        return HardwareInfoExpression.Parse(d.Expression);
            }
            return base.ApplySuggestion(context, key);
        }
    }
    static class CpuTopology
    {
        private const int RelationProcessorPackage = 3;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformationEx(
            int RelationshipType, IntPtr Buffer, ref int ReturnedLength);

        public readonly struct Package
        {
            public readonly int Index;
            public readonly (ushort Group, ulong Mask)[] Affinities;
            public Package(int index, (ushort, ulong)[] aff) { Index = index; Affinities = aff; }

            public bool Contains(ushort group, int processor)
            {
                foreach (var a in Affinities)
                    if (a.Group == group && (a.Mask & (1UL << processor)) != 0) return true;
                return false;
            }
        }

        public static List<Package> GetPackages()
        {
            int len = 0;
            if (GetLogicalProcessorInformationEx(RelationProcessorPackage, IntPtr.Zero, ref len))
                throw new InvalidOperationException("Unexpected success probing length.");
            if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            IntPtr buffer = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorPackage, buffer, ref len))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

                var packages = new List<Package>();
                int offset = 0, index = 0;

                while (offset < len)
                {
                    IntPtr rec = IntPtr.Add(buffer, offset);
                    int size = Marshal.ReadInt32(rec, 4);
                    ushort groupCount = (ushort)Marshal.ReadInt16(rec, 30);

                    var aff = new (ushort, ulong)[groupCount];
                    for (int g = 0; g < groupCount; g++)
                    {
                        int b = 32 + g * 16;
                        ulong mask = (ulong)(long)Marshal.ReadIntPtr(rec, b);
                        ushort grp = (ushort)Marshal.ReadInt16(rec, b + 8);
                        aff[g] = (grp, mask);
                    }
                    packages.Add(new Package(index++, aff));
                    offset += size;
                }
                return packages;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }
}