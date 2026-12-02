using System;

namespace UnlockServer
{
    /// <summary>
    /// 扫描响应里 Service Data 0xFCC1：百分比（0–100）和充电标志（0 未充电，1 充电中，2 已充满）。
    /// </summary>
    public static class Fcc1Battery
    {
        public const byte ServiceData16 = 0x16;
        public const byte ServiceData128 = 0x21;
        public const ushort Uuid16 = 0xFCC1;

        // 0000fcc1-0000-1000-8000-00805f9b34fb，广播里按小端存放。
        private static readonly byte[] Uuid128 =
        {
            0xFB, 0x34, 0x9B, 0x5F, 0x80, 0x00, 0x00, 0x80,
            0x00, 0x10, 0x00, 0x00, 0xC1, 0xFC, 0x00, 0x00
        };

        public static bool TryParse(byte dataType, byte[] data, out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            if (data == null) return false;

            int offset;
            if (dataType == ServiceData16)
            {
                if (data.Length < 3) return false;
                var uuid = (ushort)(data[0] | (data[1] << 8));
                if (uuid != Uuid16) return false;
                offset = 2;
            }
            else if (dataType == ServiceData128)
            {
                if (data.Length < 17 || !StartsWith(data, Uuid128)) return false;
                offset = 16;
            }
            else
            {
                return false;
            }

            return TryParsePayload(data, offset, out percent, out charge);
        }

        public static bool TryParsePayload(byte[] data, out int percent, out int charge)
        {
            return TryParsePayload(data, 0, out percent, out charge);
        }

        private static bool TryParsePayload(byte[] data, int offset, out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            if (data == null || data.Length <= offset) return false;
            percent = data[offset];
            if (percent > 100) return false;
            charge = data.Length > offset + 1 ? data[offset + 1] : 0;
            return true;
        }

        private static bool StartsWith(byte[] data, byte[] prefix)
        {
            if (data.Length < prefix.Length) return false;
            for (var i = 0; i < prefix.Length; i++)
            {
                if (data[i] != prefix[i]) return false;
            }
            return true;
        }
    }
}
