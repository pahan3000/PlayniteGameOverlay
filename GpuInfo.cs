using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PlayniteGameOverlay
{
    // The dedicated graphics card and its VRAM presets. Integrated graphics are never reported.
    public static class GpuInfo
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct AdapterInfo { public uint hAdapter; public uint LuidLow; public int LuidHigh; public uint Sources; public int Precise; }
        [StructLayout(LayoutKind.Sequential)]
        private struct EnumAdapters { public uint Count; public IntPtr List; }
        [StructLayout(LayoutKind.Sequential)]
        private struct AdapterQuery { public uint hAdapter; public int Type; public IntPtr Data; public uint Size; }

        [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref EnumAdapters e);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref AdapterQuery q);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint hAdapter);

        public sealed class Card
        {
            public string Name;
            public int Mb;
            public bool Nvidia => Name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
            public override string ToString() => Name + ", " + (int)Math.Round(Mb / 1024.0) + " GB";
        }

        private static readonly Regex AmdIntegrated = new Regex(
            @"radeon(\(tm\))?\s+graphics|vega\s*\d*\s*graphics|radeon\(tm\)\s*vega|radeon\s+\d{3,4}m\b|radeon\s+hd\s+\d+\s*graphics|radeon\s+r\d\s*graphics", RegexOptions.IgnoreCase);
        private static readonly Regex IntelArcCard = new Regex(@"arc.*\b(a[3-7]\d0m?|b5[78]0)\b", RegexOptions.IgnoreCase);

        private static Card _card;
        private static bool _done;

        public static Card Dedicated
        {
            get
            {
                if (!_done)
                {
                    try { _card = Detect(); } catch { }
                    _done = true;
                }
                return _card;
            }
        }

        /// <summary>Steps below the card's size, gentlest first. Windows already grants a game less than the whole
        /// card, so cutting much deeper only lowers textures. These are starting points to compare with the log.</summary>
        public static List<KeyValuePair<string, int>> Presets()
        {
            var list = new List<KeyValuePair<string, int>>();
            var card = Dedicated;
            if (card == null) return list;
            int total = (int)Math.Round(card.Mb / 1024.0) * 1024;
            var steps = new[] { new KeyValuePair<string, int>("Mild (try first)", 1024), new KeyValuePair<string, int>("Medium", 1536), new KeyValuePair<string, int>("Strong", 2048) };
            foreach (var step in steps)
            {
                int mb = total - step.Value;
                if (mb >= 1024) list.Add(new KeyValuePair<string, int>(step.Key + ": " + (mb / 1024.0).ToString("0.#") + " GB", mb));
            }
            return list;
        }

        private static bool Ask(uint adapter, int type, IntPtr data, int size)
        {
            var q = new AdapterQuery { hAdapter = adapter, Type = type, Data = data, Size = (uint)size };
            return D3DKMTQueryAdapterInfo(ref q) == 0;
        }

        private static Card Detect()
        {
            var list = new EnumAdapters();
            if (D3DKMTEnumAdapters2(ref list) != 0 || list.Count == 0) return null;
            int size = Marshal.SizeOf(typeof(AdapterInfo));
            list.List = Marshal.AllocHGlobal(size * (int)list.Count);
            var data = Marshal.AllocHGlobal(2080);
            Card best = null;
            int bestRank = 0;
            try
            {
                if (D3DKMTEnumAdapters2(ref list) != 0) return null;
                for (int i = 0; i < list.Count; i++)
                {
                    uint h = ((AdapterInfo)Marshal.PtrToStructure(IntPtr.Add(list.List, i * size), typeof(AdapterInfo))).hAdapter;
                    try
                    {
                        // 15 = adapter type flags: 4 software, 16 hybrid discrete, 32 hybrid integrated
                        int flags = Ask(h, 15, data, 4) ? Marshal.ReadInt32(data) : 0;
                        if ((flags & (4 | 32)) != 0) continue;
                        // 8 = registry info (name first), 3 = segment sizes (dedicated VRAM first)
                        if (!Ask(h, 8, data, 2080)) continue;
                        string name = (Marshal.PtrToStringUni(data) ?? "").Trim();
                        if (!Ask(h, 3, data, 24)) continue;
                        int mb = (int)(Marshal.ReadInt64(data) >> 20);

                        string lower = name.ToLowerInvariant();
                        bool integrated = AmdIntegrated.IsMatch(name) || (lower.Contains("intel") && !IntelArcCard.IsMatch(name));
                        if (integrated || mb < 1024 || lower.Contains("basic") || lower.Contains("virtual")) continue;

                        int rank = (flags & 16) != 0 ? 2 : 1;
                        if (rank > bestRank || (rank == bestRank && mb > best.Mb)) { best = new Card { Name = name, Mb = mb }; bestRank = rank; }
                    }
                    finally { D3DKMTCloseAdapter(ref h); }
                }
                return best;
            }
            finally { Marshal.FreeHGlobal(data); Marshal.FreeHGlobal(list.List); }
        }
    }
}
