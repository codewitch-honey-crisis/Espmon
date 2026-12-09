using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace HWKit
{
    // Network half of Win32Provider: /net.
    //
    // Paths (all under /win32/net):
    //   /{name}/...      one per physical adapter present at Start. {name} is the
    //                    connection name ("Wi-Fi" -> wi_fi, "Ethernet 2" -> ethernet_2).
    //   /default/...     whichever tracked adapter currently carries the default route
    //   /wired/...       first connected wired (802.3) adapter    } published only if such
    //   /wireless/...    first connected wireless (802.11) adapter } an adapter existed at Start
    //
    // Under each:
    //   down, up             current rate, Mb/s (1,000,000 bits)
    //   down/max, up/max     negotiated link speed, Mb/s (NaN while disconnected)
    //   down/peak, up/peak   highest rate seen since Start, Mb/s
    //   status               1 = connected, 0 = not connected
    //
    // The adapter set is fixed at Start. An adapter that disappears keeps its paths but
    // reads NaN, and picks up again when it comes back (matched by LUID). Only physical
    // adapters are tracked: virtual, VPN, loopback, tunnel and NDIS filter interfaces are
    // skipped.
    public partial class Win32Provider
    {
        const int AliasDefault = 0, AliasWired = 1, AliasWireless = 2, AliasCount = 3;
        static readonly string[] _aliasNames = { "default", "wired", "wireless" };

        long _netLastAccess;

        NetAdapter[]? _netAdapters;      // worker-thread only
        PeakPair[]? _netAliasPeaks;      // worker-thread only, one per alias
        NetValues[]? _netValues;         // [AliasCount + adapter index]; swapped under _gate

        void TouchNet()
        {
            if (!_started) return;
            Volatile.Write(ref _netLastAccess, Environment.TickCount64);
            _wake.Set();
        }

        enum NetKind { Other, Wired, Wireless }

        sealed class PeakPair
        {
            public float Down = float.NaN;
            public float Up = float.NaN;
        }

        sealed class NetAdapter
        {
            public ulong Luid;
            public string PathName = "";
            public NetKind Kind;
            public bool HasPrev;
            public ulong PrevIn, PrevOut;
            public long PrevTimestamp;
            public readonly PeakPair Peaks = new();
        }

        struct NetValues
        {
            public bool Present;
            public float Down, Up, DownMax, UpMax, DownPeak, UpPeak, Status;
            public static NetValues Missing => new()
            {
                Present = false,
                Down = float.NaN, Up = float.NaN, DownMax = float.NaN, UpMax = float.NaN,
                DownPeak = float.NaN, UpPeak = float.NaN, Status = float.NaN
            };
        }

        sealed class NetAccessor
        {
            readonly Win32Provider _owner;
            readonly int _slot;
            public NetAccessor(Win32Provider owner, int slot)
            {
                ArgumentNullException.ThrowIfNull(owner, nameof(owner));
                _owner = owner;
                _slot = slot;
            }
            float Read(Func<NetValues, float> selector)
            {
                _owner.TouchNet();
                lock (_owner._gate)
                {
                    var v = _owner._netValues;
                    if (v == null || _slot < 0 || _slot >= v.Length) return float.NaN;
                    return selector(v[_slot]);
                }
            }
            public float Down => Read(v => v.Down);
            public float Up => Read(v => v.Up);
            public float DownMax => Read(v => v.DownMax);
            public float UpMax => Read(v => v.UpMax);
            public float DownPeak => Read(v => v.DownPeak);
            public float UpPeak => Read(v => v.UpPeak);
            public float Status => Read(v => v.Status);
        }

        // ---------------------------------------------------------------- native
        // MIB_IF_ROW2 (1352 bytes, x64) and MIB_IPFORWARD_ROW2 (104 bytes) are read by
        // offset, like the storage descriptors in the disk code.
        const int IfRowSize = 1352;
        const int IfRowLuid = 0;
        const int IfRowIndex = 8;
        const int IfRowAlias = 28;            // WCHAR[257]
        const int IfRowType = 1128;
        const int IfRowPhysicalMedium = 1140;
        const int IfRowFlags = 1152;          // InterfaceAndOperStatusFlags bitfield byte
        const int IfRowOperStatus = 1156;
        const int IfRowTxLinkSpeed = 1192;    // bits/s
        const int IfRowRxLinkSpeed = 1200;    // bits/s
        const int IfRowInOctets = 1208;
        const int IfRowOutOctets = 1280;

        const byte IfFlagHardware = 0x01;
        const byte IfFlagFilter = 0x02;
        const byte IfFlagConnectorPresent = 0x04;

        const uint IfTypeEthernet = 6;
        const uint IfTypeIeee80211 = 71;
        const uint MediumWirelessLan = 1;
        const uint MediumNative80211 = 9;
        const uint Medium8023 = 14;
        const uint IfOperStatusUp = 1;

        const int FwdRowSize = 104;
        const int FwdRowLuid = 0;
        const int FwdRowPrefixLength = 40;
        const int FwdRowMetric = 84;

        [LibraryImport("iphlpapi.dll")]
        private static unsafe partial uint GetIfTable2(byte** table);

        [LibraryImport("iphlpapi.dll")]
        private static unsafe partial uint GetIpForwardTable2(ushort family, byte** table);

        [LibraryImport("iphlpapi.dll")]
        private static unsafe partial void FreeMibTable(void* memory);

        [LibraryImport("iphlpapi.dll")]
        private static unsafe partial uint GetBestInterfaceEx(byte* destAddr, uint* bestIfIndex);

        struct IfRow
        {
            public ulong Luid;
            public uint Index;
            public string Alias;
            public byte Flags;
            public NetKind Kind;
            public uint OperStatus;
            public ulong TxLinkSpeed, RxLinkSpeed;
            public ulong InOctets, OutOctets;
        }

        static NetKind Classify(uint type, uint medium)
        {
            if (type == IfTypeIeee80211 || medium == MediumWirelessLan || medium == MediumNative80211)
                return NetKind.Wireless;
            if (type == IfTypeEthernet && (medium == Medium8023 || medium == 0))
                return NetKind.Wired;
            return NetKind.Other;
        }

        static bool IsPhysical(in IfRow r)
            => (r.Flags & IfFlagHardware) != 0
            && (r.Flags & IfFlagConnectorPresent) != 0
            && (r.Flags & IfFlagFilter) == 0;

        static unsafe List<IfRow> ReadInterfaces()
        {
            var rows = new List<IfRow>();
            byte* table = null;
            if (GetIfTable2(&table) != 0 || table == null) return rows;
            try
            {
                uint count = *(uint*)table;
                byte* first = table + 8; // rows are 8-byte aligned after NumEntries
                for (uint i = 0; i < count; i++)
                {
                    byte* r = first + (long)i * IfRowSize;
                    char* alias = (char*)(r + IfRowAlias);
                    int len = 0;
                    while (len < 256 && alias[len] != '\0') len++;
                    rows.Add(new IfRow
                    {
                        Luid = *(ulong*)(r + IfRowLuid),
                        Index = *(uint*)(r + IfRowIndex),
                        Alias = new string(alias, 0, len),
                        Flags = r[IfRowFlags],
                        Kind = Classify(*(uint*)(r + IfRowType), *(uint*)(r + IfRowPhysicalMedium)),
                        OperStatus = *(uint*)(r + IfRowOperStatus),
                        TxLinkSpeed = *(ulong*)(r + IfRowTxLinkSpeed),
                        RxLinkSpeed = *(ulong*)(r + IfRowRxLinkSpeed),
                        InOctets = *(ulong*)(r + IfRowInOctets),
                        OutOctets = *(ulong*)(r + IfRowOutOctets),
                    });
                }
            }
            finally { FreeMibTable(table); }
            return rows;
        }

        // Interface index Windows would use to reach the internet (no traffic is sent).
        // IPv4 first, then IPv6. 0 when there is no route.
        static unsafe uint GetBestInternetInterface()
        {
            uint idx = 0;
            byte* v4 = stackalloc byte[16];          // sockaddr_in for 8.8.8.8
            new Span<byte>(v4, 16).Clear();
            *(ushort*)v4 = 2;                        // AF_INET
            v4[4] = 8; v4[5] = 8; v4[6] = 8; v4[7] = 8;
            if (GetBestInterfaceEx(v4, &idx) == 0 && idx != 0) return idx;

            byte* v6 = stackalloc byte[28];          // sockaddr_in6 for 2001:4860:4860::8888
            new Span<byte>(v6, 28).Clear();
            *(ushort*)v6 = 23;                       // AF_INET6
            byte* a = v6 + 8;
            a[0] = 0x20; a[1] = 0x01; a[2] = 0x48; a[3] = 0x60;
            a[4] = 0x48; a[5] = 0x60; a[14] = 0x88; a[15] = 0x88;
            idx = 0;
            if (GetBestInterfaceEx(v6, &idx) == 0 && idx != 0) return idx;
            return 0;
        }

        // LUID -> lowest default-route metric, for every interface with a default route.
        static unsafe Dictionary<ulong, uint> ReadDefaultRouteMetrics()
        {
            var result = new Dictionary<ulong, uint>();
            byte* table = null;
            if (GetIpForwardTable2(0 /* AF_UNSPEC */, &table) != 0 || table == null) return result;
            try
            {
                uint count = *(uint*)table;
                byte* first = table + 8;
                for (uint i = 0; i < count; i++)
                {
                    byte* r = first + (long)i * FwdRowSize;
                    if (r[FwdRowPrefixLength] != 0) continue;
                    ulong luid = *(ulong*)(r + FwdRowLuid);
                    uint metric = *(uint*)(r + FwdRowMetric);
                    if (!result.TryGetValue(luid, out var m) || metric < m) result[luid] = metric;
                }
            }
            finally { FreeMibTable(table); }
            return result;
        }

        // Connection name -> path segment: lower case, runs of anything other than a
        // letter or digit become one '_'. Unique, and never one of the alias names.
        static string MakeNetPathName(string alias, HashSet<string> taken)
        {
            var sb = new System.Text.StringBuilder(alias.Length);
            bool underscore = false;
            foreach (char c in alias.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) { sb.Append(c); underscore = false; }
                else if (!underscore && sb.Length > 0) { sb.Append('_'); underscore = true; }
            }
            string baseName = sb.ToString().TrimEnd('_');
            if (baseName.Length == 0) baseName = "adapter";

            string name = baseName;
            for (int k = 2; taken.Contains(name) || Array.IndexOf(_aliasNames, name) >= 0; k++)
                name = $"{baseName}_{k}";
            taken.Add(name);
            return name;
        }

        // ---------------------------------------------------------------- sampling
        static float LinkMbps(ulong bitsPerSecond)
            => bitsPerSecond == 0 || bitsPerSecond == ulong.MaxValue
                ? float.NaN
                : (float)(bitsPerSecond / 1_000_000.0);

        void RunNetSample(bool initial = false)
        {
            var rows = ReadInterfaces();
            long now = Stopwatch.GetTimestamp();

            NetAdapter[]? adapters;
            if (initial)
            {
                var list = new List<NetAdapter>();
                var taken = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in rows)
                {
                    if (!IsPhysical(r)) continue;
                    list.Add(new NetAdapter
                    {
                        Luid = r.Luid,
                        PathName = MakeNetPathName(r.Alias, taken),
                        Kind = r.Kind,
                    });
                }
                adapters = list.ToArray();
                _netAdapters = adapters;
                _netAliasPeaks = new[] { new PeakPair(), new PeakPair(), new PeakPair() };
            }
            else
            {
                adapters = _netAdapters;
                if (adapters == null) return;
            }
            var aliasPeaks = _netAliasPeaks!;

            var byLuid = new Dictionary<ulong, int>(rows.Count);
            for (int i = 0; i < rows.Count; i++) byLuid[rows[i].Luid] = i;

            var values = new NetValues[AliasCount + adapters.Length];
            var currentIndex = new uint[adapters.Length];   // ifIndex this pass, 0 if absent
            var peakEligible = new bool[adapters.Length];

            for (int a = 0; a < adapters.Length; a++)
            {
                var ad = adapters[a];
                if (!byLuid.TryGetValue(ad.Luid, out int ri))
                {
                    ad.HasPrev = false;
                    values[AliasCount + a] = NetValues.Missing;
                    continue;
                }
                var r = rows[ri];
                currentIndex[a] = r.Index;
                bool up = r.OperStatus == IfOperStatusUp;

                var v = new NetValues
                {
                    Present = true,
                    Status = up ? 1f : 0f,
                    DownMax = up ? LinkMbps(r.RxLinkSpeed) : float.NaN,
                    UpMax = up ? LinkMbps(r.TxLinkSpeed) : float.NaN,
                    Down = float.NaN,
                    Up = float.NaN,
                };

                if (ad.HasPrev && r.InOctets >= ad.PrevIn && r.OutOctets >= ad.PrevOut)
                {
                    long dTicks = now - ad.PrevTimestamp;
                    if (dTicks > 0)
                    {
                        double sec = (double)dTicks / Stopwatch.Frequency;
                        v.Down = (float)((r.InOctets - ad.PrevIn) * 8.0 / sec / 1_000_000.0);
                        v.Up = (float)((r.OutOctets - ad.PrevOut) * 8.0 / sec / 1_000_000.0);
                        if (sec >= MinPeakIntervalTicks / 10_000_000.0)
                        {
                            peakEligible[a] = true;
                            ad.Peaks.Down = MaxOrNaN(ad.Peaks.Down, v.Down);
                            ad.Peaks.Up = MaxOrNaN(ad.Peaks.Up, v.Up);
                        }
                    }
                }
                // A counter going backwards (adapter reset) just skips one sample.
                ad.PrevIn = r.InOctets;
                ad.PrevOut = r.OutOctets;
                ad.PrevTimestamp = now;
                ad.HasPrev = true;

                v.DownPeak = ad.Peaks.Down;
                v.UpPeak = ad.Peaks.Up;
                values[AliasCount + a] = v;
            }

            // ---- aliases ----
            int defaultTarget = -1;
            uint best = GetBestInternetInterface();
            if (best != 0)
                for (int a = 0; a < adapters.Length && defaultTarget < 0; a++)
                    if (currentIndex[a] == best && values[AliasCount + a].Status == 1f) defaultTarget = a;
            if (defaultTarget < 0)
            {
                // The best route isn't a tracked adapter (e.g. a VPN is up): fall back to
                // the connected physical adapter with the lowest default-route metric.
                var metrics = ReadDefaultRouteMetrics();
                uint bestMetric = uint.MaxValue;
                for (int a = 0; a < adapters.Length; a++)
                {
                    if (values[AliasCount + a].Status != 1f) continue;
                    if (metrics.TryGetValue(adapters[a].Luid, out var m) && m < bestMetric)
                    {
                        bestMetric = m;
                        defaultTarget = a;
                    }
                }
            }

            int wiredTarget = -1, wirelessTarget = -1;
            for (int a = 0; a < adapters.Length; a++)
            {
                if (values[AliasCount + a].Status != 1f) continue;
                if (wiredTarget < 0 && adapters[a].Kind == NetKind.Wired) wiredTarget = a;
                if (wirelessTarget < 0 && adapters[a].Kind == NetKind.Wireless) wirelessTarget = a;
            }

            values[AliasDefault] = AliasValues(defaultTarget, AliasDefault);
            values[AliasWired] = AliasValues(wiredTarget, AliasWired);
            values[AliasWireless] = AliasValues(wirelessTarget, AliasWireless);

            lock (_gate) { _netValues = values; }

            // An alias mirrors its current target, except its peaks, which cover
            // whatever the alias itself has reported since Start.
            NetValues AliasValues(int target, int alias)
            {
                var peaks = aliasPeaks[alias];
                NetValues v;
                if (target < 0)
                {
                    v = NetValues.Missing;
                    v.Present = true;
                    v.Status = 0f;
                }
                else
                {
                    v = values[AliasCount + target];
                    if (peakEligible[target])
                    {
                        peaks.Down = MaxOrNaN(peaks.Down, v.Down);
                        peaks.Up = MaxOrNaN(peaks.Up, v.Up);
                    }
                }
                v.DownPeak = peaks.Down;
                v.UpPeak = peaks.Up;
                return v;
            }
        }

        void PublishNet()
        {
            var adapters = _netAdapters;
            if (adapters == null || adapters.Length == 0) return;

            bool anyWired = false, anyWireless = false;
            foreach (var ad in adapters)
            {
                anyWired |= ad.Kind == NetKind.Wired;
                anyWireless |= ad.Kind == NetKind.Wireless;
            }

            PublishNetSlot("default", AliasDefault);
            if (anyWired) PublishNetSlot("wired", AliasWired);
            if (anyWireless) PublishNetSlot("wireless", AliasWireless);
            for (int a = 0; a < adapters.Length; a++)
                PublishNetSlot(adapters[a].PathName, AliasCount + a);
        }

        void PublishNetSlot(string name, int slot)
        {
            var acc = new NetAccessor(this, slot);
            string b = $"/net/{name}";
            Publish($"{b}/down", "Mb/s", new Func<float>(() => acc.Down));
            Publish($"{b}/up", "Mb/s", new Func<float>(() => acc.Up));
            Publish($"{b}/down/max", "Mb/s", new Func<float>(() => acc.DownMax));
            Publish($"{b}/up/max", "Mb/s", new Func<float>(() => acc.UpMax));
            Publish($"{b}/down/peak", "Mb/s", new Func<float>(() => acc.DownPeak));
            Publish($"{b}/up/peak", "Mb/s", new Func<float>(() => acc.UpPeak));
            Publish($"{b}/status", "", new Func<float>(() => acc.Status));
        }

        void ClearNet()
        {
            lock (_gate) { _netValues = null; }
            _netAdapters = null;
            _netAliasPeaks = null;
        }
    }
}
