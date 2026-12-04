using InTheHand.Net;
using InTheHand.Net.Sockets;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnlockServer.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace UnlockServer.Services
{
    /// <summary>
    /// 设备发现：DeviceWatcher + BLE 广播扫描 + 已配对枚举。
    /// 蓝牙类型 0=全部, 1=经典, 2=BLE。
    /// </summary>
    public class BluetoothService : IDisposable
    {
        private static readonly string[] RequestedProperties =
        {
            "System.Devices.Aep.DeviceAddress",
            "System.Devices.Aep.IsConnected",
            "System.Devices.Aep.IsPaired",
            SignalStrengthProperty,
            "System.ItemNameDisplay"
        };

        private const string SignalStrengthProperty = "System.Devices.Aep.SignalStrength";
        private const string LastSeenProperty = "System.Devices.Aep.Bluetooth.LastSeenTime";
        private const string DeviceAddressProperty = "System.Devices.Aep.DeviceAddress";
        private const string IsPairedProperty = "System.Devices.Aep.IsPaired";
        private const string IsConnectedProperty = "System.Devices.Aep.IsConnected";
        private const string BluetoothClassicId = "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\")";
        private const string BluetoothLEId = "(System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\")";

        private const int DeviceTimeoutSeconds = 45;

        private static readonly BluetoothService _shared = new BluetoothService();
        public static BluetoothService Shared => _shared;

        private DeviceWatcher _classicWatcher;
        private DeviceWatcher _leWatcher;
        private BluetoothLEAdvertisementWatcher _advWatcher;
        private readonly ConcurrentDictionary<string, BluetoothDeviceModel> _devices;
        private readonly ConcurrentDictionary<string, RssiWindow> _rssiWindows =
            new ConcurrentDictionary<string, RssiWindow>(StringComparer.OrdinalIgnoreCase);
        // Replace the whole set when bindings change so scans never see a half-updated list.
        private volatile HashSet<string> _pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, BluetoothLEDevice> _heldLe =
            new ConcurrentDictionary<string, BluetoothLEDevice>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, BluetoothDevice> _heldClassic =
            new ConcurrentDictionary<string, BluetoothDevice>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _leConnections =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _classicConnections =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private volatile HashSet<string> _autoConnect = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ClassicConnection> _classicSockets =
            new ConcurrentDictionary<string, ClassicConnection>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _connectInFlight =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _nextConnectAttempt =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _connectLog =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Guid[]> _audioProfiles =
            new ConcurrentDictionary<string, Guid[]>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Guid[]> _enabledProfiles =
            new ConcurrentDictionary<string, Guid[]>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _audioReady =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _audioSeenLink =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _audioDownSince =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _audioFailures =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _serviceLogged =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private int _classicStateRefreshBusy;
        private static readonly Guid AudioSinkService = InTheHand.Net.Bluetooth.BluetoothService.AudioSink;
        private static readonly Guid HandsfreeService = InTheHand.Net.Bluetooth.BluetoothService.Handsfree;
        private static readonly Guid HeadsetService = InTheHand.Net.Bluetooth.BluetoothService.Headset;
        private const int AudioConnectAttempts = 2;
        private readonly object _scanLock = new object();
        private readonly System.Timers.Timer _cleanupTimer;
        private readonly System.Timers.Timer _keepAliveTimer;
        private int _bluetoothType = 2;
        private bool _isDisposed;
        private int _scanUsers;
        private int _discoveryUsers;
        private volatile int _scanGeneration;
        private int EffectiveBluetoothType => _discoveryUsers > 0 ? 0 : _bluetoothType;
        private long _lastAdvertisement = NoTimestamp;
        private long _lastWatcherActivity = NoTimestamp;
        private long _startedAt = NoTimestamp;
        private long _lastAdvRestart = NoTimestamp;
        private long _lastWatcherRestart = NoTimestamp;
        private long _lastPinnedAttach = NoTimestamp;
        private long _holdUntil = NoTimestamp;
        private long _stallSince = NoTimestamp;
        private int? _pinnedAttachGeneration;
        private bool _attachPinnedAgain;
        private const long NoTimestamp = long.MinValue;
        private const int StallHoldSeconds = 12;
        private const int RecoveryIntervalSeconds = 30;
        private const int ScanSilenceThresholdSeconds = 20;
        private const int AutoConnectRetrySeconds = 8;
        private const int AudioDisconnectConfirmSeconds = 3;

        public bool IsScanning { get; private set; }

        /// <summary>0=全部 1=经典 2=BLE 3=不枚举，只保留自动连接</summary>
        public int BluetoothType
        {
            get => _bluetoothType;
            set
            {
                lock (_scanLock)
                {
                    var oldType = EffectiveBluetoothType;
                    _bluetoothType = value;
                    if (IsScanning && oldType != EffectiveBluetoothType)
                        SyncWatchers();
                }
            }
        }

        public event Action<string, int?, int> BatteryObserved;
        public event EventHandler<BluetoothDeviceModel> DeviceDiscovered;
        public event EventHandler<BluetoothDeviceModel> DeviceUpdated;

        public BluetoothService()
        {
            _devices = new ConcurrentDictionary<string, BluetoothDeviceModel>(StringComparer.OrdinalIgnoreCase);
            _cleanupTimer = new System.Timers.Timer(5000);
            _cleanupTimer.Elapsed += CleanupTimer_Elapsed;
            _keepAliveTimer = new System.Timers.Timer(3000);
            _keepAliveTimer.Elapsed += KeepAliveTimer_Elapsed;
        }

        public bool IsAdvertisementAlive
        {
            get
            {
                if (HasConnectedPinned()) return true;
                // Device enumeration metadata is not proof that BLE advertisements are arriving.
                var newest = EffectiveBluetoothType == 1 ? _lastWatcherActivity : _lastAdvertisement;
                if (newest == NoTimestamp)
                    newest = _startedAt;
                return ElapsedSeconds(newest) <= ScanSilenceThresholdSeconds;
            }
        }

        public bool IsRefreshing => Stopwatch.GetTimestamp() < _holdUntil;

        public int ScanSilenceSeconds
        {
            get
            {
                var from = _lastAdvertisement != NoTimestamp ? _lastAdvertisement : _startedAt;
                return (int)Math.Min(int.MaxValue, ElapsedSeconds(from));
            }
        }

        /// <summary>绑定设备不会被超时清理</summary>
        public void PinAddress(string address)
        {
            var n = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(n)) return;
            lock (_scanLock)
                ReplacePins(_pinned.Append(n));
        }

        public void PinAddresses(IEnumerable<string> addresses)
        {
            lock (_scanLock)
                ReplacePins(addresses ?? Enumerable.Empty<string>());
        }

        private void ReplacePins(IEnumerable<string> addresses)
        {
            _pinned = new HashSet<string>(
                addresses.Select(BluetoothDiscover.NormalizeAddress).Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);
            ReleaseUnpinnedHolds();
            AttachPinnedDevices();
        }

        public bool IsAddressConnected(string address)
        {
            var n = BluetoothDiscover.NormalizeAddress(address);
            return !string.IsNullOrEmpty(n) && IsConnected(n);
        }

        public bool IsAutoConnecting(string address)
        {
            var n = BluetoothDiscover.NormalizeAddress(address);
            return !string.IsNullOrEmpty(n) && _connectInFlight.ContainsKey(n);
        }

        /// <summary>
        /// 经典设备自动连接。关掉自动连接或停止监控都不再发起新连接，已经连上的耳机保持不动。
        /// </summary>
        public void SetAutoConnectAddresses(IEnumerable<string> addresses)
        {
            string[] refresh = null;
            lock (_scanLock)
            {
                var next = new HashSet<string>(
                    (addresses ?? Enumerable.Empty<string>())
                        .Select(BluetoothDiscover.NormalizeAddress)
                        .Where(n => !string.IsNullOrEmpty(n)),
                    StringComparer.OrdinalIgnoreCase);
                var removed = _autoConnect.Where(address => !next.Contains(address)).ToArray();
                _autoConnect = next;
                foreach (var address in removed)
                {
                    _connectInFlight.TryRemove(address, out _);
                    _nextConnectAttempt.TryRemove(address, out _);
                    _connectLog.TryRemove(address, out _);
                    _audioReady.TryRemove(address, out _);
                    _audioSeenLink.TryRemove(address, out _);
                    _audioDownSince.TryRemove(address, out _);
                    _audioProfiles.TryRemove(address, out _);
                    _audioFailures.TryRemove(address, out _);
                    _serviceLogged.TryRemove(address, out _);
                    _enabledProfiles.TryRemove(address, out _);
                }
                if (IsScanning && _autoConnect.Count > 0)
                {
                    AttachPinnedDevices();
                    refresh = _autoConnect.ToArray();
                }
            }
            if (refresh != null)
            {
                KickClassicConnectionRefresh(refresh);
                ScheduleAutoConnect(refresh);
            }
        }

        private bool IsAutoConnect(string address)
        {
            return !string.IsNullOrEmpty(address) && _autoConnect.Contains(address);
        }

        private bool ShouldHoldClassic(string address)
        {
            return IsPinned(address) || IsAutoConnect(address);
        }

        private bool IsConnected(string n)
        {
            if (!IsScanning) return false;
            if (_classicSockets.ContainsKey(n)) return true;
            // 音频配置刚启用时，系统和枚举都会先报断开。这段时间仍算已连接，避免把耳机反复拆开。
            if (_audioReady.ContainsKey(n)) return true;
            return IsSystemConnected(n);
        }

        private static bool ReadConnected(BluetoothDevice device)
        {
            if (device == null) return false;
            try { return device.ConnectionStatus == BluetoothConnectionStatus.Connected; }
            catch { return false; }
        }

        private bool IsLinkDown(string address, ClassicConnection link)
        {
            if (_classicConnections.ContainsKey(address)) return false;
            if (_heldClassic.TryGetValue(address, out var held))
                return !ReadConnected(held);
            if (link?.TemporaryDevice != null)
                return !ReadConnected(link.TemporaryDevice);
            return false;
        }

        private bool IsSystemConnected(string n)
        {
            if (_heldLe.TryGetValue(n, out var le))
            {
                try
                {
                    if (le.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        return true;
                }
                catch { }
            }
            if (_leConnections.ContainsKey(n)) return true;

            if (_heldClassic.TryGetValue(n, out var classic))
            {
                try
                {
                    if (classic.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        return true;
                }
                catch { }
            }
            // 经典音频连接时，设备对象的 ConnectionStatus 经常仍是断开，
            // Windows 设置里的「已连接」来自 Aep.IsConnected。
            if (_classicConnections.ContainsKey(n)) return true;
            return false;
        }

        // A bounded presence grace, not the watchdog's retry condition. Silence
        // may mean the last device really left; recovery continues after grace ends.
        public bool LooksLikeScanStall()
        {
            lock (_scanLock)
            {
                if (HasConnectedPinned())
                {
                    ClearStall();
                    return false;
                }

                if (IsAdvertisementAlive)
                {
                    ClearStall();
                    return IsRefreshing;
                }

                if (_stallSince == NoTimestamp)
                    _stallSince = Stopwatch.GetTimestamp();

                return ElapsedSeconds(_stallSince) < StallHoldSeconds;
            }
        }

        private void ClearStall()
        {
            _stallSince = NoTimestamp;
        }

        private void NoteWatcherActivity()
        {
            _lastWatcherActivity = Stopwatch.GetTimestamp();
        }

        public void AddScanUser(bool discovery = false)
        {
            lock (_scanLock)
            {
                if (_isDisposed) throw new ObjectDisposedException(nameof(BluetoothService));
                var oldType = EffectiveBluetoothType;
                _scanUsers++;
                if (discovery) _discoveryUsers++;
                if (!IsScanning) StartScan();
                else if (oldType != EffectiveBluetoothType)
                    SyncWatchers();
            }
        }

        public void RemoveScanUser(bool discovery = false)
        {
            lock (_scanLock)
            {
                if (_scanUsers == 0 || (discovery && _discoveryUsers == 0)) return;
                var oldType = EffectiveBluetoothType;
                _scanUsers--;
                if (discovery) _discoveryUsers--;
                if (_scanUsers == 0) StopScan();
                else if (oldType != EffectiveBluetoothType)
                    SyncWatchers();
            }
        }

        public void NotifySessionLocked()
        {
            if (!IsAdvertisementAlive)
                RestartAdvertisementWatcher("session lock");
        }

        public void NotifySessionUnlocked()
        {
            RestartWatchers("session unlock");
        }

        public void StartScan()
        {
            lock (_scanLock)
            {
                if (IsScanning || _isDisposed) return;
                StopWatchers();
                RetainPinnedAndPaired();
                _startedAt = Stopwatch.GetTimestamp();
                _lastAdvertisement = NoTimestamp;
                _lastWatcherActivity = NoTimestamp;
                _lastAdvRestart = NoTimestamp;
                _lastWatcherRestart = NoTimestamp;
                _lastPinnedAttach = NoTimestamp;
                _holdUntil = NoTimestamp;
                ClearStall();
                IsScanning = true;
                SyncWatchers();
                LoadPairedDevices(_scanGeneration, EffectiveBluetoothType);
                AttachPinnedDevices();
                _cleanupTimer.Start();
                _keepAliveTimer.Start();
                LogHelper.WriteLine($"设备扫描已启动，类型: {TypeLabel(EffectiveBluetoothType)}");
                if (_autoConnect.Count > 0)
                {
                    var pending = _autoConnect.ToArray();
                    Task.Run(() => ScheduleAutoConnect(pending));
                }
            }
        }

        public void StopScan()
        {
            lock (_scanLock)
            {
                IsScanning = false;
                _scanGeneration++;
                _attachPinnedAgain = false;
                _holdUntil = NoTimestamp;
                _cleanupTimer.Stop();
                _keepAliveTimer.Stop();
                StopWatchers();
                ReleaseHeldDevices();
                LogHelper.WriteLine("蓝牙扫描已停止");
            }
        }

        public void RestartWatchers(string reason = "refresh", bool force = false)
        {
            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed) return;
                if (!force && ElapsedSeconds(_lastWatcherRestart) < 8) return;
                _lastWatcherRestart = _lastAdvRestart = Stopwatch.GetTimestamp();
                // Repeated recovery must not indefinitely extend presence of an absent device.
                if (_stallSince == NoTimestamp) _holdUntil = Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency;
                LogHelper.WriteLine($"重启蓝牙扫描: {reason}");
                StopWatchers();
                SyncWatchers();
            }
        }

        public List<BluetoothDeviceModel> GetDevices()
        {
            return _devices.Values
                .OrderByDescending(d => d.IsPaired)
                .ThenByDescending(d => d.Rssi)
                .ToList();
        }

        public BluetoothDeviceModel GetDeviceByAddress(string address)
        {
            if (string.IsNullOrEmpty(address)) return null;
            var normalizedAddress = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(normalizedAddress)) return null;
            _devices.TryGetValue(normalizedAddress, out var device);
            return device;
        }

        public BluetoothDeviceModel AddManualDevice(string address, string name = "", int? type = null)
        {
            var normalized = BluetoothDiscover.NormalizeAddress(address);
            if (string.IsNullOrEmpty(normalized)) return null;

            var selectedType = type ?? _bluetoothType;
            if (selectedType == 0)
                return GetDeviceByAddress(normalized);

            var deviceType = selectedType == 1 ? "Classic" : "BLE";
            var timestamp = Stopwatch.GetTimestamp();
            var device = new BluetoothDeviceModel
            {
                Name = string.IsNullOrEmpty(name) ? "手动添加" : name,
                Address = normalized,
                Rssi = -100,
                Type = deviceType,
                IsPaired = false,
                LastSeen = DateTime.MinValue,
                MetadataTimestamp = timestamp
            };

            device = _devices.AddOrUpdate(normalized, device, (_, existing) =>
            {
                var copy = existing.Copy();
                if (!string.IsNullOrEmpty(name)) copy.Name = name;
                if (type.HasValue) copy.Type = deviceType;
                copy.MetadataTimestamp = timestamp;
                return copy;
            });

            return device;
        }

        #region 扫描实现

        private DeviceWatcher CreateWatcher(string selector, string type)
        {
            var properties = ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 5)
                ? RequestedProperties.Concat(new[] { LastSeenProperty })
                : RequestedProperties;
            var watcher = DeviceInformation.CreateWatcher(
                selector, properties, DeviceInformationKind.AssociationEndpoint);
            var endpoints = new Dictionary<string, DeviceInformation>(StringComparer.OrdinalIgnoreCase);

            watcher.Added += (s, info) =>
            {
                lock (_scanLock)
                {
                    if (!IsCurrentWatcher(watcher, type)) return;
                    endpoints[info.Id] = info;
                    OnWatcherAdded(info, type);
                }
            };
            watcher.Updated += (s, update) =>
            {
                lock (_scanLock)
                {
                    if (!IsCurrentWatcher(watcher, type) ||
                        !endpoints.TryGetValue(update.Id, out var info)) return;
                    OnWatcherUpdated(info, update, type);
                }
            };
            watcher.Removed += (s, update) =>
            {
                lock (_scanLock)
                {
                    if (!IsCurrentWatcher(watcher, type) ||
                        !endpoints.TryGetValue(update.Id, out var info)) return;
                    endpoints.Remove(update.Id);
                    SetWatcherConnection(GetAddressFromDeviceInfo(info), type, false);
                }
            };
            watcher.EnumerationCompleted += (s, e) =>
                LogHelper.WriteLine($"{type} 枚举完成，当前 {_devices.Count} 个设备");
            watcher.Stopped += (s, e) =>
            {
                lock (_scanLock)
                {
                    if (IsCurrentWatcher(watcher, type))
                        ClearWatcherConnections(type);
                }
            };
            return watcher;
        }

        private bool IsCurrentWatcher(DeviceWatcher watcher, string type)
        {
            return IsScanning && ReferenceEquals(watcher, type == "BLE" ? _leWatcher : _classicWatcher);
        }

        private void SyncWatchers()
        {
            var type = EffectiveBluetoothType;
            SyncDeviceWatcher(ref _classicWatcher, BluetoothClassicId, "Classic", WantsClassicEnumeration(type));
            SyncDeviceWatcher(ref _leWatcher, BluetoothLEId, "BLE", WantsBleEnumeration(type));
            if (!WantsBleEnumeration(type))
                StopAdvertisementWatcher();
            else if (_advWatcher == null)
                StartAdvertisementWatcher();
        }

        private static bool WantsClassicEnumeration(int type) => type == 0 || type == 1;

        private static bool WantsBleEnumeration(int type) => type == 0 || type == 2;

        private void SyncDeviceWatcher(ref DeviceWatcher watcher, string selector, string type, bool enabled)
        {
            if (!enabled)
            {
                StopDeviceWatcher(ref watcher, type);
                return;
            }
            if (!WatcherStopped(watcher)) return;

            StopDeviceWatcher(ref watcher, type);
            try
            {
                watcher = CreateWatcher(selector, type);
                watcher.Start();
            }
            catch (Exception ex)
            {
                StopDeviceWatcher(ref watcher, type);
                LogHelper.WriteLine($"启动 {type} 枚举失败: {ex.Message}");
            }
        }

        private void StartAdvertisementWatcher()
        {
            try
            {
                _advWatcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };

                try
                {
                    _advWatcher.SignalStrengthFilter.InRangeThresholdInDBm = -90;
                    _advWatcher.SignalStrengthFilter.OutOfRangeThresholdInDBm = -100;
                    _advWatcher.SignalStrengthFilter.OutOfRangeTimeout = TimeSpan.FromSeconds(5);
                    // 每秒上报一次这段时间的平均 RSSI，避免每包都进来时弱包把设备判成离开。
                    _advWatcher.SignalStrengthFilter.SamplingInterval = TimeSpan.Zero;

                }
                catch { }

                TryApplyLowLatency(_advWatcher);
                _advWatcher.Received += AdvWatcher_Received;
                _advWatcher.Start();
                LogHelper.WriteLine("BLE 广播扫描（Active + RSSI 滤波）已启动");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"启动广播扫描失败: {ex.Message}");
            }
        }

        private static void TryApplyLowLatency(BluetoothLEAdvertisementWatcher watcher)
        {
            try
            {
                var prop = watcher.GetType().GetProperty("ScanParameters");
                if (prop == null) return;
                var method = prop.PropertyType.GetMethod("LowLatency",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (method == null) return;
                prop.SetValue(watcher, method.Invoke(null, null));
                LogHelper.WriteLine("BLE 扫描参数: LowLatency");
            }
            catch { }
        }

        private void RestartAdvertisementWatcher(string reason)
        {
            lock (_scanLock)
            {
                if (!IsScanning || _isDisposed || !WantsBleEnumeration(EffectiveBluetoothType)) return;
                if (ElapsedSeconds(_lastAdvRestart) < RecoveryIntervalSeconds) return;
                _lastAdvRestart = Stopwatch.GetTimestamp();
                LogHelper.WriteLine($"恢复 BLE 广播扫描: {reason}");
                StopAdvertisementWatcher();
                StartAdvertisementWatcher();
            }
        }

        private void AdvWatcher_Received(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            // WinRT reports 127 for out-of-range devices.
            if (!IsValidRssi(args.RawSignalStrengthInDBm)) return;
            var address = BluetoothDiscover.FormatFromUlong(args.BluetoothAddress);
            if (string.IsNullOrEmpty(address)) return;

            var name = args.Advertisement?.LocalName;
            var observedAt = args.Timestamp.UtcDateTime;
            var rssi = AverageRssi(address, args.RawSignalStrengthInDBm);
            int? battery = null;
            var charge = 0;            
            var readBattery = TryReadBattery(args.Advertisement, out var percent, out charge);
            if (readBattery)
                battery = percent;
            bool cleared = false;
            lock (_scanLock)
            {
                if (!IsScanning || !ReferenceEquals(sender, _advWatcher)) return;
                var signalTime = GetSignalTimestamp(observedAt, DateTime.UtcNow, Stopwatch.GetTimestamp());
                if (!signalTime.HasValue) return;
                if (signalTime.Value > _lastAdvertisement)
                {
                    _lastAdvertisement = signalTime.Value;
                    if (ElapsedSeconds(_lastAdvertisement) <= ScanSilenceThresholdSeconds)
                        ClearStall();
                }
                Upsert(address, name, rssi, "BLE", null, observedAt, signalTime: signalTime);
                // 这一包没有电量时不立刻改显示。连续 5 秒都检测不到，再清掉上次电量。
                cleared = ApplyBattery(address, battery, charge, observedAt);
            }
            if (battery.HasValue)
                BatteryObserved?.Invoke(address, battery.Value, charge);
            else if (cleared)
                BatteryObserved?.Invoke(address, null, 0);
        }

        private void OnWatcherAdded(DeviceInformation deviceInfo, string type)
        {
            var address = GetAddressFromDeviceInfo(deviceInfo);
            if (string.IsNullOrEmpty(address)) return;
            NoteWatcherActivity();

            if (deviceInfo.Properties.ContainsKey(IsConnectedProperty))
                SetWatcherConnection(address, type, GetIsConnected(deviceInfo.Properties));
            RecordWatcherMetadata(address, deviceInfo.Name, type, deviceInfo.Properties);
            RecordWatcherSignal(address, type, deviceInfo.Properties, classicRssiUpdated: false);
        }

        private void OnWatcherUpdated(DeviceInformation info, DeviceInformationUpdate update, string type)
        {
            bool addressUpdated = update.Properties.ContainsKey(DeviceAddressProperty);
            var previousAddress = addressUpdated ? GetAddressFromDeviceInfo(info) : null;
            info.Update(update);
            var address = GetAddressFromDeviceInfo(info);
            if (addressUpdated && !string.Equals(previousAddress, address, StringComparison.OrdinalIgnoreCase))
                SetWatcherConnection(previousAddress, type, false);
            if (string.IsNullOrEmpty(address)) return;
            NoteWatcherActivity();

            if (addressUpdated || update.Properties.ContainsKey(IsConnectedProperty))
                SetWatcherConnection(address, type, GetIsConnected(info.Properties));
            if (addressUpdated || update.Properties.ContainsKey(IsPairedProperty))
                RecordWatcherMetadata(address, info.Name, type, info.Properties);

            // Windows may send the observation time and RSSI in separate updates.
            if (update.Properties.ContainsKey(LastSeenProperty) || update.Properties.ContainsKey(SignalStrengthProperty))
                RecordWatcherSignal(address, type, info.Properties,
                    classicRssiUpdated: type == "Classic" && update.Properties.ContainsKey(SignalStrengthProperty));
        }

        private void RecordWatcherMetadata(string address, string name, string type, IReadOnlyDictionary<string, object> properties)
        {
            bool? paired = properties.TryGetValue(IsPairedProperty, out var value) && value is bool state
                ? (bool?)state : null;
            Upsert(address, name, -100, type, paired, fromWatcher: true);
        }

        private void RecordWatcherSignal(string address, string type, IReadOnlyDictionary<string, object> properties,
            bool classicRssiUpdated)
        {
            if (!TryGetRssi(properties, out var rssi) || !IsValidRssi(rssi)) return;

            var now = DateTime.UtcNow;
            if (classicRssiUpdated)
            {
                // 这次事件本身带了信号强度。经典驱动常不带 LastSeen，或在新 RSSI 旁边留下更旧的缓存时间。
                Upsert(address, null, rssi, type, null, now);
                return;
            }
            if (properties.TryGetValue(LastSeenProperty, out var value) && value is DateTimeOffset lastSeen &&
                lastSeen != DateTimeOffset.MinValue)
            {
                // Added can replay a cached observation. Keep its original age.
                var observedAt = lastSeen.UtcDateTime;
                if (_devices.TryGetValue(address, out var previous) &&
                    observedAt <= previous.LastSeen)
                    return;
                if (observedAt <= now)
                    Upsert(address, null, rssi, type, null, observedAt);
            }
        }

        private static double ElapsedSeconds(long timestamp) => timestamp == NoTimestamp
            ? double.PositiveInfinity : (Stopwatch.GetTimestamp() - (double)timestamp) / Stopwatch.Frequency;

        private static long? GetSignalTimestamp(DateTime observedUtc, DateTime nowUtc, long received)
        {
            if (observedUtc == DateTime.MinValue || observedUtc > nowUtc) return null;
            // Preserve the sample's original age at receipt, then use only the monotonic clock.
            var elapsedTicks = (nowUtc - observedUtc).TotalSeconds * Stopwatch.Frequency;
            return received - (long)Math.Min(elapsedTicks, long.MaxValue / 2.0);
        }

        private static bool IsValidRssi(short rssi) => rssi > -127 && rssi < 0;

        private bool IsPinned(string address)
        {
            return !string.IsNullOrEmpty(address) && _pinned.Contains(address);
        }

        private ConcurrentDictionary<string, byte> WatcherConnections(string type)
        {
            return type == "BLE" ? _leConnections : _classicConnections;
        }

        private void SetWatcherConnection(string address, string type, bool connected)
        {
            if (string.IsNullOrEmpty(address)) return;
            var connections = WatcherConnections(type);
            if (connected)
                connections[address] = 1;
            else
                connections.TryRemove(address, out _);
            RefreshConnectionState(address);
        }

        private void RefreshConnectionState(string address)
        {
            var connected = IsConnected(address);
            if (_devices.TryGetValue(address, out var device) && device.IsConnected != connected)
            {
                _devices.AddOrUpdate(address, device, (_, current) =>
                {
                    var copy = current.Copy();
                    copy.IsConnected = connected;
                    return copy;
                });
                LogHelper.WriteLine($"蓝牙连接变化: {address} {(connected ? "已连接" : "已断开")}");
            }
        }

        private bool HasConnectedPinned()
        {
            foreach (var addr in _pinned)
            {
                if (IsConnected(addr))
                    return true;
            }
            return false;
        }

        private void KeepAliveTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            // Avoid overlapping timer callbacks when a driver is slow.
            string[] autoConnect = null;
            if (!Monitor.TryEnter(_scanLock)) return;
            try
            {
                if (!IsScanning || _isDisposed) return;
                PollHeldConnections();
                var scanType = EffectiveBluetoothType;
                bool enumerationStopped =
                    (WantsClassicEnumeration(scanType) && WatcherStopped(_classicWatcher)) ||
                    (WantsBleEnumeration(scanType) && WatcherStopped(_leWatcher));
                if (enumerationStopped && ElapsedSeconds(_lastWatcherRestart) >= RecoveryIntervalSeconds)
                {
                    _lastWatcherRestart = Stopwatch.GetTimestamp();
                    LogHelper.WriteLine("恢复已停止的蓝牙设备枚举");
                    SyncWatchers();
                }
                if (WantsBleEnumeration(scanType) &&
                    (AdvertisementWatcherDown(_advWatcher) ||
                     ScanSilenceSeconds >= ScanSilenceThresholdSeconds))
                    RestartAdvertisementWatcher("stopped or no advertisements");
                if (_pinnedAttachGeneration != _scanGeneration &&
                    ElapsedSeconds(_lastPinnedAttach) >= RecoveryIntervalSeconds &&
                    _pinned.Concat(_autoConnect).Any(address =>
                        !_heldLe.ContainsKey(address) && !_heldClassic.ContainsKey(address)))
                    AttachPinnedDevices();
                if (_autoConnect.Count > 0)
                    autoConnect = _autoConnect.ToArray();
            }
            catch (Exception ex) { LogHelper.WriteLine($"蓝牙扫描恢复失败: {ex.Message}"); }
            finally { Monitor.Exit(_scanLock); }
            if (autoConnect != null)
            {
                ScheduleAutoConnect(autoConnect);
                KickClassicConnectionRefresh(autoConnect);
            }
        }

        private static bool AdvertisementWatcherDown(BluetoothLEAdvertisementWatcher watcher)
        {
            return watcher == null || watcher.Status == BluetoothLEAdvertisementWatcherStatus.Aborted ||
                   watcher.Status == BluetoothLEAdvertisementWatcherStatus.Stopped;
        }

        private static bool WatcherStopped(DeviceWatcher watcher)
        {
            return watcher == null || watcher.Status == DeviceWatcherStatus.Aborted ||
                   watcher.Status == DeviceWatcherStatus.Stopped;
        }

        private void PollHeldConnections()
        {
            foreach (var address in _heldLe.Keys.Concat(_heldClassic.Keys))
                RefreshConnectionState(address);
        }

        private void AttachPinnedDevices()
        {
            if (!IsScanning || _isDisposed || (_pinned.Count == 0 && _autoConnect.Count == 0)) return;
            var generation = _scanGeneration;
            if (_pinnedAttachGeneration == generation)
            {
                _attachPinnedAgain = true;
                return;
            }

            _pinnedAttachGeneration = generation;
            _lastPinnedAttach = Stopwatch.GetTimestamp();
            Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(AttachPairedLeAsync(generation), AttachPairedClassicAsync(generation))
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"绑定设备连接监听失败: {ex.Message}");
                }
                finally
                {
                    CompletePinnedAttach(generation);
                }
            });
        }

        private void CompletePinnedAttach(int generation)
        {
            lock (_scanLock)
            {
                if (_pinnedAttachGeneration != generation) return;
                _pinnedAttachGeneration = null;
                if (!_attachPinnedAgain) return;
                _attachPinnedAgain = false;
                AttachPinnedDevices();
            }
        }

        private async Task AttachPairedLeAsync(int generation)
        {
            var found = await DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), new[] { DeviceAddressProperty })
                .AsTask().ConfigureAwait(false);
            foreach (var info in found)
            {
                if (generation != _scanGeneration) return;
                var address = GetAddressFromDeviceInfo(info);
                if (!IsPinned(address) || _heldLe.ContainsKey(address)) continue;

                var dev = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask().ConfigureAwait(false);
                if (dev == null) continue;
                lock (_scanLock)
                {
                    if (!IsScanning || generation != _scanGeneration || !IsPinned(address) || !_heldLe.TryAdd(address, dev))
                    {
                        dev.Dispose();
                        continue;
                    }
                    try
                    {
                        dev.ConnectionStatusChanged += OnHeldLeConnectionChanged;
                        Upsert(address, info.Name, -100, "BLE", true);
                    }
                    catch
                    {
                        ReleaseHeldLe(address);
                        throw;
                    }
                }
            }
        }

        private async Task AttachPairedClassicAsync(int generation)
        {
            var found = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                new[] { DeviceAddressProperty, IsConnectedProperty })
                .AsTask().ConfigureAwait(false);
            foreach (var info in found)
            {
                if (generation != _scanGeneration) return;
                var address = GetAddressFromDeviceInfo(info);
                if (IsAutoConnect(address))
                {
                    bool? aep = info.Properties != null && info.Properties.ContainsKey(IsConnectedProperty)
                        ? GetIsConnected(info.Properties)
                        : (bool?)null;
                    NoteAutoConnectLink(address, aep, ReadNativeClassicConnected(address));
                }
                if (!ShouldHoldClassic(address) || _heldClassic.ContainsKey(address)) continue;

                var dev = await BluetoothDevice.FromIdAsync(info.Id).AsTask().ConfigureAwait(false);
                if (dev == null) continue;
                lock (_scanLock)
                {
                    if (!IsScanning || generation != _scanGeneration || !IsPinned(address) || !_heldClassic.TryAdd(address, dev))
                    {
                        dev.Dispose();
                        continue;
                    }
                    try
                    {
                        dev.ConnectionStatusChanged += OnHeldClassicConnectionChanged;
                        Upsert(address, info.Name, -100, "Classic", true);
                    }
                    catch
                    {
                        ReleaseHeldClassic(address);
                        throw;
                    }
                }
            }
        }

        private void OnHeldLeConnectionChanged(BluetoothLEDevice sender, object args)
        {
            lock (_scanLock)
            {
                if (!IsScanning || sender == null) return;
                try
                {
                    var address = BluetoothDiscover.FormatFromUlong(sender.BluetoothAddress);
                    if (!_heldLe.TryGetValue(address, out var current) || !ReferenceEquals(sender, current)) return;
                    RefreshConnectionState(address);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"BLE 连接状态读取失败: {ex.Message}");
                }
            }
        }

        private void OnHeldClassicConnectionChanged(BluetoothDevice sender, object args)
        {
            lock (_scanLock)
            {
                if (!IsScanning || sender == null) return;
                try
                {
                    var address = BluetoothDiscover.FormatFromUlong(sender.BluetoothAddress);
                    if (!_heldClassic.TryGetValue(address, out var current) || !ReferenceEquals(sender, current)) return;
                    RefreshConnectionState(address);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"经典蓝牙连接状态读取失败: {ex.Message}");
                }
            }
        }

        private void ReleaseUnpinnedHolds()
        {
            foreach (var key in _heldLe.Keys.ToArray())
            {
                if (!IsPinned(key))
                    ReleaseHeldLe(key);
            }
            foreach (var key in _heldClassic.Keys.ToArray())
            {
                if (!ShouldHoldClassic(key))
                    ReleaseHeldClassic(key);
            }
        }

        private void ReleaseHeldDevices()
        {
            foreach (var key in _heldLe.Keys.ToArray())
                ReleaseHeldLe(key);
            foreach (var key in _heldClassic.Keys.ToArray())
            {
                // 停止监控时保留已经打开的自动连接，只放开还没有链路的设备对象。
                if (_classicSockets.ContainsKey(key)) continue;
                ReleaseHeldClassic(key);
            }
        }

        private void ReleaseHeldLe(string address)
        {
            if (!_heldLe.TryRemove(address, out var dev) || dev == null) return;
            try { dev.ConnectionStatusChanged -= OnHeldLeConnectionChanged; } catch { }
            try { dev.Dispose(); } catch { }
            RefreshConnectionState(address);
        }

        private void ReleaseHeldClassic(string address)
        {
            if (!_heldClassic.TryRemove(address, out var dev) || dev == null) return;
            try { dev.ConnectionStatusChanged -= OnHeldClassicConnectionChanged; } catch { }
            try { dev.Dispose(); } catch { }
            RefreshConnectionState(address);
        }

        private static void UpdatePairing(BluetoothDeviceModel device, string type, bool? paired, bool fromWatcher)
        {
            // An asynchronous paired-device enumeration may return after a newer watcher update.
            if (!paired.HasValue) return;
            if (type == "Classic")
            {
                if (fromWatcher || !device.ClassicPairing.HasValue)
                    device.ClassicPairing = paired;
            }
            else if (fromWatcher || !device.BlePairing.HasValue)
            {
                device.BlePairing = paired;
            }
            device.IsPaired = device.ClassicPairing == true || device.BlePairing == true;
        }

        private void Upsert(string address, string name, short rssi, string type, bool? paired,
            DateTime observedAt = default, bool fromWatcher = false, long? signalTime = null)
        {
            var isNew = !_devices.ContainsKey(address);
            var isConnected = IsConnected(address);
            var timestamp = Stopwatch.GetTimestamp();
            signalTime = signalTime ?? GetSignalTimestamp(observedAt, DateTime.UtcNow, timestamp);
            var discovered = new BluetoothDeviceModel
            {
                Name = name ?? "",
                Address = address,
                Rssi = rssi,
                Type = type,
                IsConnected = isConnected,
                LastSeen = signalTime.HasValue ? observedAt : DateTime.MinValue,
                SignalTimestamp = signalTime,
                MetadataTimestamp = timestamp
            };
            UpdatePairing(discovered, type, paired, fromWatcher);
            var device = _devices.AddOrUpdate(address, discovered,
                (_, previous) =>
                {
                    var existing = previous.Copy();
                    if (!string.IsNullOrEmpty(name))
                        existing.Name = name;
                    UpdatePairing(existing, type, paired, fromWatcher);
                    if (signalTime.HasValue && observedAt != existing.LastSeen &&
                        (!existing.SignalTimestamp.HasValue || signalTime.Value > existing.SignalTimestamp.Value))
                    {
                        existing.Rssi = rssi;
                        existing.LastSeen = observedAt;
                        existing.SignalTimestamp = signalTime;
                        existing.Type = type;
                    }
                    else if (existing.LastSeen == DateTime.MinValue)
                        existing.Type = type;
                    existing.IsConnected = isConnected;
                    existing.MetadataTimestamp = timestamp;
                    return existing;
                });

            if (isNew)
            {
                DeviceDiscovered?.Invoke(this, device);
                LogHelper.WriteLine($"发现设备: {device.DisplayName} [{address}] {rssi}dBm {(device.IsPaired ? "(已配对)" : "")}");
            }
            else if (signalTime.HasValue && device.SignalTimestamp == signalTime)
            {
                DeviceUpdated?.Invoke(this, device);
            }
        }

        private bool ApplyBattery(string address, int? batteryPercent, int chargeState, DateTime observedAt)
        {
            if (observedAt == DateTime.MinValue) return false;
            var cleared = false;
            var now = DateTime.Now;
            _devices.AddOrUpdate(address,
                new BluetoothDeviceModel
                {
                    Address = address,
                    Rssi = -100,
                    LastSeen = observedAt,
                    BatteryPercent = batteryPercent,
                    ChargeState = batteryPercent.HasValue ? chargeState : 0,
                    BatterySeen = batteryPercent.HasValue ? now : DateTime.MinValue
                },
                (_, previous) =>
                {
                    var existing = previous.Copy();
                    if (batteryPercent.HasValue)
                    {
                        existing.BatteryPercent = batteryPercent;
                        existing.ChargeState = chargeState;
                        existing.BatterySeen = now;
                    }
                    else if (existing.ExpireBattery(now))
                        cleared = true;
                    return existing;
                });
            return cleared;
        }

        private short AverageRssi(string address, short rssi)
        {
            var window = _rssiWindows.GetOrAdd(address, _ => new RssiWindow());
            var now = DateTime.Now;
            window.Add(rssi, now);
            return window.TryGetStrongest(now, out var strongest) ? strongest : rssi;
        }

        private static bool TryReadBattery(BluetoothLEAdvertisement advertisement, out int percent, out int charge)
        {
            percent = 0;
            charge = 0;
            if (advertisement == null) return false;

            var uuids = new List<string>();
            var serviceUuids = advertisement.ServiceUuids;
            if (serviceUuids != null)
            {
                foreach (var uuid in serviceUuids)
                    uuids.Add(uuid.ToString("N"));
            }

            var sections = new List<UuidBattery.Section>();
            var dataSections = advertisement.DataSections;
            if (dataSections != null)
            {
                foreach (var section in dataSections)
                {
                    var buffer = section.Data;
                    if (buffer == null || buffer.Length == 0) continue;
                    var bytes = new byte[(int)buffer.Length];
                    using (var reader = DataReader.FromBuffer(buffer))
                        reader.ReadBytes(bytes);
                    sections.Add(new UuidBattery.Section(section.DataType, bytes));
                }
            }

            return UuidBattery.TryRead(uuids, sections, out percent, out charge);
        }

        private void LoadPairedDevices(int generation, int type)
        {
            Task.Run(() =>
            {
                try
                {
                    if (WantsClassicEnumeration(type))
                        LoadClassicPaired(generation);
                    if (WantsBleEnumeration(type))
                        LoadBlePaired(generation);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"加载已配对设备失败: {ex.Message}");
                }
            });
        }

        private void LoadClassicPaired(int generation)
        {
            try
            {
                using (var client = new BluetoothClient())
                {
                    foreach (var device in client.PairedDevices)
                    {
                        var address = BluetoothDiscover.FormatMacAddress(device.DeviceAddress.ToString());
                        if (string.IsNullOrEmpty(address)) continue;
                        RecordPairedDevice(generation, address, device.DeviceName, "Classic");
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"加载经典已配对失败: {ex.Message}");
            }
        }

        private void LoadBlePaired(int generation)
        {
            try
            {
                var selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                var found = DeviceInformation.FindAllAsync(selector).AsTask().GetAwaiter().GetResult();
                foreach (var info in found)
                {
                    var address = GetAddressFromDeviceInfo(info) ?? BluetoothDiscover.NormalizeAddress(info.Id);
                    if (string.IsNullOrEmpty(address)) continue;
                    RecordPairedDevice(generation, address, info.Name, "BLE");
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"加载 BLE 已配对失败: {ex.Message}");
            }
        }

        private void RecordPairedDevice(int generation, string address, string name, string type)
        {
            lock (_scanLock)
            {
                if (IsScanning && generation == _scanGeneration)
                    Upsert(address, name, -100, type, true);
            }
        }

        private void RetainPinnedAndPaired()
        {
            var keep = _devices
                .Where(kv => kv.Value.IsPaired || IsPinned(kv.Key))
                .ToList();

            _devices.Clear();
            foreach (var kv in keep)
                _devices[kv.Key] = kv.Value;
        }

        private void CleanupTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            if (!IsScanning) return;
            var cutoff = Stopwatch.GetTimestamp() - DeviceTimeoutSeconds * Stopwatch.Frequency;
            var timeoutDevices = _devices
                .Where(kv =>
                    !kv.Value.IsPaired &&
                    !kv.Value.IsConnected &&
                    !IsPinned(kv.Key) &&
                    (kv.Value.SignalTimestamp ?? kv.Value.MetadataTimestamp) < cutoff)
                .ToList();

            foreach (var entry in timeoutDevices)
            {
                // Remove only the snapshot that expired. A packet may have replaced it.
                if (((ICollection<KeyValuePair<string, BluetoothDeviceModel>>)_devices).Remove(entry))
                {
                    _rssiWindows.TryRemove(entry.Key, out _);
                    LogHelper.WriteLine($"设备超时移除: {entry.Value.DisplayName} [{entry.Key}]");
                }
            }
        }

        #endregion

        #region 辅助

        private void StopWatchers()
        {
            StopDeviceWatcher(ref _classicWatcher, "Classic");
            StopDeviceWatcher(ref _leWatcher, "BLE");
            StopAdvertisementWatcher();
        }

        private void StopAdvertisementWatcher()
        {
            StopAdvertisementWatcher(ref _advWatcher, AdvWatcher_Received);
        }

        private static void StopAdvertisementWatcher(ref BluetoothLEAdvertisementWatcher watcher,
            TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs> handler)
        {
            var current = watcher;
            watcher = null;
            if (current == null) return;
            try
            {
                current.Received -= handler;
                if (current.Status == BluetoothLEAdvertisementWatcherStatus.Started) current.Stop();
            }
            catch { }
        }

        private void StopDeviceWatcher(ref DeviceWatcher watcher, string type)
        {
            var oldWatcher = watcher;
            watcher = null;
            ClearWatcherConnections(type);

            if (oldWatcher != null)
            {
                try
                {
                    if (oldWatcher.Status == DeviceWatcherStatus.Started ||
                        oldWatcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                    {
                        oldWatcher.Stop();
                    }
                }
                catch { }
            }

            if (type == "Classic" && oldWatcher != null && _autoConnect.Count > 0)
                KickClassicConnectionRefresh(_autoConnect.ToArray());
        }

        private void ClearWatcherConnections(string type)
        {
            var connections = WatcherConnections(type);
            foreach (var address in connections.Keys.ToArray())
            {
                if (type == "Classic" && IsAutoConnect(address)) continue;
                SetWatcherConnection(address, type, false);
            }
        }

        private static string TypeLabel(int type)
        {
            switch (type)
            {
                case 0: return "全部";
                case 2: return "BLE";
                case 3: return "仅自动连接";
                default: return "经典蓝牙";
            }
        }

        private static string GetAddressFromDeviceInfo(DeviceInformation deviceInfo)
        {
            string raw = null;
            if (deviceInfo.Properties != null &&
                deviceInfo.Properties.TryGetValue(DeviceAddressProperty, out var addrObj))
            {
                raw = addrObj?.ToString();
            }

            var norm = BluetoothDiscover.NormalizeAddress(raw);
            if (!string.IsNullOrEmpty(norm)) return norm;
            return BluetoothDiscover.NormalizeAddress(deviceInfo.Id);
        }

        private static bool TryGetRssi(IReadOnlyDictionary<string, object> props, out short rssi)
        {
            rssi = 0;
            if (props == null) return false;
            if (!props.TryGetValue(SignalStrengthProperty, out var val) || val == null) return false;
            try
            {
                var n = Convert.ToInt32(val);
                rssi = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, n));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool GetIsConnected(IReadOnlyDictionary<string, object> props)
        {
            return GetBool(props, IsConnectedProperty);
        }

        private static bool GetBool(IReadOnlyDictionary<string, object> props, string key)
        {
            if (props == null) return false;
            if (!props.TryGetValue(key, out var val) || val == null) return false;
            try { return Convert.ToBoolean(val); }
            catch { return false; }
        }

        private void KickClassicConnectionRefresh(string[] addresses)
        {
            if (addresses == null || addresses.Length == 0 || !IsScanning || _isDisposed) return;
            if (Interlocked.CompareExchange(ref _classicStateRefreshBusy, 1, 0) != 0) return;
            var snapshot = addresses;
            Task.Run(async () =>
            {
                try { await RefreshClassicConnectionAsync(snapshot).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref _classicStateRefreshBusy, 0); }
            });
        }

        /// <summary>
        /// 经典音频连上时，WinRT 的 ConnectionStatus 经常仍是断开。
        /// 这里同时读 Aep.IsConnected 和协议栈的 fConnected，任一为真即算已连接。
        /// </summary>
        private async Task RefreshClassicConnectionAsync(string[] addresses)
        {
            if (!IsScanning || _isDisposed || addresses == null) return;
            var wanted = addresses
                .Select(BluetoothDiscover.NormalizeAddress)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (wanted.Length == 0) return;

            var aep = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var found = await DeviceInformation.FindAllAsync(
                    BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                    new[] { DeviceAddressProperty, IsConnectedProperty }).AsTask().ConfigureAwait(false);
                if (found != null)
                {
                    foreach (var info in found)
                    {
                        var address = GetAddressFromDeviceInfo(info);
                        if (string.IsNullOrEmpty(address)) continue;
                        if (info.Properties == null || !info.Properties.ContainsKey(IsConnectedProperty)) continue;
                        aep[address] = GetIsConnected(info.Properties);
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"经典设备连接状态刷新失败: {ex.Message}");
            }

            if (!IsScanning || _isDisposed) return;
            foreach (var address in wanted)
            {
                bool? reported = aep.TryGetValue(address, out var value) ? value : (bool?)null;
                NoteAutoConnectLink(address, reported, ReadNativeClassicConnected(address));
            }
        }

        private void NoteAutoConnectLink(string address, bool? aep, bool? native)
        {
            if (!IsAutoConnect(address)) return;
            bool? reported = aep;
            if (native == true) reported = true;
            else if (reported == null) reported = native;
            if (reported == null) return;
            SetWatcherConnection(address, "Classic", reported.Value);
        }

        private static bool? ReadNativeClassicConnected(string address)
        {
            var id = ToBluetoothAddress(address);
            if (id == 0) return null;
            try
            {
                var info = new BluetoothDeviceInfo(new BluetoothAddress(id));
                info.Refresh();
                return info.Connected;
            }
            catch
            {
                return null;
            }
        }

        private void ScheduleAutoConnect(string[] addresses)
        {
            if (!IsScanning || _isDisposed || addresses == null) return;
            var now = DateTime.UtcNow;
            foreach (var address in addresses)
            {
                if (!IsAutoConnect(address)) continue;
                if (_audioReady.ContainsKey(address))
                {
                    // 启用成功后再调用一次会把正在建立的音频拆掉，所以只有确认曾经连上又断开才重来。
                    var native = ReadNativeClassicConnected(address);
                    var system = IsSystemConnected(address);
                    if (native == true || system)
                    {
                        _audioSeenLink[address] = 1;
                        _audioDownSince.TryRemove(address, out _);
                        continue;
                    }
                    if (!_audioSeenLink.ContainsKey(address) || native != false || system)
                        continue;
                    if (!_audioDownSince.TryGetValue(address, out var downSince))
                    {
                        _audioDownSince[address] = now;
                        continue;
                    }
                    if ((now - downSince).TotalSeconds < AudioDisconnectConfirmSeconds) continue;
                    _audioReady.TryRemove(address, out _);
                    _audioSeenLink.TryRemove(address, out _);
                    _audioDownSince.TryRemove(address, out _);
                }
                else if (IsKnownNonAudio(address))
                {
                    if (_classicSockets.TryGetValue(address, out var link))
                    {
                        // 还没重新拿到设备对象时，不能把已打开的连接当成断开。
                        if (!IsLinkDown(address, link)) continue;
                        if ((now - link.OpenedUtc).TotalSeconds < AutoConnectRetrySeconds) continue;
                        if (_classicSockets.TryRemove(address, out var stale))
                            stale.Dispose();
                    }
                    else if (IsSystemConnected(address)) continue;
                }
                if (_nextConnectAttempt.TryGetValue(address, out var next) && next > now) continue;
                if (!_connectInFlight.TryAdd(address, 1)) continue;
                var captured = address;
                Task.Run(() => ConnectClassicAsync(captured));
            }
        }

        private bool IsKnownNonAudio(string address)
        {
            return _audioProfiles.TryGetValue(address, out var profiles) && profiles.Length == 0;
        }

        /// <summary>
        /// 耳机要和手动点「连接」一样，同时启用音频接收和免提，声音才会马上出来。
        /// 只拉起普通链路时，系统会先显示「已连接」，要过一会儿才补上音频。
        /// 返回空数组表示这台设备没有这些配置，调用方再退回普通链路。
        /// </summary>
        private Guid[] EnableAudioProfiles(string address)
        {
            if (_audioProfiles.TryGetValue(address, out var cached))
            {
                if (cached.Length == 0) return Array.Empty<Guid>();
                return EnableListedProfiles(address, cached, null, false);
            }

            BluetoothDeviceInfo info;
            try
            {
                var id = ToBluetoothAddress(address);
                if (id == 0) return Array.Empty<Guid>();
                info = new BluetoothDeviceInfo(new BluetoothAddress(id));
                info.Refresh();
            }
            catch (Exception ex)
            {
                LogConnectOnce(address, $"经典设备 {address} 读取音频配置失败: {ex.Message}");
                return null;
            }

            IReadOnlyCollection<Guid> installed = null;
            try { installed = info.InstalledServices; }
            catch (Exception ex)
            {
                LogConnectOnce(address, $"经典设备 {address} 读取已安装服务失败: {ex.Message}");
                return null;
            }

            if (installed != null && installed.Count > 0 && _serviceLogged.TryAdd(address, 1))
                LogHelper.WriteLine($"经典设备 {address} 已安装服务: {string.Join("、", installed.Select(ProfileName))}");

            var known = installed != null && installed.Count > 0;
            var targets = known
                ? SelectHeadsetProfiles(installed)
                : new[] { AudioSinkService, HandsfreeService, HeadsetService };
            if (known && targets.Length == 0)
            {
                _audioProfiles[address] = Array.Empty<Guid>();
                return Array.Empty<Guid>();
            }
            return EnableListedProfiles(address, targets, info, true);
        }

        private Guid[] EnableListedProfiles(string address, Guid[] targets, BluetoothDeviceInfo info, bool cacheWhenAbsent)
        {
            if (info == null)
            {
                try
                {
                    var id = ToBluetoothAddress(address);
                    if (id == 0) return null;
                    info = new BluetoothDeviceInfo(new BluetoothAddress(id));
                    info.Refresh();
                }
                catch (Exception ex)
                {
                    LogConnectOnce(address, $"经典设备 {address} 读取音频配置失败: {ex.Message}");
                    return null;
                }
            }

            var linked = IsRadioConnected(address);
            if (!linked)
            {
                // 服务已经是启用时，再启用一次会立刻成功，但不会去呼叫耳机。
                // 先关掉再打开，才会像手动点连接那样把链路拉起来。
                LogHelper.WriteLine($"经典设备 {address} 正在连接{DescribeProfiles(targets)}");
                foreach (var service in targets)
                {
                    if (SkipHeadset(service, targets)) continue;
                    TrySetService(info, address, service, false);
                }
            }

            var enabled = new List<Guid>();
            var absent = 0;
            var transient = false;
            foreach (var service in targets)
            {
                if (SkipHeadset(service, enabled)) continue;
                switch (TrySetService(info, address, service, true))
                {
                    case ServiceChange.Changed:
                        enabled.Add(service);
                        LogHelper.WriteLine($"经典设备 {address} 已启用{ProfileName(service)}");
                        break;
                    case ServiceChange.Already:
                        enabled.Add(service);
                        break;
                    case ServiceChange.Absent:
                        absent++;
                        break;
                    default:
                        transient = true;
                        break;
                }
            }

            if (enabled.Count == 0)
            {
                if (cacheWhenAbsent && !transient && absent == targets.Length)
                {
                    _audioProfiles[address] = Array.Empty<Guid>();
                    return Array.Empty<Guid>();
                }
                return null;
            }

            var chosen = enabled.ToArray();
            StoreEnabledProfiles(address, chosen);
            if (!linked && !WaitUntilRadioConnected(address, TimeSpan.FromSeconds(12)))
            {
                LogConnectOnce(address, $"经典设备 {address} 音频配置已打开，耳机仍未连上，稍后重试");
                return null;
            }
            if (!transient)
                _audioProfiles[address] = chosen;
            return transient ? null : chosen;
        }

        private static bool SkipHeadset(Guid service, IEnumerable<Guid> others)
        {
            if (service != HeadsetService || others == null) return false;
            foreach (var other in others)
            {
                if (other == HandsfreeService) return true;
            }
            return false;
        }

        private bool StoreEnabledProfiles(string address, Guid[] profiles)
        {
            lock (_scanLock)
            {
                if (_isDisposed || !IsAutoConnect(address)) return false;
                _enabledProfiles[address] = profiles;
                return true;
            }
        }

        private bool IsRadioConnected(string address)
        {
            return ReadNativeClassicConnected(address) == true;
        }

        private bool WaitUntilRadioConnected(string address, TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                if (_isDisposed || !IsAutoConnect(address)) return false;
                if (IsRadioConnected(address)) return true;
                Thread.Sleep(500);
            }
            return IsRadioConnected(address);
        }

        private enum ServiceChange
        {
            Changed,
            Already,
            Absent,
            Failed
        }

        private ServiceChange TrySetService(BluetoothDeviceInfo info, string address, Guid service, bool enable)
        {
            try
            {
                info.SetServiceState(service, enable);
                return ServiceChange.Changed;
            }
            catch (Exception ex)
            {
                if (IsAlreadyInState(ex)) return ServiceChange.Already;
                if (IsServiceAbsent(ex)) return ServiceChange.Absent;
                LogConnectOnce(address, $"经典设备 {address} {(enable ? "启用" : "关闭")}{ProfileName(service)}失败: {ex.Message}");
                return ServiceChange.Failed;
            }
        }

        private static Guid[] SelectHeadsetProfiles(IEnumerable<Guid> installed)
        {
            var set = new HashSet<Guid>(installed ?? Enumerable.Empty<Guid>());
            var list = new List<Guid>();
            if (set.Contains(AudioSinkService)) list.Add(AudioSinkService);
            if (set.Contains(HandsfreeService)) list.Add(HandsfreeService);
            else if (set.Contains(HeadsetService)) list.Add(HeadsetService);
            return list.ToArray();
        }

        private static void DisableAudioProfiles(string address, Guid[] profiles)
        {
            if (profiles == null || profiles.Length == 0) return;
            var id = ToBluetoothAddress(address);
            if (id == 0) return;
            try
            {
                var info = new BluetoothDeviceInfo(new BluetoothAddress(id));
                info.Refresh();
                foreach (var service in profiles)
                {
                    try { info.SetServiceState(service, false); }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLine($"经典设备 {address} 断开{ProfileName(service)}失败: {ex.Message}");
                    }
                }
                LogHelper.WriteLine($"经典设备 {address} 已断开{DescribeProfiles(profiles)}");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"经典设备 {address} 断开音频失败: {ex.Message}");
            }
        }

        private static bool IsServiceAbsent(Exception ex)
        {
            return HasNativeCode(ex, 1060, 1168, 1169);
        }

        // 87 / E_INVALIDARG：服务已经是目标状态，不是“没有这项服务”。
        private static bool IsAlreadyInState(Exception ex)
        {
            return HasNativeCode(ex, 87);
        }

        private static bool HasNativeCode(Exception ex, params int[] codes)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                var win = current as System.ComponentModel.Win32Exception;
                if (win != null && Array.IndexOf(codes, win.NativeErrorCode) >= 0)
                    return true;
                var com = current as System.Runtime.InteropServices.COMException;
                if (com != null && Array.IndexOf(codes, com.HResult & 0xFFFF) >= 0)
                    return true;
            }
            return false;
        }

        private static string ProfileName(Guid service)
        {
            if (service == AudioSinkService) return "音频";
            if (service == HandsfreeService || service == HeadsetService) return "麦克风";
            try
            {
                return InTheHand.Net.Bluetooth.BluetoothService.GetName(service) ?? service.ToString();
            }
            catch
            {
                return service.ToString();
            }
        }

        private static string DescribeProfiles(Guid[] profiles)
        {
            var sink = false;
            var mic = false;
            if (profiles != null)
            {
                foreach (var service in profiles)
                {
                    if (service == AudioSinkService) sink = true;
                    if (service == HandsfreeService || service == HeadsetService) mic = true;
                }
            }
            if (sink && mic) return "麦克风和音频";
            if (sink) return "音频";
            if (mic) return "麦克风";
            return "音频配置";
        }

        private async Task ConnectClassicAsync(string address)
        {
            StreamSocket socket = null;
            BluetoothDevice temporary = null;
            ClassicConnection replaced = null;
            var stored = false;
            try
            {
                if (_isDisposed || !IsAutoConnect(address)) return;
                var audio = EnableAudioProfiles(address);
                if (audio == null)
                {
                    if (!IsAutoConnect(address)) return;
                    var count = _audioFailures.AddOrUpdate(address, 1, (_, n) => n + 1);
                    if (count < AudioConnectAttempts)
                    {
                        LogConnectOnce(address, $"经典设备 {address} 音频配置未完成，稍后重试");
                        ScheduleRetry(address);
                        return;
                    }
                    LogHelper.WriteLine($"经典设备 {address} 音频配置连接失败，改为保持链路");
                    _audioProfiles[address] = Array.Empty<Guid>();
                }
                else if (audio.Length > 0)
                {
                    _audioFailures.TryRemove(address, out _);
                    _audioReady[address] = 1;
                    _connectLog.TryRemove(address, out _);
                    _nextConnectAttempt.TryRemove(address, out _);
                    SetWatcherConnection(address, "Classic", true);
                    LogHelper.WriteLine($"经典设备 {address} 已连接{DescribeProfiles(audio)}");
                    return;
                }
                else
                {
                    _audioFailures.TryRemove(address, out _);
                }

                BluetoothDevice device = null;
                _heldClassic.TryGetValue(address, out device);
                if (device == null)
                {
                    var id = ToBluetoothAddress(address);
                    if (id == 0) return;
                    temporary = await BluetoothDevice.FromBluetoothAddressAsync(id).AsTask().ConfigureAwait(false);
                    device = temporary;
                }
                if (device == null)
                {
                    LogConnectOnce(address, $"经典设备 {address} 无法打开，稍后重试自动连接");
                    ScheduleRetry(address);
                    return;
                }
                if (device.ConnectionStatus == BluetoothConnectionStatus.Connected || IsSystemConnected(address))
                    return;

                var services = await device.GetRfcommServicesAsync().AsTask().ConfigureAwait(false);
                var service = services?.Services?.FirstOrDefault();
                if (service == null)
                {
                    LogConnectOnce(address, $"经典设备 {address} 没有 RFCOMM 服务，无法主动连接");
                    ScheduleRetry(address);
                    return;
                }

                socket = new StreamSocket();
                await socket.ConnectAsync(
                    service.ConnectionHostName,
                    service.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask().ConfigureAwait(false);

                lock (_scanLock)
                {
                    if (_isDisposed || !IsAutoConnect(address)) return;
                    _classicSockets.TryRemove(address, out replaced);
                    _classicSockets[address] = new ClassicConnection
                    {
                        Socket = socket,
                        TemporaryDevice = temporary,
                        OpenedUtc = DateTime.UtcNow
                    };
                    socket = null;
                    temporary = null;
                    stored = true;
                }
                replaced?.Dispose();
                replaced = null;
                _connectLog.TryRemove(address, out _);
                _nextConnectAttempt.TryRemove(address, out _);
                LogHelper.WriteLine($"经典设备 {address} 已自动连接");
                RefreshConnectionState(address);
            }
            catch (Exception ex)
            {
                LogConnectOnce(address, $"经典设备 {address} 自动连接失败: {ex.Message}");
                ScheduleRetry(address);
            }
            finally
            {
                if (!stored)
                {
                    try { socket?.Dispose(); } catch { }
                    try { temporary?.Dispose(); } catch { }
                }
                replaced?.Dispose();
                _connectInFlight.TryRemove(address, out _);
            }
        }

        private void ScheduleRetry(string address)
        {
            if (_isDisposed || !IsScanning || !IsAutoConnect(address)) return;
            _nextConnectAttempt[address] = DateTime.UtcNow.AddSeconds(AutoConnectRetrySeconds);
        }

        private void LogConnectOnce(string address, string message)
        {
            if (_connectLog.TryGetValue(address, out var previous) && previous == message) return;
            _connectLog[address] = message;
            LogHelper.WriteLine(message);
        }

        private static ulong ToBluetoothAddress(string address)
        {
            var parts = (address ?? "").Split(':');
            if (parts.Length != 6) return 0;
            ulong value = 0;
            for (var i = 0; i < 6; i++)
            {
                if (!byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out var b))
                    return 0;
                value |= (ulong)b << (8 * (5 - i));
            }
            return value;
        }

        private sealed class ClassicConnection : IDisposable
        {
            public StreamSocket Socket;
            public BluetoothDevice TemporaryDevice;
            public DateTime OpenedUtc;

            public void Dispose()
            {
                try { Socket?.Dispose(); } catch { }
                try { TemporaryDevice?.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            StopScan();
            foreach (var link in _classicSockets.Values)
                link.Dispose();
            _classicSockets.Clear();
            _cleanupTimer?.Dispose();
            _keepAliveTimer?.Dispose();
            _devices.Clear();
        }

        #endregion
    }
}
