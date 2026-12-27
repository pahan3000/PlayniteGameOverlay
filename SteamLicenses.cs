using System;
using System.Collections.Generic;
using System.IO;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Reads userdata\(account)\config\licensecache, the list of licences Steam keeps for an account.
    /// The file is XOR-scrambled with a stream seeded by the account id; no password or login is involved.
    /// Format handling follows Hiliann/steam-games-randomizer (MIT, Copyright (c) 2026 Hiliann).
    /// </summary>
    internal static class SteamLicenses
    {
        // Expired, pending, cancelled, refund pending, borrowed and similar licences.
        private const ulong Unavailable = 0x02 | 0x04 | 0x08 | 0x10 | 0x20 | 0x400 | 0x800 | 0x2000 | 0x4000 | 0x40000 | 0x80000;

        /// <summary>Package ids the account owns, or null if the file is missing or cannot be read.</summary>
        public static HashSet<uint> OwnedPackages(string path, uint accountId)
        {
            try
            {
                if (!File.Exists(path)) { SteamLocalLibrary.Note(path, "not found"); return null; }
                var data = SteamLocalLibrary.ReadShared(path);
                SteamLocalLibrary.Note(path, data.Length + " bytes");
                if (data.Length < 6) return null;
                Decode(data, accountId);

                int body = data.Length - 4;          // last 4 bytes: CRC32 of the rest
                if (Crc32(data, body) != BitConverter.ToUInt32(data, body))
                {
                    SteamLocalLibrary.Note(path, "checksum does not match");
                    return null;
                }

                var owned = new HashSet<uint>();
                bool success = false;
                int i = 0;
                while (i < body)
                {
                    ulong tag = Varint(data, ref i);
                    int field = (int)(tag >> 3), wire = (int)(tag & 7);
                    if (field == 2 && wire == 2)
                    {
                        int length = checked((int)Varint(data, ref i));
                        ReadLicense(data, i, checked(i + length), accountId, owned);
                        i += length;
                    }
                    else if (field == 1 && wire == 0) success = Varint(data, ref i) == 1;
                    else Skip(data, ref i, wire);
                }
                SteamLocalLibrary.Note(path, "owned packages " + owned.Count + ", success " + success);
                return success ? owned : null;
            }
            catch (Exception ex) { SteamLocalLibrary.Note(path, "failed: " + ex.GetType().Name); return null; }
        }

        private static void ReadLicense(byte[] d, int i, int end, uint accountId, HashSet<uint> owned)
        {
            ulong package = 0, flags = 0, type = 0, owner = 0;
            while (i < end)
            {
                ulong tag = Varint(d, ref i);
                int field = (int)(tag >> 3), wire = (int)(tag & 7);
                if (wire != 0) { Skip(d, ref i, wire); continue; }
                ulong value = Varint(d, ref i);
                if (field == 1) package = value;
                else if (field == 7) flags = value;
                else if (field == 9) type = value;
                else if (field == 12) owner = value;
            }
            // Package 0 is the free one every account has.
            if (package != 0 && package <= uint.MaxValue && type != 0 && (flags & Unavailable) == 0 &&
                (owner == 0 || owner == accountId))
                owned.Add((uint)package);
        }

        private static ulong Varint(byte[] d, ref int i)
        {
            ulong value = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                byte b = d[i++];
                value |= (ulong)(b & 127) << shift;
                if (b < 128) return value;
            }
            throw new InvalidDataException();
        }

        private static void Skip(byte[] d, ref int i, int wire)
        {
            if (wire == 0) Varint(d, ref i);
            else if (wire == 1) i += 8;
            else if (wire == 2)
            {
                // Read the length first: it moves i, so it must not be part of "i + ..." itself.
                int length = checked((int)Varint(d, ref i));
                i = checked(i + length);
            }
            else if (wire == 5) i += 4;
            else throw new InvalidDataException();
        }

        private static void Decode(byte[] data, uint accountId)
        {
            long seed = Math.Abs((long)unchecked((int)accountId));
            if (seed == 0) seed = 1;
            var table = new long[32];
            for (int i = 39; i >= 0; i--)
            {
                seed = seed * 16807 % 2147483647;
                if (i < 32) table[i] = seed;
            }
            long value = table[0];
            long limit = 2147483647L - 2147483648L % 95;
            for (int i = 0; i < data.Length; i++)
            {
                do
                {
                    seed = seed * 16807 % 2147483647;
                    int slot = (int)(value / 67108864);
                    value = table[slot];
                    table[slot] = seed;
                } while (value > limit);
                data[i] ^= (byte)(32 + value % 95);
            }
        }

        private static uint Crc32(byte[] data, int length)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < length; i++)
            {
                crc ^= data[i];
                for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ (0xEDB88320 & (uint)-(int)(crc & 1));
            }
            return ~crc;
        }
    }
}
