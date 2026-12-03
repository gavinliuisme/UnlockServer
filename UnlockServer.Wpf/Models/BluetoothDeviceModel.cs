using System;
using System.Diagnostics;
using UnlockServer.ViewModels;

namespace UnlockServer.Models
{
    /// <summary>
    /// 蓝牙设备模型（带属性通知）
    /// </summary>
    public class BluetoothDeviceModel : ViewModelBase
    {
        public const int MinimumPresenceTimeoutSeconds = 8;

        public BluetoothDeviceModel Copy()
        {
            return new BluetoothDeviceModel
            {
                Name = Name, Address = Address, Rssi = Rssi, Type = Type,
                IsPaired = IsPaired, IsConnected = IsConnected, LastSeen = LastSeen,
                BatteryPercent = BatteryPercent, ChargeState = ChargeState, BatterySeen = BatterySeen,
                MetadataTimestamp = MetadataTimestamp, SignalTimestamp = SignalTimestamp,
                ClassicPairing = ClassicPairing, BlePairing = BlePairing
            };
        }

        private string _name;
        private string _address;
        private short _rssi;
        private string _type;
        private bool _isPaired;
        private bool _isConnected;
        private DateTime _lastSeen;
        private int? _batteryPercent;
        private int _chargeState;

        /// <summary>
        /// 设备名称
        /// </summary>
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value)) OnPropertyChanged(nameof(DisplayName));
            }
        }

        /// <summary>
        /// 设备地址（MAC）
        /// </summary>
        public string Address
        {
            get => _address;
            set => SetProperty(ref _address, value);
        }

        /// <summary>
        /// 信号强度
        /// </summary>
        public short Rssi
        {
            get => _rssi;
            set
            {
                if (SetProperty(ref _rssi, value))
                    OnPropertyChanged(nameof(RssiDisplay));
            }
        }

        /// <summary>
        /// 设备类型（BLE/Classic）
        /// </summary>
        public string Type
        {
            get => _type;
            set => SetProperty(ref _type, value);
        }

        /// <summary>
        /// 是否已配对
        /// </summary>
        public bool IsPaired
        {
            get => _isPaired;
            set => SetProperty(ref _isPaired, value);
        }

        public bool IsConnected
        {
            get => _isConnected;
            set => SetProperty(ref _isConnected, value);
        }

        /// <summary>
        /// 最后发现时间
        /// </summary>
        public DateTime LastSeen
        {
            get => _lastSeen;
            set => SetProperty(ref _lastSeen, value);
        }

        /// <summary>
        /// 广播电量百分比。UUID 和 FCC1 都没有时为空。
        /// </summary>
        public int? BatteryPercent
        {
            get => _batteryPercent;
            set => SetProperty(ref _batteryPercent, value);
        }

        /// <summary>
        /// 连续这么久只收到没有电量的广播，就清掉上次电量。
        /// </summary>
        public const int BatteryMissingSeconds = 5;

        /// <summary>
        /// 最近一次收到电量的时间。没有电量时为默认值。
        /// </summary>
        public DateTime BatterySeen { get; set; }

        public bool ExpireBattery(DateTime now)
        {
            if (!_batteryPercent.HasValue || BatterySeen == DateTime.MinValue) return false;
            if ((now - BatterySeen).TotalSeconds < BatteryMissingSeconds) return false;
            BatteryPercent = null;
            ChargeState = 0;
            BatterySeen = DateTime.MinValue;
            return true;
        }

        /// <summary>
        /// 充电标志：0 未充电，1 充电中，2 已充满。
        /// </summary>
        public int ChargeState
        {
            get => _chargeState;
            set => SetProperty(ref _chargeState, value);
        }

        internal long MetadataTimestamp { get; set; }
        internal long? SignalTimestamp { get; set; }
        internal bool? ClassicPairing { get; set; }
        internal bool? BlePairing { get; set; }

        public bool HasRecentSignal(DateTime now, int timeoutSeconds)
        {
            var timeout = Math.Max(timeoutSeconds, MinimumPresenceTimeoutSeconds);
            if (SignalTimestamp.HasValue)
            {
                var age = (Stopwatch.GetTimestamp() - (double)SignalTimestamp.Value) / Stopwatch.Frequency;
                return age >= 0 && age <= timeout;
            }
            return LastSeen != DateTime.MinValue && LastSeen <= now &&
                (now - LastSeen).TotalSeconds <= timeout;
        }

        /// <summary>
        /// RSSI 显示文本。无效或过期信号不显示成很强的 dBm。
        /// </summary>
        public string RssiDisplay => Rssi > -100 ? $"{Rssi} dBm" : "—";

        /// <summary>
        /// 显示名称（优先设备名，无则显示地址）
        /// </summary>
        public string DisplayName => string.IsNullOrEmpty(Name) ? Address : Name;
    }
}

