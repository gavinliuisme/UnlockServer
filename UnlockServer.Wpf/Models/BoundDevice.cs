using System;
using System.Runtime.Serialization;
using UnlockServer.ViewModels;

namespace UnlockServer.Models
{
    [DataContract]
    public class BoundDevice : ViewModelBase
    {
        private string _name;
        private string _address;
        private int _bluetoothType = 2;
        private bool _enabled = true;
        private bool _autoConnect;
        private short _rssi = -100;
        private bool _isInRange;
        private string _statusText = "等待中";
        private int? _batteryPercent;
        private int _chargeState;
        private bool _isRenaming;
        private string _renameDraft = "";

        [DataMember]
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                    OnPropertyChanged(nameof(DisplayName));
            }
        }

        [DataMember]
        public string Address
        {
            get => _address;
            set => SetProperty(ref _address, value);
        }

        [DataMember]
        public int BluetoothType
        {
            get => _bluetoothType;
            set
            {
                if (SetProperty(ref _bluetoothType, value))
                {
                    OnPropertyChanged(nameof(TypeLabel));
                    OnPropertyChanged(nameof(IsClassic));
                }
            }
        }

        [DataMember]
        public bool Enabled
        {
            get => _enabled;
            set => SetProperty(ref _enabled, value);
        }

        /// <summary>
        /// 经典设备自动连接。关掉启用后仍维持连接，但不参与在场判断。
        /// </summary>
        [DataMember]
        public bool AutoConnect
        {
            get => _autoConnect;
            set => SetProperty(ref _autoConnect, value);
        }

        public bool IsClassic => BluetoothType == 1;

        public short Rssi
        {
            get => _rssi;
            set => SetProperty(ref _rssi, value);
        }

        public bool IsInRange
        {
            get => _isInRange;
            set => SetProperty(ref _isInRange, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public int? BatteryPercent
        {
            get => _batteryPercent;
            set
            {
                if (SetProperty(ref _batteryPercent, value))
                {
                    OnPropertyChanged(nameof(HasBattery));
                    OnPropertyChanged(nameof(BatteryText));
                }
            }
        }

        public int ChargeState
        {
            get => _chargeState;
            set
            {
                if (SetProperty(ref _chargeState, value))
                    OnPropertyChanged(nameof(BatteryText));
            }
        }

        public bool IsRenaming
        {
            get => _isRenaming;
            set => SetProperty(ref _isRenaming, value);
        }

        public string RenameDraft
        {
            get => _renameDraft;
            set => SetProperty(ref _renameDraft, value);
        }

        public bool HasBattery => _batteryPercent.HasValue;

        public string BatteryText
        {
            get
            {
                if (!_batteryPercent.HasValue) return "";
                var percent = _batteryPercent.Value;
                if (_chargeState == 1) return percent + "% 充电中";
                if (_chargeState == 2) return percent + "% 已充满";
                return percent + "%";
            }
        }

        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? (Address ?? "未命名") : Name;

        public string TypeLabel => BluetoothType == 1 ? "经典" : "BLE";

        public string NormalizedAddress => BluetoothDiscover.NormalizeAddress(Address) ?? Address;
    }
}
