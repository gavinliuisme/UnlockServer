using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UnlockServer
{
    /// <summary>
    /// 本机锁屏和会话状态。
    /// </summary>
    internal class WanClient
    {
        #region Win32 API

        [DllImport("user32.dll")]
        private static extern void LockWorkStation();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, char[] pvInfo, int nLength, out int lpnLengthNeeded);

        [DllImport("Wtsapi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint SessionId, WTS_INFO_CLASS WTSInfoClass, ref IntPtr ppBuffer, ref uint pBytesReturned);

        [DllImport("Wtsapi32.dll", CharSet = CharSet.Unicode)]
        public static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("Kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern uint WTSGetActiveConsoleSessionId();

        #endregion

        #region 枚举和结构体

        public enum WTS_INFO_CLASS
        {
            WTSInitialProgram,
            WTSApplicationName,
            WTSWorkingDirectory,
            WTSOEMId,
            WTSSessionId,
            WTSUserName,
            WTSWinStationName,
            WTSDomainName,
            WTSConnectState,
            WTSClientBuildNumber,
            WTSClientName,
            WTSClientDirectory,
            WTSClientProductId,
            WTSClientHardwareId,
            WTSClientAddress,
            WTSClientDisplay,
            WTSClientProtocolType,
            WTSIdleTime,
            WTSLogonTime,
            WTSIncomingBytes,
            WTSOutgoingBytes,
            WTSIncomingFrames,
            WTSOutgoingFrames,
            WTSClientInfo,
            WTSSessionInfo,
            WTSSessionInfoEx,
            WTSConfigInfo,
            WTSValidationInfo,
            WTSSessionAddressV4,
            WTSIsRemoteSession
        }

        public enum WTS_CONNECTSTATE_CLASS
        {
            WTSActive,
            WTSConnected,
            WTSConnectQuery,
            WTSShadow,
            WTSDisconnected,
            WTSIdle,
            WTSListen,
            WTSReset,
            WTSDown,
            WTSInit,
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WTSINFOEXW
        {
            public int Level;
            public WTSINFOEX_LEVEL_W Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WTSINFOEX_LEVEL_W
        {
            public WTSINFOEX_LEVEL1_W WTSInfoExLevel1;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WTSINFOEX_LEVEL1_W
        {
            public int SessionId;
            public WTS_CONNECTSTATE_CLASS SessionState;
            public int SessionFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 33)]
            public string WinStationName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)]
            public string UserName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 18)]
            public string DomainName;
            public LARGE_INTEGER LogonTime;
            public LARGE_INTEGER ConnectTime;
            public LARGE_INTEGER DisconnectTime;
            public LARGE_INTEGER LastInputTime;
            public LARGE_INTEGER CurrentTime;
            public uint IncomingBytes;
            public uint OutgoingBytes;
            public uint IncomingFrames;
            public uint OutgoingFrames;
            public uint IncomingCompressedBytes;
            public uint OutgoingCompressedBytes;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct LARGE_INTEGER
        {
            [FieldOffset(0)]
            uint LowPart;
            [FieldOffset(4)]
            int HighPart;
            [FieldOffset(0)]
            long QuadPart;
        }

        #endregion

        /// <summary>
        /// 锁定电脑
        /// </summary>
        public static void LockPc()
        {
#if DEBUG
            LogHelper.WriteLine("调用锁定设备功能");
#endif
            LockWorkStation();
        }

        /// <summary>
        /// 检查会话是否已锁定
        /// </summary>
        public static uint CurrentSessionId => (uint)Process.GetCurrentProcess().SessionId;

        public static bool IsSessionLocked() => QuerySessionLocked(CurrentSessionId) ?? false;

        /// <summary>
        /// 本次登录是否还在启动宽限内。查不到登录时间时返回 false，避免把 Win+L 当成系统锁屏。
        /// </summary>
        public static bool IsRecentLogon(int seconds)
        {
            var age = QueryLogonAgeSeconds();
            return age.HasValue && age.Value >= 0 && age.Value < seconds;
        }

        private static double? QueryLogonAgeSeconds()
        {
            IntPtr buffer = IntPtr.Zero;
            uint bytes = 0;
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, CurrentSessionId, WTS_INFO_CLASS.WTSLogonTime,
                    ref buffer, ref bytes) || buffer == IntPtr.Zero || bytes < sizeof(long))
                    return null;
                var fileTime = Marshal.ReadInt64(buffer);
                if (fileTime <= 0) return null;
                return (DateTime.UtcNow - DateTime.FromFileTimeUtc(fileTime)).TotalSeconds;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
            }
        }

        internal static bool? QuerySessionLocked(uint sessionId)
        {
            if (sessionId == uint.MaxValue) return null;
            // 输入桌面属于当前进程，绝不能拿远程桌面的 Default 推断另一会话已解锁。
            if (sessionId == CurrentSessionId)
            {
                try
                {
                    if (TryGetInputDesktopName(out var name))
                    {
                        if (name.Equals("Winlogon", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Disconnect", StringComparison.OrdinalIgnoreCase)) return true;
                        if (name.Equals("Default", StringComparison.OrdinalIgnoreCase)) return false;
                    }
                }
                catch { }
            }

            IntPtr infoBuffer = IntPtr.Zero;
            uint bytes = 0;
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSSessionInfoEx,
                    ref infoBuffer, ref bytes) || infoBuffer == IntPtr.Zero || bytes < Marshal.SizeOf(typeof(WTSINFOEXW)))
                    return null;
                var info = Marshal.PtrToStructure<WTSINFOEXW>(infoBuffer);
                if (info.Level != 1) return null;
                var flags = info.Data.WTSInfoExLevel1.SessionFlags;
                if (flags == 0) return true;
                if (flags == 1) return false;
            }
            catch (Exception ex) { LogHelper.WriteLine($"检查会话 {sessionId} 锁定状态失败: {ex.Message}"); }
            finally { if (infoBuffer != IntPtr.Zero) WTSFreeMemory(infoBuffer); }
            return null;
        }

        private static bool TryGetInputDesktopName(out string name)
        {
            name = null;
            const uint DESKTOP_READOBJECTS = 0x0001;
            const int UOI_NAME = 2;
            var h = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (h == IntPtr.Zero) return false;
            try
            {
                var buffer = new char[256];
                if (!GetUserObjectInformation(h, UOI_NAME, buffer, buffer.Length * 2, out _))
                    return false;
                name = new string(buffer).TrimEnd('\0');
                return !string.IsNullOrEmpty(name);
            }
            finally
            {
                CloseDesktop(h);
            }
        }
    }
}

