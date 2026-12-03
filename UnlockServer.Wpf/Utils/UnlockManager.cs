using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using InTheHand.Net.Bluetooth;
using UnlockServer.Models;
using UnlockServer.Services;
using UnlockServer.Views;

namespace UnlockServer
{
    public class UnlockManager
    {
        private UnlockServer.Services.BluetoothService _bluetooth;
        public SessionSwitchClass sessionSwitchClass;

        public bool isautolock;
        public bool isautounlock;
        public bool manuallock = true;
        public bool manualunlock;
        public bool lockWhenSeen;
        public int bletype;
        public int rssiyuzhi = -70;
        public int hysteresisDb = 8;
        public int presenceTimeout = 8;
        public bool requireAllDevices;
        public int actionWarnSeconds = 10;
        public bool lockOnlyWhenIdle = true;
        public int idleLockSeconds = 30;

        public Action<string, bool> UpdategRssi;
        public Action<string, short, bool, string, int?, int> UpdateDevicePresence;

        private readonly List<BoundDevice> _bound = new List<BoundDevice>();
        private readonly Dictionary<string, bool> _inRangeByAddress = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _freshByAddress = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource _monitorCancellation;
        private bool _ownsScan;

        private int locktimecount;
        private bool isunlockfail;
        private readonly object lockLock = new object();

        private TimeSpan LockDelayTime = TimeSpan.FromSeconds(15);
        private TimeSpan UnlockDelayTime = TimeSpan.FromSeconds(3);
        private TimeSpan LockCooldown = TimeSpan.FromSeconds(20);
        private TimeSpan UnlockCooldown = TimeSpan.FromSeconds(8);

        public int lockDelay
        {
            get => (int)LockDelayTime.TotalSeconds;
            set => LockDelayTime = TimeSpan.FromSeconds(value > 0 ? value : 15);
        }

        public int unlockDelay
        {
            get => (int)UnlockDelayTime.TotalSeconds;
            set => UnlockDelayTime = TimeSpan.FromSeconds(value > 0 ? value : 3);
        }

        private DateTime lastLockTime = DateTime.MinValue;
        private DateTime lastUnLockTime = DateTime.MinValue;
        private DateTime? _deviceLeftTime;
        private DateTime? _deviceEnteredTime;
        private DateTime _lastTickLog = DateTime.MinValue;
        private bool _combinedInRange;
        private volatile bool _unlockTestRunning;
        private DateTime _lastSoftwareLockTime = DateTime.MinValue;
        private DateTime _suppressLockUntil = DateTime.MinValue;
        private enum PendingKind { None, Lock, Unlock }
        private PendingKind _pending = PendingKind.None;
        private DateTime _pendingUntil = DateTime.MinValue;
        private bool _userCancelledLock;
        private bool _userCancelledUnlock;
        private bool _seenNearbyAfterManualUnlock;
        // Toast state belongs to the UI thread. UI callbacks only post a cancellation
        // token; only the monitor executes actions after checking current presence.
        private ActionToast _actionToast;
        private int _pendingVersion;
        private int _cancelVersion;
        public Action<bool> UnlockTestFinished;

        public static bool IsValidBluetoothAddress(string address)
        {
            return !string.IsNullOrEmpty(address) &&
                   System.Text.RegularExpressions.Regex.IsMatch(address, @"^([0-9A-Fa-f]{2}[:-]?){5}[0-9A-Fa-f]{2}$");
        }

        public void SetBoundDevices(IEnumerable<BoundDevice> devices)
        {
            lock (lockLock)
            {
                DismissPending();
                var previous = new Dictionary<string, bool>(_inRangeByAddress, StringComparer.OrdinalIgnoreCase);
                _bound.Clear();
                _inRangeByAddress.Clear();
                if (devices != null)
                {
                    foreach (var d in devices)
                    {
                        if (d == null || string.IsNullOrWhiteSpace(d.Address)) continue;
                        d.Address = BluetoothDiscover.NormalizeAddress(d.Address) ?? d.Address;
                        _bound.Add(d);
                        if (previous.TryGetValue(d.Address, out var wasInRange))
                            _inRangeByAddress[d.Address] = wasInRange;
                    }
                }

                bletype = ResolveScanType();
                PushWatchSets();
                LogHelper.WriteLine($"绑定设备 {_bound.Count} 台，扫描模式 {bletype}");
            }
        }

