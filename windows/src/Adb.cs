using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace BetterLink
{
    /// <summary>
    /// Optional USB path: when a phone with USB debugging is plugged in, set up "adb reverse" so the phone app
    /// can reach this PC over the cable (127.0.0.1), auto-pair it and tell it to sync right away.
    /// Runs only on USB plug events / when transfers become allowed — no polling.
    /// </summary>
    static class Adb
    {
        public const string Pkg = "com.betterlink";
        static readonly object gate = new object();
        static int pending;
        public static List<string> Connected = new List<string>();

        public static string FindAdb()
        {
            var c = Engine.Cfg.AdbPath;
            if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            var sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk\platform-tools\adb.exe");
            if (File.Exists(sdk)) return sdk;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { var p = Path.Combine(dir.Trim(), "adb.exe"); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }

        static string Run(string adb, string args, int timeoutMs = 15000)
        {
            var psi = new ProcessStartInfo(adb, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                // Collect line by line: an adb server started by this command can keep the pipe open for good,
                // so waiting for the end of the output could hang.
                var sb = new System.Text.StringBuilder();
                var end = new ManualResetEvent(false);
                p.OutputDataReceived += (s, e) => { if (e.Data == null) end.Set(); else lock (sb) sb.Append(e.Data).Append('\n'); };
                p.ErrorDataReceived += (s, e) => { };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return ""; }
                end.WaitOne(1000);
                lock (sb) return sb.ToString();
            }
        }

        /// <summary>The phone's own serial number: the same over USB and wireless debugging, unlike adb's connection name.</summary>
        static string HardwareSerial(string adb, string connection)
        {
            if (connection.StartsWith("emulator-")) return connection; // all emulators report the same number
            var sn = Run(adb, "-s \"" + connection + "\" shell getprop ro.serialno").Trim();
            return sn.Length == 0 || sn == "unknown" ? connection : sn;
        }

        static bool IsWireless(string connection) { return connection.Contains("._tcp") || connection.Contains(":"); }

        /// <summary>Debounced trigger (USB plug events arrive in bursts).</summary>
        public static void Trigger(int delayMs = 2500)
        {
            if (!Engine.Cfg.UseAdb) return;
            if (Interlocked.Exchange(ref pending, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(delayMs);
                Interlocked.Exchange(ref pending, 0);
                try { Scan(); } catch { }
            });
        }

        static void Scan()
        {
            lock (gate)
            {
                var adb = FindAdb();
                if (adb == null) return;
                var serials = new List<string>();
                foreach (var line in Run(adb, "devices").Split('\n'))
                {
                    var p = line.Trim().Split('\t');
                    if (p.Length == 2 && p[1] == "device") serials.Add(p[0]);
                }
                Connected = serials;
                var seen = new HashSet<string>();
                foreach (var name in serials.OrderBy(IsWireless)) // cable first, if one phone is connected both ways
                {
                    string s = "\"" + name + "\"";
                    if (!Run(adb, "-s " + s + " shell pm path " + Pkg).Contains("package:")) continue;
                    string hw = HardwareSerial(adb, name);
                    if (!seen.Add(hw)) continue;
                    var dev = Engine.Cfg.FindBySerial(hw, name);
                    if (dev != null && dev.AdbSerial != hw) { dev.AdbSerial = hw; Engine.Cfg.Save(); }
                    if (dev == null)
                    {
                        var model = Run(adb, "-s " + s + " shell getprop ro.product.model").Trim();
                        // paired over Wi-Fi before? If exactly one such phone has this model, it's this one.
                        var wifiOnly = Engine.Cfg.Devices.Where(x => x.AdbSerial.Length == 0 && string.Equals(x.Name, model, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (model.Length > 0 && wifiOnly.Count == 1) { dev = wifiOnly[0]; dev.AdbSerial = hw; Engine.Cfg.Save(); }
                        else { dev = Engine.Cfg.AddDevice(model.Length > 0 ? model : hw, hw); Engine.Paired(dev); }
                    }
                    int port = Server.Port;
                    Run(adb, "-s " + s + " reverse tcp:" + port + " tcp:" + port);
                    var pcName = Environment.MachineName.Replace("'", "");
                    Run(adb, "-s " + s + " shell am broadcast -a com.betterlink.PAIR -n " + Pkg + "/.AdbReceiver" +
                             " --es token '" + dev.Token + "' --es pcid '" + Engine.Cfg.PcId + "' --es pcname '" + pcName + "' --es fp '" + Tls.Fingerprint + "' --ei port " + port);
                    if (Engine.Accepting)
                        Run(adb, "-s " + s + " shell am broadcast -a com.betterlink.SYNC -n " + Pkg + "/.AdbReceiver");
                }
            }
        }

        public static bool AnyConnected { get { return Connected.Count > 0; } }
    }
}
