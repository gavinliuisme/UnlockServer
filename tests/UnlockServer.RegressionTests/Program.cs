using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnlockServer;
using UnlockServer.Models;
using UnlockServer.Services;
using UnlockServer.ViewModels;
using UnlockServer.Views;
using System.Windows;

class Program
{
    const string Address = "AA:BB:CC:DD:EE:FF";
    static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Set(object obj, string name, object value) => obj.GetType().GetField(name, Private).SetValue(obj, value);
    static object Get(object obj, string name) => obj.GetType().GetField(name, Private).GetValue(obj);
    static void Call(object obj, string name) => obj.GetType().GetMethod(name, Private).Invoke(obj, null);
    static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void Tick(UnlockManager manager) => Call(manager, "Tick");
    static void Expire(UnlockManager manager) => Set(manager, "_pendingUntil", DateTime.Now.AddSeconds(-1));
    static void Reset()
    {
        Application.Current.Dispatcher.Drain();
        BluetoothService.Shared.Devices.Clear();
        BluetoothService.Shared.Stall = false;
        BluetoothService.Shared.Users = 0;
        BluetoothService.Shared.BluetoothType = 2;
        BluetoothService.Shared.PinnedAddresses.Clear();
        BluetoothService.Shared.AutoConnectAddresses.Clear();
        BluetoothService.Shared.Connected.Clear();
        BluetoothService.Shared.Connecting.Clear();
        WanClient.Locks = 0;
        ToastService.Last = null;
        LocalUnlock.ClickUnlock = LocalUnlock.Available = false;
        LocalUnlock.UnlockResult = true;
        LocalUnlock.Requests = 0;
        LocalUnlock.Hint = null;
        LocalUnlock.RequestedSession = LocalUnlock.HintSession = null;
    }
    static UnlockManager Manager()
    {
        var manager = new UnlockManager { isautolock = true, lockOnlyWhenIdle = false, actionWarnSeconds = 10,
            sessionSwitchClass = new SessionSwitchClass(), manuallock = false };
        manager.SetBoundDevices(new[] { new BoundDevice { Address = Address } });
        Set(manager, "_bluetooth", BluetoothService.Shared);
        Set(manager, "_deviceLeftTime", (DateTime?)DateTime.Now.AddMinutes(-4));
        return manager;
    }
    static void Nearby()
    {
        BluetoothService.Shared.Devices.Add(new BluetoothDeviceModel { Address = Address, Name = "Watch",
            Type = "BLE", Rssi = -50, LastSeen = DateTime.Now });
    }
    static void Test(string name, Action test)
    {
        Reset(); test(); Console.WriteLine("PASS " + name);
    }
    static void WithChannels(Action<SessionUnlockChannel, SessionUnlockChannel> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), "unlock-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { test(new SessionUnlockChannel(dir, 7), new SessionUnlockChannel(dir, 3)); }
        finally { Directory.Delete(dir, true); }
    }

    static void Main()
    {
        Test("manual unlock grace expires with no Bluetooth return", () =>
        {
            var manager = Manager();
            Set(manager, "_lastSoftwareLockTime", DateTime.Now);
            Call(manager, "HandleUserUnlockAfterSoftwareLock");
            Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "None", "must suppress lock during grace");
            Set(manager, "_suppressLockUntil", DateTime.Now.AddSeconds(-1));
            Tick(manager); Application.Current.Dispatcher.Drain();
            Assert(ToastService.Last != null, "must show countdown after grace");
            Expire(manager);
            ToastService.Last.Timeout();
            Assert(WanClient.Locks == 0, "UI timeout must not execute OS actions");
            var uiThread = Environment.CurrentManagedThreadId;
            Task.Run(() => Tick(manager)).GetAwaiter().GetResult();
            Assert(WanClient.Locks == 1 && WanClient.LockThread != uiThread, "monitor must lock exactly once off UI thread");
            Application.Current.Dispatcher.Drain();
            Assert(ToastService.Last.Dismissed, "countdown must be dismissed after execution");
        });
        Test("device returns at deadline cancels locking", () =>
        {
            var manager = Manager(); Tick(manager); Expire(manager); Nearby(); Tick(manager);
            Assert(WanClient.Locks == 0 && Get(manager, "_pending").ToString() == "None", "revalidate presence before locking");
        });
        Test("cancel countdown needs no manager lock on UI", () =>
        {
            var manager = Manager(); Tick(manager); Application.Current.Dispatcher.Drain();
            var gate = Get(manager, "lockLock");
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var worker = Task.Run(() => { lock (gate) { held.Set(); release.Wait(); } });
                held.Wait();
                var cancel = Task.Run(() => ToastService.Last.Cancel());
                bool completed = cancel.Wait(1000);
                release.Set(); worker.Wait(); cancel.Wait();
                Assert(completed, "cancel callback blocked on monitor lock");
            }
            Expire(manager); Tick(manager);
            Assert(WanClient.Locks == 0, "cancel must win over expired countdown");
        });
        Test("stale countdown cannot cancel a newer countdown", () =>
        {
            var manager = Manager(); Tick(manager); Application.Current.Dispatcher.Drain();
            var old = ToastService.Last; Nearby(); Tick(manager);
            BluetoothService.Shared.Devices.Clear();
            Set(manager, "_deviceLeftTime", (DateTime?)DateTime.Now.AddMinutes(-1));
            Tick(manager); Application.Current.Dispatcher.Drain(); old.Cancel(); Expire(manager); Tick(manager);
            Assert(WanClient.Locks == 1, "old cancellation affected new request");
        });
        Test("silence grace ends and departure can lock", () =>
        {
            var manager = Manager(); BluetoothService.Shared.Stall = true; Tick(manager);
            Assert(Get(manager, "_pending").ToString() == "None", "must hold during bounded recovery");
            BluetoothService.Shared.Stall = false; Tick(manager); Expire(manager); Tick(manager);
            Assert(WanClient.Locks == 1, "silence must not suppress lock forever");
        });
        Test("locked session cannot unlock from stale RSSI", () =>
        {
            var manager = Manager(); manager.isautounlock = true; manager.sessionSwitchClass.IsLocked = true;
            Nearby(); Tick(manager);
            BluetoothService.Shared.Devices[0].LastSeen = DateTime.Now.AddMinutes(-1);
            Set(manager, "_deviceEnteredTime", (DateTime?)DateTime.Now.AddMinutes(-1));
            BluetoothService.Shared.Stall = true; LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(LocalUnlock.Requests == 0, "stale RSSI authorized click unlock");
        });
        Test("rapid stop/start cannot resurrect delayed monitor", () =>
        {
            var manager = Manager(); manager.Start(); manager.Stop(); manager.Start(); manager.Stop();
            Thread.Sleep(2100);
            Assert(BluetoothService.Shared.Users == 0 && WanClient.Locks == 0, "stopped monitor resurrected");
        });
        Test("device dialog owns one scan reference and isolated models", () =>
        {
            BluetoothService.Shared.Users = 1; Nearby();
            BluetoothService.Shared.Devices.Add(new BluetoothDeviceModel { Address = "11:22:33:44:55:66", Name = "Headset", Type = "Classic", Rssi = -65 });
            var vm = new DeviceListViewModel(0); vm.StartScanning(); vm.StartScanning();
            Call(vm, "RefreshDeviceList");
            Assert(BluetoothService.Shared.Users == 2 && vm.Devices.Count == 2, "unbalanced acquire or missing list");
            Assert(!ReferenceEquals(vm.Devices[0], BluetoothService.Shared.Devices[0]), "UI shares scanner model");
            vm.BluetoothType = 1;
            Assert(vm.Devices.Count == 1 && vm.Devices[0].Type == "Classic", "classic filter failed");
            vm.BluetoothType = 2; vm.SearchText = "watch";
            Assert(vm.Devices.Count == 1 && vm.Devices[0].Type == "BLE", "BLE/name filters failed");
            Assert(BluetoothService.Shared.BluetoothType == 2, "dialog overwrote monitor scan type");
            BluetoothService.Shared.Devices[0].Rssi = -75;
            Assert(vm.Devices[0].Rssi == -50, "scanner directly mutated UI");
            Call(vm, "RefreshDeviceList"); Assert(vm.Devices[0].Rssi == -75, "snapshot not refreshed");
            vm.StopScanning(); vm.Dispose(); vm.Dispose();
            Assert(BluetoothService.Shared.Users == 1, "closing dialog stopped main monitor");
        });
        Test("device dialog uses the configured signal timeout", () =>
        {
            Nearby();
            var device = BluetoothService.Shared.Devices[0];
            device.LastSeen = DateTime.Now.AddSeconds(-12);
            var vm = new DeviceListViewModel(2, presenceTimeout: 20);
            Call(vm, "RefreshDeviceList");
            Assert(vm.Devices.Single().RssiDisplay == "-50 dBm", "configured timeout ignored");
            device.LastSeen = DateTime.Now.AddSeconds(-25);
            Call(vm, "RefreshDeviceList");
            Assert(vm.Devices.Single().RssiDisplay == "—" && device.Rssi == -50,
                "dialog displayed an expired signal or modified the scanner cache");
            vm.Dispose();
        });
        Test("monitor and console click agree during BLE scan recovery", () =>
        {
            var manager = Manager();
            bool summaryNearby = false;
            bool deviceNearby = false;
            string summary = null;
            manager.UpdategRssi = (text, nearby) => { summary = text; summaryNearby = nearby; };
            manager.UpdateDevicePresence = (_, _, nearby, _, _, _) => deviceNearby = nearby;
            Nearby();
            BluetoothService.Shared.Stall = true;
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            Tick(manager);
            Assert(summaryNearby && deviceNearby && summary.Contains("在附近") && LocalUnlock.Requests == 1,
                "scan recovery masked a fresh observation");

            BluetoothService.Shared.Devices[0].LastSeen = DateTime.Now.AddMinutes(-1);
            LocalUnlock.ClickUnlock = true;
            Tick(manager);
            Assert(!summaryNearby && !deviceNearby && LocalUnlock.Requests == 1 && LocalUnlock.Hint == "away",
                "scan recovery displayed or authorized an expired observation");
        });
        Test("unlock test discards a manual click instead of replaying it", () =>
        {
            var manager = Manager(); Nearby();
            Set(manager, "_unlockTestRunning", true);
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            Tick(manager);
            Assert(LocalUnlock.Requests == 0 && !LocalUnlock.ClickUnlock, "test left the manual click pending");
        });
        Test("RDP remains unlocked but console click targets the local lock screen", () =>
        {
            var manager = Manager(); Nearby();
            manager.sessionSwitchClass.IsLocked = false;
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true;
            Tick(manager);
            Assert(LocalUnlock.Requests == 1 && LocalUnlock.RequestedSession == LocalUnlock.ClickSession,
                "remote unlocked state swallowed console click or wrong target");
        });
        Test("console click still requires fresh Bluetooth", () =>
        {
            var manager = Manager(); Nearby();
            BluetoothService.Shared.Devices[0].LastSeen = DateTime.Now.AddMinutes(-1);
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(LocalUnlock.Requests == 0 && LocalUnlock.Hint == "away" &&
                LocalUnlock.HintSession == LocalUnlock.ClickSession, "stale Bluetooth authorized console unlock");
        });
        Test("console failure is returned to its session without remote fallback", () =>
        {
            var manager = Manager(); Nearby();
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true; LocalUnlock.UnlockResult = false;
            Tick(manager);
            Assert(LocalUnlock.Hint == "fail" && LocalUnlock.HintSession == LocalUnlock.ClickSession,
                "failed console request was hidden");
            Tick(manager);
            Assert(LocalUnlock.Hint == "fail", "fresh RSSI erased failure feedback");
        });
        Test("manual console click bypasses automatic retry cooldown", () =>
        {
            var manager = Manager(); Nearby(); manager.sessionSwitchClass.IsLocked = true;
            Set(manager, "isunlockfail", true);
            LocalUnlock.Available = LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(LocalUnlock.Requests == 1, "automatic retry cooldown swallowed user click");
        });
        Test("no bound device returns feedback rather than waiting forever", () =>
        {
            var manager = Manager(); manager.SetBoundDevices(Array.Empty<BoundDevice>());
            LocalUnlock.ClickUnlock = true; Tick(manager);
            Assert(LocalUnlock.Hint == "away" && LocalUnlock.Requests == 0, "empty configuration swallowed click");
        });
        Test("disabled classic auto-connect updates status without unlocking or blocking lock", () =>
        {
            const string classic = "11:22:33:44:55:66";
            var manager = Manager();
            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Address = Address, BluetoothType = 2, Enabled = true, Name = "Phone" },
                new BoundDevice { Address = classic, BluetoothType = 1, Enabled = false, AutoConnect = true, Name = "Camera" }
            });
            Assert(BluetoothService.Shared.AutoConnectAddresses.Contains(classic), "auto-connect classic is registered beside an enabled BLE device");
            Assert(!BluetoothService.Shared.PinnedAddresses.Contains(classic), "disabled classic is not pinned for proximity");
            Assert(manager.bletype == 0, "auto-connect classic keeps classic enumeration beside an enabled BLE device");
            string status = null;
            bool near = true;
            manager.UpdateDevicePresence = (addr, _, inRange, text, _, _) =>
            {
                if (!addr.Equals(classic, StringComparison.OrdinalIgnoreCase)) return;
                status = text;
                near = inRange;
            };
            BluetoothService.Shared.Connecting.Add(classic);
            Tick(manager);
            Assert(status == "正在连接" && !near && WanClient.Locks == 0, "connecting classic must stay out of the unlock decision");
            BluetoothService.Shared.Connecting.Clear();
            BluetoothService.Shared.Connected.Add(classic);
            Tick(manager);
            Assert(status == "已连接" && !near, "connected classic must show status without counting as nearby");
            Expire(manager);
            Tick(manager);
            Assert(WanClient.Locks == 1, "disabled classic connection must not block locking");

            WanClient.Locks = 0;
            manager.SetBoundDevices(new[]
            {
                new BoundDevice { Address = classic, BluetoothType = 1, Enabled = false, AutoConnect = true, Name = "Camera" }
            });
            BluetoothService.Shared.Connected.Add(classic);
            Tick(manager);
            Assert(manager.bletype == 1, "auto-connect classic alone keeps classic enumeration");
            Assert(status == "已连接" && !near && WanClient.Locks == 0 && LocalUnlock.Requests == 0,
                "auto-connect alone must not lock or unlock");
        });
        Test("session protocol isolates requests and consumes only fresh clicks", () =>
        {
            WithChannels((console, remote) =>
            {
                var now = DateTime.UtcNow;
                File.WriteAllText(remote.PathFor("now"), now.Ticks.ToString());
                Assert(!console.ConsumeClick(now) && File.Exists(remote.PathFor("now")), "stole remote session click");
                File.WriteAllText(console.PathFor("now"), now.Ticks.ToString());
                Assert(console.ConsumeClick(now) && !console.ConsumeClick(now), "click not consumed once");
                foreach (var value in new[] { "garbage", "-1", long.MaxValue.ToString(), now.AddSeconds(-21).Ticks.ToString() })
                {
                    File.WriteAllText(console.PathFor("now"), value);
                    Assert(!console.ConsumeClick(now), "accepted expired/future/invalid click");
                }
            });
        });
        Test("request waits for target authentication result, not remote unlocked state", () =>
        {
            WithChannels((console, remote) =>
            {
                int poll = 0;
                bool ok = console.Request(() => { }, _ =>
                {
                    poll++;
                    var token = File.ReadAllText(console.PathFor("req"));
                    if (poll == 1) File.WriteAllText(remote.PathFor("result"), token + "|ok");
                    if (poll == 2) File.WriteAllText(console.PathFor("result"), "old-token|ok");
                    if (poll == 3) File.WriteAllText(console.PathFor("result"), token + "|submitted");
                    if (poll == 4) File.WriteAllText(console.PathFor("result"), token + "|ok");
                }, 5);
                Assert(ok && poll == 4 && !File.Exists(console.PathFor("req")), "accepted unrelated or submitted-only result");
            });
        });
        Test("concurrent requests cannot overwrite the same session token", () =>
        {
            WithChannels((console, remote) =>
            {
                bool ok = console.Request(() => { }, _ =>
                {
                    var token = File.ReadAllText(console.PathFor("req"));
                    bool competing = Task.Run(() => console.Request(() => { }, __ => { }, 1)).GetAwaiter().GetResult();
                    Assert(!competing && File.ReadAllText(console.PathFor("req")) == token,
                        "concurrent request replaced in-flight token");
                    File.WriteAllText(console.PathFor("result"), token + "|ok");
                }, 1);
                Assert(ok, "original request lost its response");
            });
        });
        Test("missing response, request deletion and authentication failure are not success", () =>
        {
            WithChannels((console, remote) =>
            {
                Assert(!console.Request(() => { }, _ => File.Delete(console.PathFor("req")), 2), "deletion incorrectly confirmed authentication");
                Assert(!console.Request(() => { }, _ => { }, 2) && !File.Exists(console.PathFor("req")), "timeout left live request");
                Assert(!console.Request(() => { }, _ =>
                    File.WriteAllText(console.PathFor("result"), File.ReadAllText(console.PathFor("req")) + "|fail"), 2),
                    "authentication failure reported success");
            });
        });
        Test("fcc1 battery parses scan response and hides when absent", () =>
        {
            Assert(Fcc1Battery.TryParse(0x16, new byte[] { 0xC1, 0xFC, 85, 0x01 }, out var percent, out var charge)
                && percent == 85 && charge == 1, "16-bit FCC1 85 charging");
            Assert(Fcc1Battery.TryParsePayload(new byte[] { 100, 2 }, out percent, out charge)
                && percent == 100 && charge == 2, "payload 100 full");
            var uuid128 = new byte[]
            {
                0xFB, 0x34, 0x9B, 0x5F, 0x80, 0x00, 0x00, 0x80,
                0x00, 0x10, 0x00, 0x00, 0xC1, 0xFC, 0x00, 0x00, 40, 0
            };
            Assert(Fcc1Battery.TryParse(0x21, uuid128, out percent, out charge) && percent == 40 && charge == 0, "128-bit FCC1");
            Assert(!Fcc1Battery.TryParsePayload(new byte[] { 101 }, out percent, out charge), "percent over 100");
            Assert(!Fcc1Battery.TryParsePayload(new byte[0], out percent, out charge), "empty payload");
            Assert(!Fcc1Battery.TryParse(0x16, null, out percent, out charge), "null section");

            var shown = new BoundDevice { BatteryPercent = 85, ChargeState = 1 };
            Assert(shown.HasBattery && shown.BatteryText == "85% 充电中", "charging text");
            shown.BatteryPercent = 100;
            shown.ChargeState = 2;
            Assert(shown.BatteryText == "100% 已充满", "full text");
            shown.ChargeState = 0;
            Assert(shown.BatteryText == "100%", "percent only");
            shown.BatteryPercent = null;
            Assert(!shown.HasBattery && shown.BatteryText == "", "missing battery hidden");

            var copied = new BluetoothDeviceModel { BatteryPercent = 42, ChargeState = 1 }.Copy();
            Assert(copied.BatteryPercent == 42 && copied.ChargeState == 1, "rssi copy drops battery");

            var manager = Manager();
            int? reported = -1;
            manager.UpdateDevicePresence = (address, rssi, inRange, status, battery, state) => reported = battery;
            BluetoothService.Shared.Devices.Add(new BluetoothDeviceModel
            {
                Address = Address, Type = "BLE", Rssi = -50, LastSeen = DateTime.Now,
                BatteryPercent = 85, ChargeState = 1
            });
            Tick(manager);
            Assert(reported == 85, "in-range device must report battery");
            BluetoothService.Shared.Devices.Clear();
            Tick(manager);
            Assert(reported == null, "device out of range must clear battery");
        });
        Test("uuid battery is preferred over fcc1", () =>
        {
            const string plain = "8e6b7e54-5b6e-4b8f-9e9d-1f0c2a3b4c5d";
            const string chargedUuid = "8e6b7e54-5b6e-4b8f-9e9d-1fb17e55015b";
            const string idleUuid = "8e6b7e54-5b6e-4b8f-9e9d-1fb17e280017";
            const string customUuid = "00112233-4455-6677-8899-aab17e0702f5";
            var brokenUuid = chargedUuid.Substring(0, chargedUuid.Length - 2) + "00";
            Assert(UuidBattery.TryParse(chargedUuid, out var percent, out var charge) && percent == 85 && charge == 1, "uuid 85 charging");
            Assert(UuidBattery.TryParse(idleUuid, out percent, out charge) && percent == 40 && charge == 0, "uuid 40 idle");
            Assert(!UuidBattery.TryParse(plain, out percent, out charge), "plain uuid has no battery");
            Assert(!UuidBattery.TryParse(brokenUuid, out percent, out charge), "bad crc");
            Assert(UuidBattery.TryParse(customUuid, out percent, out charge) && percent == 7 && charge == 2, "custom uuid 7 full");
            Assert(UuidBattery.TryParse(Guid.Parse(chargedUuid), out percent, out charge) && percent == 85 && charge == 1, "guid form");
            Assert(!UuidBattery.TryParse("8e6b7e54-5b6e-4b8f-9e9d-1fb17e3203cb", out percent, out charge), "charge above 2");
            Assert(!UuidBattery.TryParse("8e6b7e54-5b6e-4b8f-9e9d-1fb17e6500a5", out percent, out charge), "uuid percent over 100");
            Assert(UuidBattery.TryRead(new[] { brokenUuid, chargedUuid }, null, out percent, out charge)
                && percent == 85 && charge == 1, "later valid uuid");

            var fcc1 = new[] { new UuidBattery.Section(0x16, new byte[] { 0xC1, 0xFC, 10, 0 }) };
            Assert(UuidBattery.TryRead(new[] { chargedUuid }, fcc1, out percent, out charge)
                && percent == 85 && charge == 1, "uuid beats fcc1");
            Assert(UuidBattery.TryRead(new[] { brokenUuid }, fcc1, out percent, out charge)
                && percent == 10 && charge == 0, "bad uuid falls back to fcc1");

            var bleCharged = new byte[]
            {
                0x54, 0x7E, 0x6B, 0x8E, 0x6E, 0x5B, 0x8F, 0x4B,
                0x9E, 0x9D, 0x1F, 0xB1, 0x7E, 0x55, 0x01, 0x5B
            };
            var bleBrokenThenCharged = new byte[]
            {
                0x54, 0x7E, 0x6B, 0x8E, 0x6E, 0x5B, 0x8F, 0x4B,
                0x9E, 0x9D, 0x1F, 0xB1, 0x7E, 0x55, 0x01, 0x00,
                0x54, 0x7E, 0x6B, 0x8E, 0x6E, 0x5B, 0x8F, 0x4B,
                0x9E, 0x9D, 0x1F, 0xB1, 0x7E, 0x55, 0x01, 0x5B
            };
            Assert(UuidBattery.TryParseBleList(bleCharged, out percent, out charge) && percent == 85 && charge == 1, "little-endian uuid");
            Assert(UuidBattery.TryParseBleList(bleBrokenThenCharged, out percent, out charge)
                && percent == 85 && charge == 1, "later little-endian uuid");
            Assert(UuidBattery.TryRead(null, new[] { new UuidBattery.Section(0x07, bleCharged) }, out percent, out charge)
                && percent == 85 && charge == 1, "raw uuid list");
            var fcc1First = new[]
            {
                new UuidBattery.Section(0x16, new byte[] { 0xC1, 0xFC, 10, 0 }),
                new UuidBattery.Section(0x07, bleCharged)
            };
            Assert(UuidBattery.TryRead(null, fcc1First, out percent, out charge)
                && percent == 85 && charge == 1, "uuid section beats an earlier fcc1");
            Assert(!UuidBattery.TryRead(null, fcc1, out percent, out charge), "empty uuid does not read battery");
            Assert(!UuidBattery.TryRead(new string[0], fcc1, out percent, out charge), "no uuid does not read battery");
            Assert(UuidBattery.TryParse("8e6b7e54-5b6e-4b8f-9e9d-1fb17e430075", out percent, out charge)
                && percent == 67 && charge == 0, "air uuid 67 idle");
        });
        Test("rssi window averages the last second", () =>
        {
            var now = DateTime.Now;
            var window = new RssiWindow();
            Assert(!window.TryGetAverage(now, out _), "empty window has no average");
            window.Add(-40, now.AddSeconds(-2));
            window.Add(-50, now);
            window.Add(-70, now);
            Assert(window.TryGetAverage(now, out var average) && average == -60, "last second averages -50 and -70");
            Assert(!window.TryGetAverage(now.AddSeconds(2), out _), "expired samples leave no average");
        });
        Test("low battery alerts once until it recovers", () =>
        {
            var alert = new LowBatteryAlert();
            Assert(alert.ShouldNotify("aa", true, 18, 0, 20), "first drop alerts");
            Assert(!alert.ShouldNotify("aa", true, 17, 0, 20), "still low does not repeat");
            Assert(!alert.ShouldNotify("aa", true, null, 0, 20), "leaving does not rearm");
            Assert(!alert.ShouldNotify("aa", true, 15, 0, 20), "return while still low stays quiet");
            Assert(!alert.ShouldNotify("aa", true, 24, 0, 20), "below rearm line stays quiet");
            Assert(!alert.ShouldNotify("aa", true, 25, 0, 20), "recovery does not alert");
            Assert(alert.ShouldNotify("aa", true, 18, 0, 20), "next drop alerts again");
            Assert(!alert.ShouldNotify("aa", true, 10, 1, 20), "charging is silent");
            Assert(!alert.ShouldNotify("bb", true, 10, 2, 20), "full is silent");
            Assert(alert.ShouldNotify("bb", true, 10, 0, 20), "unplugged low battery alerts");
            Assert(alert.ShouldNotify("cc", true, 10, 0, 20), "another device is independent");
            Assert(!alert.ShouldNotify("cc", false, 10, 0, 20), "switch off is silent");
            alert.Reset();
            Assert(alert.ShouldNotify("aa", true, 18, 0, 20), "enabling the switch alerts if already low");
            Assert(LowBatteryAlert.NormalizeThreshold(0) == 20 && LowBatteryAlert.NormalizeThreshold(120) == 20, "invalid threshold");
            var now = DateTime.Now;
            var shown = new BluetoothDeviceModel { BatteryPercent = 98, ChargeState = 1, BatterySeen = now };
            Assert(!shown.ExpireBattery(now.AddSeconds(2)) && shown.BatteryPercent == 98, "recent battery stays");
            Assert(shown.ExpireBattery(shown.BatterySeen.AddSeconds(BluetoothDeviceModel.BatteryMissingSeconds))
                && shown.BatteryPercent == null, "missing battery clears display");
            Assert(!alert.ShouldNotify("aa", true, null, 0, 20), "clearing the display does not rearm");
            Assert(!alert.ShouldNotify("aa", true, 17, 0, 20), "still quiet after the stale percent is removed");
        });
        Console.WriteLine("All regression scenarios passed (OS/Bluetooth side effects simulated).");
    }
}