        public void Start()
        {
            if (_monitorCancellation != null) return;
            sessionSwitchClass = new SessionSwitchClass();
            try
            {
                bletype = ResolveScanType();
                _bluetooth = UnlockServer.Services.BluetoothService.Shared;
                _bluetooth.BluetoothType = bletype;
                PushWatchSets();
                sessionSwitchClass.SessionLockAction = () =>
                {
                    LocalUnlock.ClearUnlockHint();
                    _bluetooth?.NotifySessionLocked();
                };
                sessionSwitchClass.SessionUnlockAction = () =>
                {
                    lock (lockLock)
                    {
                        _seenNearbyAfterManualUnlock = false;
                        DismissPending();
                        HandleUserUnlockAfterSoftwareLock();
                    }
                    _bluetooth?.NotifySessionUnlocked();
                };

                sessionSwitchClass.SessionConnectionChangedAction = () =>
                {
                    // 连接切换后重建扫描，避免依赖某次遗漏的锁定/解锁事件。
                    Task.Run(() => _bluetooth?.RestartWatchers("session connection changed"));
                };

                var radio = BluetoothRadio.Default;
                if (radio == null)
                {
                    sessionSwitchClass.Close();
                    throw new InvalidOperationException("没有找到本机蓝牙设备！");
                }

                _bluetooth.AddScanUser();
                _ownsScan = true;
                var cancellation = new CancellationTokenSource();
                _monitorCancellation = cancellation;
                var token = cancellation.Token;
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                        while (!token.IsCancellationRequested)
                        {
                            lock (lockLock)
                            {
                                if (token.IsCancellationRequested) break;
                                try { Tick(); }
                                catch (Exception ex) { LogHelper.WriteLine($"监控循环错误: {ex.Message}"); }
                            }
                            await Task.Delay(1000, token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                    finally { cancellation.Dispose(); }
                });

                LogHelper.WriteLine("解锁监控已启动");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"启动蓝牙监控失败: {ex.Message}");
                Stop();
                throw;
            }
        }

        public void Stop()
        {
            lock (lockLock)
            {
                _monitorCancellation?.Cancel();
                _monitorCancellation = null;
                DismissPending();
                sessionSwitchClass?.Close();
                if (_ownsScan)
                {
                    _ownsScan = false;
                    _bluetooth?.RemoveScanUser();
                }
                LogHelper.WriteLine("解锁监控已停止");
            }
        }

        public void ApplyRuntimeSettings(int threshold, int hysteresis, int timeout, int lockSec, int unlockSec,
            int warnSec, bool autoLock, bool autoUnlock, bool manualLock, bool manualUnlock, bool requireAll,
            bool onlyIdle, int idleSec, bool relockWhenSeen)
        {
            lock (lockLock)
            {
                DismissPending();
                rssiyuzhi = threshold;
                hysteresisDb = hysteresis < 0 ? 0 : hysteresis;
                presenceTimeout = timeout;
                lockDelay = lockSec;
                unlockDelay = unlockSec;
                actionWarnSeconds = warnSec < 0 ? 0 : warnSec;
                isautolock = autoLock;
                isautounlock = autoUnlock;
                manuallock = manualLock;
                manualunlock = manualUnlock;
                lockWhenSeen = relockWhenSeen;
                requireAllDevices = requireAll;
                lockOnlyWhenIdle = onlyIdle;
                idleLockSeconds = idleSec < 1 ? 1 : idleSec;
            }
        }

        private void PushWatchSets()
        {
            if (_bluetooth == null) return;
            _bluetooth.BluetoothType = bletype;
            _bluetooth.PinAddresses(_bound.Where(x => x.Enabled).Select(x => x.Address));
            _bluetooth.SetAutoConnectAddresses(_bound
                .Where(x => x.BluetoothType == 1 && x.AutoConnect)
                .Select(x => x.Address));
        }

