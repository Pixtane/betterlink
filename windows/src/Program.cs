using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

// Without this, the runtime treats the exe as a .NET 4.0 app and uses legacy TLS/DPI quirks.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
// File version info: Windows shows these in Startup apps, Task Manager and file properties.
[assembly: AssemblyTitle("BetterLink")]
[assembly: AssemblyProduct("BetterLink")]
[assembly: AssemblyCompany("Pixtane")]
[assembly: AssemblyDescription("Phone to PC photo backup")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Pixtane")]
[assembly: AssemblyVersion("1.0.2.0")]
[assembly: AssemblyFileVersion("1.0.2.0")]
[assembly: AssemblyInformationalVersion("1.0.2")]

namespace BetterLink
{
    static class Program
    {
        public const string ShowEventName = "Local\\BetterLink.ShowWindow";

        public static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "BetterLink");

        /// <summary>
        /// A downloaded BetterLink.exe installs (or updates) itself on first run: copies to
        /// %LOCALAPPDATA%\Programs\BetterLink, adds a Start menu shortcut, turns on autostart the first time,
        /// starts the installed copy and exits. No admin rights needed. "--portable" skips this.
        /// </summary>
        static bool SelfInstall(string[] args)
        {
            if (args.Any(a => a.Equals("--portable", StringComparison.OrdinalIgnoreCase))) return false;
            string me = Path.GetFullPath(Application.ExecutablePath);
            string target = Path.Combine(InstallDir, "BetterLink.exe");
            if (string.Equals(me, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                bool firstInstall = !File.Exists(Path.Combine(Config.Dir, "config.ini"));
                int self = Process.GetCurrentProcess().Id;
                foreach (var p in Process.GetProcessesByName("BetterLink"))
                    if (p.Id != self) try { p.Kill(); p.WaitForExit(5000); } catch { }
                Directory.CreateDirectory(InstallDir);
                File.Copy(me, target, true);
                try
                {
                    var shType = Type.GetTypeFromProgID("WScript.Shell");
                    object sh = Activator.CreateInstance(shType);
                    object lnk = shType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh,
                        new object[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "BetterLink.lnk") });
                    lnk.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
                    lnk.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                }
                catch { }
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    if (firstInstall || k.GetValue("BetterLink") != null) k.SetValue("BetterLink", "\"" + target + "\" --tray");
                Process.Start(target);
                return true;
            }
            catch (Exception e)
            {
                MessageBox.Show("BetterLink couldn't install itself (" + e.Message + ").\nIt will run from where it is now.", "BetterLink");
                return false;
            }
        }

        [STAThread]
        static void Main(string[] args)
        {
            bool trayOnly = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
            if (SelfInstall(args)) return;
            bool created;
            using (var mutex = new Mutex(true, "Local\\BetterLink.Engine", out created))
            {
                if (!created)
                {
                    // engine already running: just ask it to show the window
                    if (!trayOnly)
                        try { using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) ev.Set(); } catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try { Engine.Init(); }
                catch (Exception e)
                {
                    MessageBox.Show("BetterLink can't read its settings in " + Config.Dir + ":\n" + e.Message + "\n\nNothing was changed. Close programs that may be using the file and start BetterLink again.", "BetterLink");
                    return;
                }
                try { Tls.Init(); }
                catch (Exception e) { MessageBox.Show("BetterLink could not open or create its encryption certificate:\n" + e.Message, "BetterLink"); return; }
                Server.EnsureStarted();
                Relay.Start();
                var app = new TrayApp(!trayOnly);
                if (trayOnly) Native.TrimMemory();
                Application.Run(app);
                GC.KeepAlive(mutex);
            }
        }
    }
}
