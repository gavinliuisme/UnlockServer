using System;
using System.Collections.Generic;

namespace UnlockServer
{
    /// <summary>
    /// Service UUID 末尾 5 字节：B1 7E、百分比（0–100）、充电标志（0–2）、CRC8。
    /// CRC8 多项式 0x07、初值 0，覆盖前 11 字节和百分比、充电标志。
    /// 没有 Service UUID 时不读取电量。有 UUID 时先校验末尾电量，校验失败再看同一包里的 FCC1。
    /// </summary>
    public static class UuidBattery
    {
        public const byte Uuid128Incomplete = 0x06;
        public const byte Uuid128Complete = 0x07;

        private static readonly byte[] Mark = { 0xB1, 0x7E };

        public struct Section
        {
            public byte DataType;
            public byte[] Data;

            public Section(byte dataType, byte[] data)
            {
                DataType = dataType;
                Data = data;
            }
        }

        public static bool TryRead(IEnumerable<string> serviceUuids, IEnumerable<Section> sections,
            out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            var cached = sections as IList<Section> ?? (sections == null ? null : new List<Section>(sections));
            if (!HasServiceUuid(serviceUuids, cached)) return false;

            if (serviceUuids != null)
            {
                foreach (var uuid in serviceUuids)
                {
                    if (TryParse(uuid, out percent, out charge))
                        return true;
                }
            }

            if (cached == null) return false;
            foreach (var section in cached)
            {
                if (section.DataType != Uuid128Incomplete && section.DataType != Uuid128Complete)
                    continue;
                if (TryParseBleList(section.Data, out percent, out charge))
                    return true;
            }

            foreach (var section in cached)
            {
                if (Fcc1Battery.TryParse(section.DataType, section.Data, out percent, out charge))
                    return true;
            }

            percent = 0;
            charge = 0;
            return false;
        }

        private static bool HasServiceUuid(IEnumerable<string> serviceUuids, IList<Section> sections)
        {
            if (serviceUuids != null)
            {
                foreach (var uuid in serviceUuids)
                {
                    if (!string.IsNullOrWhiteSpace(uuid))
                        return true;
                }
            }
            if (sections == null) return false;
            foreach (var section in sections)
            {
                if (section.Data == null) continue;
                var length = section.Data.Length;
                if ((section.DataType == 0x02 || section.DataType == 0x03) && length >= 2)
                    return true;
                if ((section.DataType == 0x04 || section.DataType == 0x05) && length >= 4)
                    return true;
                if ((section.DataType == Uuid128Incomplete || section.DataType == Uuid128Complete) && length >= 16)
                    return true;
            }
            return false;
        }

        public static bool TryParse(Guid uuid, out int percent, out int charge)
        {
            return TryParse(uuid.ToString("N"), out percent, out charge);
        }

        public static bool TryParse(string uuid, out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            if (!TryCanonical(uuid, out var raw)) return false;
            return TryParseCanonical(raw, out percent, out charge);
        }

        public static bool TryParseBleList(byte[] data, out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            if (data == null) return false;
            for (var offset = 0; offset + 16 <= data.Length; offset += 16)
            {
                if (TryParseBle(data, offset, out percent, out charge))
                    return true;
            }
            return false;
        }

        private static bool TryParseBle(byte[] data, int offset, out int percent, out int charge)
        {
            var raw = new byte[16];
            Buffer.BlockCopy(data, offset, raw, 0, 16);
            return TryParse(new Guid(raw), out percent, out charge);
        }

        private static bool TryParseCanonical(byte[] raw, out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            if (raw == null || raw.Length != 16 || raw[11] != Mark[0] || raw[12] != Mark[1])
                return false;
            var pct = raw[13];
            var state = raw[14];
            if (pct > 100 || state > 2) return false;

            var covered = new byte[13];
            Buffer.BlockCopy(raw, 0, covered, 0, 11);
            covered[11] = pct;
            covered[12] = state;
            if (Crc8(covered) != raw[15]) return false;

            percent = pct;
            charge = state;
            return true;
        }

        private static bool TryCanonical(string uuid, out byte[] raw)
        {
            raw = null;
            if (string.IsNullOrEmpty(uuid)) return false;

            var hex = new char[32];
            var count = 0;
            foreach (var ch in uuid)
            {
                if (!IsHex(ch)) continue;
                if (count == 32) return false;
                hex[count++] = ch;
            }
            if (count != 32) return false;

            raw = new byte[16];
            for (var i = 0; i < 16; i++)
                raw[i] = Convert.ToByte(new string(hex, i * 2, 2), 16);
            return true;
        }

        private static bool IsHex(char ch)
        {
            return (ch >= '0' && ch <= '9') ||
                   (ch >= 'a' && ch <= 'f') ||
                   (ch >= 'A' && ch <= 'F');
        }

        private static byte Crc8(byte[] data)
        {
            var crc = 0;
            foreach (var value in data)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                {
                    if ((crc & 0x80) != 0)
                        crc = ((crc << 1) ^ 0x07) & 0xFF;
                    else
                        crc = (crc << 1) & 0xFF;
                }
            }
            return (byte)crc;
        }
    }
}