        /// <summary>
        /// 未启用靠近解锁的经典设备只刷新连接文字，不计入在附近，也不参与锁屏解锁。
        /// </summary>
        private void PublishAutoConnectOnlyStatus()
        {
            if (_bluetooth == null || UpdateDevicePresence == null) return;
            foreach (var bound in _bound)
            {
                if (bound.BluetoothType != 1 || !bound.AutoConnect || bound.Enabled) continue;
                var connected = _bluetooth.IsAddressConnected(bound.Address);
                var status = connected
                    ? "已连接"
                    : _bluetooth.IsAutoConnecting(bound.Address) ? "正在连接" : "未连接";
                UpdateDevicePresence(bound.Address, -100, false, status, null, 0);
            }
        }

        private int ResolveScanType()
        {
            var enabled = _bound.Where(d => d.Enabled).ToList();
            bool hasClassic = enabled.Any(d => d.BluetoothType == 1)
                || _bound.Any(d => d.BluetoothType == 1 && d.AutoConnect);
            bool hasBle = enabled.Any(d => d.BluetoothType != 1);
            if (hasClassic && hasBle) return 0;
            if (hasClassic) return 1;
            if (hasBle) return 2;
            return 0;
        }

        private void OnRssiUpdatedHandler(string address, short rssi, bool isRealRssi)
        {
            var text = isRealRssi && rssi > -100 ? $"{rssi} dBm" : (rssi > -100 ? "在范围内" : "不在范围");
            UpdateDevicePresence?.Invoke(address, rssi, rssi > -100, text, null, 0);
        }

        private void OnDeviceStatusChangedHandler(string address, bool isInRange)
        {
            LogHelper.WriteLine($"设备 {address} 观测状态: {(isInRange ? "在范围内" : "不在范围内")}");
        }

