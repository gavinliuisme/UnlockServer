using System;
using System.Collections.Generic;

namespace UnlockServer
{
    /// <summary>
    /// 每台设备低电只提醒一次。充电或已充满不提醒，电量升过阈值加 5 后才允许下次。
    /// </summary>
    public sealed class LowBatteryAlert
    {
        private readonly Dictionary<string, bool> _alerted =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public static int NormalizeThreshold(int value)
        {
            return value < 1 || value > 100 ? 20 : value;
        }

        public static int RearmPercent(int threshold)
        {
            threshold = NormalizeThreshold(threshold);
            var line = threshold + 5;
            return line > 100 ? 100 : line;
        }

        public void Reset()
        {
            _alerted.Clear();
        }

        public bool ShouldNotify(string address, bool enabled, int? percent, int charge, int threshold)
        {
            if (string.IsNullOrEmpty(address) || !enabled || !percent.HasValue)
                return false;

            threshold = NormalizeThreshold(threshold);
            var level = percent.Value;
            if (level > threshold && level >= RearmPercent(threshold))
            {
                _alerted[address] = false;
                return false;
            }

            if (charge == 1 || charge == 2 || level > threshold)
                return false;

            if (_alerted.TryGetValue(address, out var already) && already)
                return false;

            _alerted[address] = true;
            return true;
        }
    }
}
