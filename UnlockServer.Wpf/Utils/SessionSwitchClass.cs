using Microsoft.Win32;
using System;

namespace UnlockServer
{
    /// <summary>
    /// 会话切换监听类
    /// </summary>
    public class SessionSwitchClass
    {
        /// <summary>
        /// 解屏后执行的委托
        /// </summary>
        public Action SessionUnlockAction { get; set; }

        /// <summary>
        /// 锁屏后执行的委托
        /// </summary>
        public Action SessionLockAction { get; set; }
        public Action SessionConnectionChangedAction { get; set; }

        public bool isUnlockBySoft = false;
        public bool isLockBySoft = true;
        public bool dolocking = false;
        public bool dounlocking = false;
        public bool IsLocked { get; private set; }

        private const int BootGraceSeconds = 90;

        public SessionSwitchClass()
        {
            IsLocked = WanClient.IsSessionLocked();
            SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;
        }

        public void Close()
        {
            SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch;
        }

        /// <summary>
        /// 当前登录的用户变化（登录、注销和解锁屏）
        /// </summary>
        public void SystemEvents_SessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            switch (e.Reason)
            {
                case SessionSwitchReason.SessionLogon:
                    BeginSessionUnlock();
                    break;
                case SessionSwitchReason.SessionUnlock:
                    BeginSessionUnlock();
                    break;
                case SessionSwitchReason.SessionLock:
                    BeginSessionLock();
                    break;
                case SessionSwitchReason.ConsoleConnect:
                case SessionSwitchReason.ConsoleDisconnect:
                case SessionSwitchReason.RemoteConnect:
                case SessionSwitchReason.RemoteDisconnect:
                    // 切换连接不是人工锁定/解锁，不改变用户规则和三分钟冷却。
                    IsLocked = WanClient.IsSessionLocked();
                    LogHelper.WriteLine($"会话连接变化: {e.Reason}, 会话 {WanClient.CurrentSessionId}");
                    SessionConnectionChangedAction?.Invoke();
                    break;
                case SessionSwitchReason.SessionLogoff:
                    break;
            }
        }

        /// <summary>
        /// 解屏、登录后执行
        /// </summary>
        private void BeginSessionUnlock()
        {
            if (dounlocking)
            {
                isUnlockBySoft = true;
            }
            else
            {
                isUnlockBySoft = false;
            }
            dounlocking = false;
            IsLocked = false;

            SessionUnlockAction?.Invoke();
        }

        /// <summary>
        /// 锁屏后执行
        /// </summary>
        private void BeginSessionLock()
        {
            if (dolocking)
            {
                isLockBySoft = true;
                LogHelper.WriteLine("软件锁屏");
            }
            else if (WanClient.IsRecentLogon(BootGraceSeconds))
            {
                // 只放行刚登录时系统自己的锁屏。程序启动多久与 Win+L 无关。
                isLockBySoft = true;
                LogHelper.WriteLine("登录后短时间内锁屏，允许自动解锁");
            }
            else
            {
                isLockBySoft = false;
                LogHelper.WriteLine("人工锁屏");
            }
            dolocking = false;
            IsLocked = true;

            SessionLockAction?.Invoke();
        }
    }
}