        private void Tick()
        {
            lock (lockLock)
            {
                var enabled = _bound.Where(d => d.Enabled).ToList();
                if (enabled.Count == 0)
                {
                    PublishAutoConnectOnlyStatus();
                    DismissPending();
                    if (LocalUnlock.ConsumeUnlockNow(out var emptySession))
                        LocalUnlock.WriteUnlockHint("away", emptySession);
                    return;
                }
                bool islocked = (sessionSwitchClass != null && sessionSwitchClass.IsLocked)
                    || WanClient.IsSessionLocked();
                if (!islocked) isunlockfail = false;
                if (_bluetooth == null) return;

                var snapshot = _bluetooth.GetDevices();
                var now = DateTime.Now;
                bool scanHealthy = !_bluetooth.LooksLikeScanStall();
                int scanSilence = _bluetooth.ScanSilenceSeconds;
                int inRangeCount = 0;
                int freshInRangeCount = 0;
                short bestRssi = -100;

                foreach (var bound in enabled)
                {
                    var found = snapshot.FirstOrDefault(p =>
                        p.Address.Equals(bound.Address, StringComparison.OrdinalIgnoreCase));

                    bool inRange;
                    short rssi = -100;
                    string status;
                    bool connected = _bluetooth.IsAddressConnected(bound.Address);
                    bool hasRecentSignal = found != null && found.HasRecentSignal(now, presenceTimeout);
                    bool freshHere = false;

                    if (hasRecentSignal)
                        rssi = found.Rssi;

                    if (connected)
                    {
                        inRange = true;
                        freshHere = true;
                        status = rssi > -100 ? $"{rssi} dBm · 已连接" : "已连接";
                    }
                    else if (hasRecentSignal)
                    {
                        _inRangeByAddress.TryGetValue(bound.Address, out var previous);
                        inRange = rssi > -100 && ApplyHysteresis(bound.Address, rssi, previous);
                        freshHere = inRange;
                        status = $"{rssi} dBm";
                    }
                    else
                    {
                        // 扫描恢复期间可以暂缓锁屏，但不能把过期信号显示成还在旁边。
                        inRange = !islocked && !scanHealthy &&
                            _inRangeByAddress.TryGetValue(bound.Address, out var previous) && previous;
                        status = !scanHealthy || found?.LastSeen == DateTime.MinValue
                            ? "正在寻找"
                            : found == null ? "不在附近" : "已离开";
                    }

                    _inRangeByAddress[bound.Address] = inRange;
                    _freshByAddress[bound.Address] = freshHere;
                    if (inRange) inRangeCount++;
                    if (freshHere)
                    {
                        freshInRangeCount++;
                        if (rssi > bestRssi) bestRssi = rssi;
                    }

                    int? battery = null;
                    var charge = 0;
                    if (freshHere && found != null && found.BatteryPercent.HasValue)
                    {
                        battery = found.BatteryPercent;
                        charge = found.ChargeState;
                    }
                    UpdateDevicePresence?.Invoke(bound.Address, rssi, freshHere, status, battery, charge);
                }

                PublishAutoConnectOnlyStatus();

                bool isInRange = requireAllDevices ? inRangeCount == enabled.Count : inRangeCount > 0;
                bool freshInRange = requireAllDevices ? freshInRangeCount == enabled.Count : freshInRangeCount > 0;
                _combinedInRange = isInRange;

                var title = BuildPresenceSummary(enabled, freshInRangeCount, bestRssi, freshInRange, scanHealthy);
                UpdategRssi?.Invoke(title, freshInRange);

                var shouldLog = (DateTime.Now - _lastTickLog).TotalSeconds >= 15;
                if (shouldLog)
                {
                    _lastTickLog = DateTime.Now;
                    LogHelper.WriteLine(scanHealthy
                        ? $"监控: {inRangeCount}/{enabled.Count} 在范围内"
                        : $"监控: 扫描暂无广播 {scanSilence}s，保持上次状态 {inRangeCount}/{enabled.Count}");
                }

                if (_unlockTestRunning)
                {
                    DropUnlockClickDuringTest();
                    return;
                }

                bool clickHere = freshInRange;

                if (LocalUnlock.ConsumeUnlockNow(out var targetSession))
                {
                    HandleClickUnlock(targetSession, clickHere);
                    return;
                }

                if (isunlockfail)
                {
                    locktimecount++;
                    if (locktimecount < 30) return;
                    isunlockfail = false;
                    locktimecount = 0;
                }

                if (_pending != PendingKind.None &&
                    Volatile.Read(ref _cancelVersion) == Volatile.Read(ref _pendingVersion))
                {
                    UserCancelPending();
                    return;
                }
                if (!isautolock && !isautounlock)
                {
                    DismissPending();
                    return;
                }

                if (LocalUnlock.ConsumeUnlockCancel())
                {
                    if (_pending == PendingKind.Unlock)
                    {
                        UserCancelPending();
                        return;
                    }
                }

                if (isInRange)
                {
                    if (!islocked && freshInRange && sessionSwitchClass != null && !sessionSwitchClass.isUnlockBySoft)
                        _seenNearbyAfterManualUnlock = true;
                    _deviceLeftTime = null;
                    _userCancelledLock = false;
                    if (_pending == PendingKind.Lock)
                        DismissPending();
                    if (_deviceEnteredTime == null)
                    {
                        _deviceEnteredTime = DateTime.Now;
                        LogHelper.WriteLine("设备进入范围，开始解锁计时");
                    }

                    if (islocked && isautounlock && freshInRange)
                    {
                        if (manuallock && !sessionSwitchClass.isLockBySoft)
                        {
                            if (shouldLog) LogHelper.WriteLine("当前为人工锁定，已设置不干预");
                            return;
                        }

                        if (_userCancelledUnlock)
                        {
                            if (shouldLog) LogHelper.WriteLine("用户已取消本次解锁");
                            return;
                        }

                        var timeInRange = DateTime.Now - _deviceEnteredTime.Value;
                        if (timeInRange >= UnlockDelayTime &&
                            (DateTime.Now - lastUnLockTime) >= UnlockCooldown)
                        {
                            RequestAction(PendingKind.Unlock);
                        }
                    }
                    else if (_pending == PendingKind.Unlock)
                    {
                        DismissPending();
                    }
                }
                else if (!scanHealthy)
                {
                    DismissPending();
                    if (shouldLog) LogHelper.WriteLine("蓝牙扫描中断，暂不按离开处理");
                }
                else
                {
                    _deviceEnteredTime = null;
                    _userCancelledUnlock = false;
                    if (_pending == PendingKind.Unlock)
                        DismissPending();
                    if (_deviceLeftTime == null)
                    {
                        _deviceLeftTime = DateTime.Now;
                        LogHelper.WriteLine("设备离开范围，开始锁定计时");
                    }

                    if (!islocked && isautolock)
                    {
                        if (DateTime.Now < _suppressLockUntil)
                        {
                            if (shouldLog) LogHelper.WriteLine("自动锁屏冷却中，暂不锁屏");
                            return;
                        }

                        if (!sessionSwitchClass.isUnlockBySoft && manualunlock &&
                            !(lockWhenSeen && _seenNearbyAfterManualUnlock))
                        {
                            if (shouldLog) LogHelper.WriteLine("当前为人工解锁，已设置不干预");
                            return;
                        }

                        if (_userCancelledLock)
                        {
                            if (shouldLog) LogHelper.WriteLine("用户已取消本次锁屏");
                            return;
                        }

                        if (lockOnlyWhenIdle && GetIdleSeconds() < idleLockSeconds)
                        {
                            if (_pending == PendingKind.Lock)
                                DismissPending();
                            if (shouldLog) LogHelper.WriteLine("电脑仍在使用，暂不锁屏");
                            return;
                        }

                        var timeOutOfRange = DateTime.Now - _deviceLeftTime.Value;
                        if (timeOutOfRange >= LockDelayTime &&
                            (DateTime.Now - lastLockTime) >= LockCooldown)
                        {
                            RequestAction(PendingKind.Lock);
                        }
                    }
                    else if (_pending == PendingKind.Lock)
                    {
                        DismissPending();
                    }
                }
            }
        }

