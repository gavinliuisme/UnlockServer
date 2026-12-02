using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace UnlockServer
{
    /// <summary>
    /// 蓝牙地址格式化。扫描由 BluetoothService 负责。
    /// </summary>
    public static class BluetoothDiscover
    {
        private static readonly Regex MacRegex = new Regex(@"([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}", RegexOptions.Compiled);

        public static string NormalizeAddress(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;

            var bracketStart = s.LastIndexOf('[');
            var bracketEnd = s.LastIndexOf(']');
            if (bracketStart >= 0 && bracketEnd > bracketStart)
                s = s.Substring(bracketStart + 1, bracketEnd - bracketStart - 1);

            var matches = MacRegex.Matches(s);
            if (matches.Count > 0)
                return matches[matches.Count - 1].Value.ToUpperInvariant();

            var hex = Regex.Replace(s, "[^0-9A-Fa-f]", "");
            if (hex.Length == 12)
            {
                return string.Join(":",
                    Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))).ToUpperInvariant();
            }

            var idx = s.LastIndexOf('-');
            if (idx >= 0 && idx + 1 < s.Length)
                return s.Substring(idx + 1).Trim().ToUpperInvariant();

            return s.Trim().ToUpperInvariant();
        }

        public static string FormatMacAddress(string address)
        {
            return NormalizeAddress(address);
        }

        public static string FormatFromUlong(ulong address)
        {
            var bytes = BitConverter.GetBytes(address);
            return string.Join(":", Enumerable.Range(0, 6).Select(i => bytes[i].ToString("X2")).Reverse());
        }
    }
}
