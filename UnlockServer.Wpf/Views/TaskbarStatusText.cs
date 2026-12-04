using System;
using System.Collections.Generic;

namespace UnlockServer.Views
{
    /// <summary>
    /// 决定任务栏窗口是否出现、电池怎么上色，以及电池旁边的文字。
    /// </summary>
    internal static class TaskbarStatusText
    {
        internal enum BatteryColor
        {
            None,
            Normal,
            Low,
            Charging,
            Full
        }

        internal struct Device
        {
            public bool Enabled;
            public string Name;
            public int? Percent;
            public int Charge;
            public short Rssi;
        }

        internal sealed class Model
        {
            public bool Visible;
            public bool ShowBattery;
            public bool ShowBolt;
            public int Percent;
            public BatteryColor Color;
            public string Line1;
            public string Line2;
        }

        internal static Model Describe(
            bool showWindow,
            bool monitoring,
            string statusText,
            bool inRange,
            string presence,
            int lowBatteryPercent,
            IList<Device> devices)
        {
            var hidden = new Model { Line1 = "", Line2 = "" };
            if (!showWindow || !monitoring || IsIdleStatus(statusText))
                return hidden;

            Device battery = default(Device);
            var batteryCount = 0;
            var enabledCount = 0;
            short bestRssi = -100;
            if (devices != null)
            {
                for (var i = 0; i < devices.Count; i++)
                {
                    var device = devices[i];
                    if (!device.Enabled) continue;
                    enabledCount++;
                    if (device.Rssi > bestRssi) bestRssi = device.Rssi;
                    if (!device.Percent.HasValue) continue;
                    batteryCount++;
                    battery = device;
                }
            }

            string line1;
            string line2;
            Lines(statusText, inRange, presence, bestRssi, enabledCount, out line1, out line2);
            if (batteryCount == 1)
            {
                var percent = battery.Percent.Value;
                if (percent < 0) percent = 0;
                if (percent > 100) percent = 100;
                return new Model
                {
                    Visible = true,
                    ShowBattery = true,
                    ShowBolt = battery.Charge == 1,
                    Percent = percent,
                    Color = ColorOf(percent, battery.Charge, lowBatteryPercent),
                    Line1 = line1,
                    Line2 = line2
                };
            }

            return new Model
            {
                Visible = true,
                Line1 = line1,
                Line2 = line2
            };
        }

        private static bool IsIdleStatus(string statusText)
        {
            return statusText == "已停止" || statusText == "就绪" || statusText == "待设置" || statusText == "正在退出";
        }

        private static BatteryColor ColorOf(int percent, int charge, int lowBatteryPercent)
        {
            if (charge == 1) return BatteryColor.Charging;
            if (charge == 2 || percent >= 100) return BatteryColor.Full;
            var threshold = LowBatteryAlert.NormalizeThreshold(lowBatteryPercent);
            return percent < threshold ? BatteryColor.Low : BatteryColor.Normal;
        }

        private static void Lines(string statusText, bool inRange, string presence, short rssi, int enabledCount, out string line1, out string line2)
        {
            var searching = !string.IsNullOrEmpty(presence) &&
                presence.IndexOf("正在重新寻找设备", StringComparison.Ordinal) >= 0;
            var where = NearbyLabel(searching, inRange, enabledCount, presence);
            var state = string.IsNullOrWhiteSpace(statusText) ? "" : statusText.Trim();
            if (state == "监控中") state = "";
            line1 = state.Length == 0 ? where : state + "  " + where;
            line2 = "";
        }

        private static string NearbyLabel(bool searching, bool inRange, int enabledCount, string presence)
        {
            if (searching) return "寻找";
            if (!inRange) return "离开";
            if (enabledCount > 1 && !string.IsNullOrEmpty(presence))
            {
                const string marker = " 台在附近";
                var index = presence.IndexOf(marker, StringComparison.Ordinal);
                if (index > 0)
                {
                    var start = presence.LastIndexOf(' ', index - 1);
                    var tokenStart = start < 0 ? 0 : start + 1;
                    var fraction = presence.Substring(tokenStart, index - tokenStart);
                    if (fraction.IndexOf('/') >= 0)
                        return fraction + " 在附近";
                }
            }
            return "在附近";
        }
    }
}