        public void RefreshPresenceText()
        {
            if (UpdategRssi == null) return;
            lock (lockLock)
            {
                var enabled = _bound.Where(d => d.Enabled).ToList();
                int freshCount = 0;
                short bestRssi = -100;
                foreach (var device in enabled)
                {
                    if (!_freshByAddress.TryGetValue(device.Address, out var here) || !here) continue;
                    freshCount++;
                    if (device.Rssi > bestRssi) bestRssi = device.Rssi;
                }
                bool freshInRange = requireAllDevices ? enabled.Count > 0 && freshCount == enabled.Count : freshCount > 0;
                bool scanHealthy = _bluetooth == null || !_bluetooth.LooksLikeScanStall();
                UpdategRssi(BuildPresenceSummary(enabled, freshCount, bestRssi, freshInRange, scanHealthy), freshInRange);
            }
        }

        private string BuildPresenceSummary(List<BoundDevice> enabled, int inRangeCount, short bestRssi, bool isInRange, bool scanHealthy)
        {
            if (!scanHealthy && !isInRange)
                return "正在重新寻找设备";

            if (enabled.Count == 1)
            {
                var device = enabled[0];
                var name = string.IsNullOrWhiteSpace(device.DisplayName) ? "设备" : device.DisplayName;
                var battery = isInRange && device.HasBattery ? "  ·  " + device.BatteryText : "";
                if (isInRange)
                    return bestRssi > -100 ? $"{name} 在附近  ·  {bestRssi} dBm{battery}" : $"{name} 在附近{battery}";
                return $"{name} 不在附近";
            }

            if (isInRange)
                return bestRssi > -100
                    ? $"{inRangeCount}/{enabled.Count} 台在附近  ·  {bestRssi} dBm"
                    : $"{inRangeCount}/{enabled.Count} 台在附近";
            return "设备不在附近";
        }

        private bool ApplyHysteresis(string address, short rssi, bool previous)
        {
            var half = Math.Max(0, hysteresisDb) / 2;
            if (!_inRangeByAddress.ContainsKey(address))
                return rssi >= rssiyuzhi;
            if (previous) return rssi >= rssiyuzhi - half;
            return rssi >= rssiyuzhi + half;
        }

