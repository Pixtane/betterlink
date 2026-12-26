using System;
using System.Runtime.InteropServices;

namespace BetterLink
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag; // 1 = battery/energy saver on
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        [DllImport("kernel32.dll")]
        static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);

        /// <summary>Keep a socket out of child processes. adb leaves a server running that would otherwise hold our
        /// ports open after BetterLink exits, so the next start couldn't listen.</summary>
        public static void NoInherit(System.Net.Sockets.Socket s)
        {
            try { SetHandleInformation(s.Handle, 1 /* HANDLE_FLAG_INHERIT */, 0); } catch { }
        }

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr handle);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public static void UseRoundedCorners(IntPtr hwnd)
        {
            try { int v = 2; DwmSetWindowAttribute(hwnd, 33, ref v, 4); } catch { }
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        /// <summary>Dark or light window title bar (Windows 10 1809+ / 11).</summary>
        public static void DarkTitleBar(IntPtr hwnd, bool dark)
        {
            try { int v = dark ? 1 : 0; if (DwmSetWindowAttribute(hwnd, 20, ref v, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref v, 4); } catch { }
        }

        /// <summary>Dark or light scrollbars / common-control parts for one window.</summary>
        public static void ControlTheme(IntPtr hwnd, bool dark, string darkName = "DarkMode_Explorer")
        {
            try { SetWindowTheme(hwnd, dark ? darkName : "Explorer", null); } catch { }
        }

        /// <summary>Releases unused memory back to the OS (used after the window closes).</summary>
        public static void TrimMemory()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            try { SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1)); } catch { }
        }
    }
}