        private void DropUnlockClickDuringTest()
        {
            if (!LocalUnlock.ConsumeUnlockNow(out _)) return;
            LocalUnlock.ClearUnlockHint();
            LogHelper.WriteLine("解锁测试进行中，忽略点击解锁");
        }

        private void HandleClickUnlock(uint targetSession, bool deviceHere)
        {
            // 点击来自物理控制台锁屏，与后台所在 RDP 会话是否锁定无关。
            if (!deviceHere)
            {
                LogHelper.WriteLine("点击解锁：设备不在旁边");
                LocalUnlock.WriteUnlockHint("away", targetSession);
                return;
            }

            LogHelper.WriteLine($"点击解锁：目标会话 {targetSession}，设备在旁边");
            _userCancelledUnlock = false;
            DismissPending();
            if (sessionSwitchClass != null)
            {
                sessionSwitchClass.dounlocking = true;
                sessionSwitchClass.isLockBySoft = false;
            }
            if (!DoUnlock(targetSession))
            {
                if (sessionSwitchClass != null)
                    sessionSwitchClass.dounlocking = false;
                LogHelper.WriteLine("点击解锁失败");
                LocalUnlock.WriteUnlockHint("fail", targetSession);
            }
        }

        private void HandleUserUnlockAfterSoftwareLock()
        {
            if (sessionSwitchClass == null || sessionSwitchClass.isUnlockBySoft)
                return;
            if (_lastSoftwareLockTime == DateTime.MinValue)
                return;
            if ((DateTime.Now - _lastSoftwareLockTime).TotalSeconds > 20)
                return;

            _suppressLockUntil = DateTime.Now.AddMinutes(3);
            LogHelper.WriteLine("用户立即解锁，暂停自动锁屏 3 分钟");
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                ToastService.Show("已暂停自动锁屏 3 分钟")));
        }

        public void MarkSoftwareLock()
        {
            _lastSoftwareLockTime = DateTime.Now;
            lastLockTime = DateTime.Now;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint Size;
            public uint Time;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LastInputInfo plii);

        private static int GetIdleSeconds()
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf(typeof(LastInputInfo)) };
            if (!GetLastInputInfo(ref info))
                return 0;
            var idle = unchecked(Environment.TickCount - (int)info.Time);
            return idle < 0 ? 0 : idle / 1000;
        }

        private void RequestAction(PendingKind kind)
        {
            if (_pending == kind)
            {
                if (DateTime.Now >= _pendingUntil) ExecutePending(kind);
                return;
            }
            if (_pending != PendingKind.None)
                DismissPending();

            if (actionWarnSeconds <= 0)
            {
                ExecuteAction(kind);
                return;
            }

            _pending = kind;
            var version = Interlocked.Increment(ref _pendingVersion);
            _pendingUntil = DateTime.Now.AddSeconds(actionWarnSeconds);
            var title = kind == PendingKind.Lock ? "即将锁屏" : "即将解锁";
            LogHelper.WriteLine($"{title}，{actionWarnSeconds} 秒内可取消");

            bool locked = (sessionSwitchClass != null && sessionSwitchClass.IsLocked)
                || WanClient.IsSessionLocked();
            if (kind == PendingKind.Unlock)
                LocalUnlock.WriteUnlockWarn(actionWarnSeconds);

            if (kind == PendingKind.Unlock && locked)
                return;

            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (Volatile.Read(ref _pendingVersion) != version) return;
                _actionToast?.Dismiss();
                _actionToast = ToastService.ShowAction(
                    title, "点击这条提示可取消本次操作", actionWarnSeconds,
                    () => Interlocked.Exchange(ref _cancelVersion, version),
                    () => { /* The monitor checks presence and executes on its next tick. */ });
            }));
        }

        private void ExecutePending(PendingKind kind)
        {
            if (_pending != kind) return;
            DismissPending();
            ExecuteAction(kind);
        }

        private void ExecuteAction(PendingKind kind)
        {
            if (kind == PendingKind.Lock)
            {
                LogHelper.WriteLine("执行锁屏");
                if (sessionSwitchClass != null)
                {
                    sessionSwitchClass.dolocking = true;
                    sessionSwitchClass.isLockBySoft = true;
                }
                DoLock();
            }
            else if (kind == PendingKind.Unlock)
            {
                LogHelper.WriteLine("执行解锁");
                if (sessionSwitchClass != null)
                {
                    sessionSwitchClass.dounlocking = true;
                    sessionSwitchClass.isLockBySoft = false;
                }
                if (!DoUnlock()) isunlockfail = true;
            }
        }

        private void UserCancelPending()
        {
            if (_pending == PendingKind.None) return;
            var kind = _pending;
            DismissPending();
            if (kind == PendingKind.Lock)
            {
                _userCancelledLock = true;
                lastLockTime = DateTime.Now;
                LogHelper.WriteLine("用户取消本次锁屏");
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                    ToastService.Show("已取消本次锁屏")));
            }
            else
            {
                _userCancelledUnlock = true;
                lastUnLockTime = DateTime.Now;
                LogHelper.WriteLine("用户取消本次解锁");
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                    ToastService.Show("已取消本次解锁")));
            }
        }

        private void DismissPending()
        {
            if (_pending == PendingKind.None) return;
            _pending = PendingKind.None;
            _pendingUntil = DateTime.MinValue;
            var version = Interlocked.Increment(ref _pendingVersion);
            LocalUnlock.ClearUnlockWarn();
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (Volatile.Read(ref _pendingVersion) != version) return;
                _actionToast?.Dismiss();
                _actionToast = null;
            }));
        }

        private void DoLock()
        {
            MarkSoftwareLock();
            WanClient.LockPc();
            LogHelper.WriteLine("已执行锁屏");
        }

        private bool DoUnlock(uint? targetSession = null)
        {
            lastUnLockTime = DateTime.Now;
            _deviceEnteredTime = null;

            if (LocalUnlock.CanUnlock())
            {
                var local = LocalUnlock.RequestUnlock(targetSession);
                LogHelper.WriteLine($"解锁结果: {local}");
                return local;
            }

            LogHelper.WriteLine("无法解锁：请先到「解锁」页填写密码并启用");
            return false;
        }

        public bool BeginUnlockTest(int delaySeconds, out string error)
        {
            error = null;
            if (_unlockTestRunning)
            {
                error = "已有解锁测试在进行。";
                return false;
            }

            if (!LocalUnlock.CanUnlock())
            {
                error = "请先到「解锁」页填写密码并启用。";
                return false;
            }

            lock (lockLock)
            {
                if (_unlockTestRunning)
                {
                    error = "已有解锁测试在进行。";
                    return false;
                }

                if (sessionSwitchClass == null)
                    sessionSwitchClass = new SessionSwitchClass();

                sessionSwitchClass.dolocking = true;
                sessionSwitchClass.isLockBySoft = true;
                DropUnlockClickDuringTest();
                _unlockTestRunning = true;
            }

            var wait = delaySeconds > 0 ? delaySeconds : 5;
            Task.Run(() =>
            {
                bool ok = false;
                try
                {
                    _bluetooth?.NotifySessionLocked();
                    DoLock();
                    Thread.Sleep(wait * 1000);
                    sessionSwitchClass.dounlocking = true;
                    ok = DoUnlock();
                    LogHelper.WriteLine($"解锁测试结果: {ok}");
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLine($"解锁测试失败: {ex.Message}");
                }
                finally
                {
                    lock (lockLock)
                    {
                        DropUnlockClickDuringTest();
                        _unlockTestRunning = false;
                    }
                    var done = UnlockTestFinished;
                    if (done != null)
                    {
                        var dispatcher = Application.Current?.Dispatcher;
                        if (dispatcher != null && !dispatcher.CheckAccess())
                            dispatcher.BeginInvoke(new Action(() => done(ok)));
                        else
                            done(ok);
                    }
                }
            });
            return true;
        }
    }
}
