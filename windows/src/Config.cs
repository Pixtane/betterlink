using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace BetterLink
{
    class Device
    {
        public string Token = "";
        public string Name = "Phone";
        public string Dest = "";
        public string AdbSerial = "";
        public DateTime LastSeen = DateTime.MinValue;
        public long Files;
        public long Bytes;
        public string RelayId = "";
        public string RelaySecret = "";
        public string RelayUsage = "";
        public List<string> PushFolders = new List<string>(); // PC folders copied to this phone (PC -> phone)
        public string PushDest = "";    // folder the phone saves them in, as the phone reported it ("" = not chosen yet)  // this phone's relay usage this month, as it last reported: "yyyy-MM,bytes,simpleOps,advancedOps"
    }

    class Config
    {
        public int ThemeMode;           // window look: 0 = follow Windows, 1 = light, 2 = dark
        public string BackupRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PhoneBackup");
        public string Excluded = "";
        public string RelayUrl = "";   // optional internet relay, e.g. https://relay.example.com (empty = off)
        public string RelayKey = "";
        // Internet relay only: files above the limit need approval on the phone. Synced with the phone (newest change wins).
        public bool RelayLimitOn = true;
        public int RelayLimitMB = 25;
        public long RelayLimitAt;       // unix ms of the last change (0 = default, never changed)
        public string RelayUsagePc = ""; // "yyyy-MM,bytes,simpleOps,advancedOps" — this PC's own relay calls this month
        public string RelayStats = "";   // "checkedAtMs,storedBytes,blobs,storageLimit,advOpsLimit,simpleOpsLimit,transferLimit"
        public bool RelayDirty;          // files moved through the relay since the last stats check
        public bool RespectBatterySaver = true;
        public bool Notifications = true;
        public bool UseAdb = true;
        public string AdbPath = "";
        public int Port = 47800;
        public int EveningHour = 21;
        public int EveningMinute = 0;
        public DateTime PauseUntil = DateTime.MinValue;
        public bool PauseUntilCharging;
        public string PcId = "";
        public DateTime LastSync = DateTime.MinValue;
        public int LastSyncFiles;
        public List<Device> Devices = new List<Device>();

        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BetterLink");
        static string FilePath { get { return Path.Combine(Dir, "config.ini"); } }
        static readonly object Lock = new object();

        public string[] ExcludedList()
        {
            return Excluded.Split(new[] { ';', ',', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        }

        public bool IsExcluded(string bucket)
        {
            foreach (var e in ExcludedList())
                if (string.Equals(e, bucket, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public Device FindByToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            lock (Lock) return Devices.FirstOrDefault(d => d.Token == token);
        }

        public Device FindByName(string name)
        {
            lock (Lock) return Devices.FirstOrDefault(d => string.Equals(d.Name, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public Device FindByTokenHash(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return null;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                lock (Lock)
                    return Devices.FirstOrDefault(d => string.Equals(hash.Trim(),
                        BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(d.Token))).Replace("-", ""), StringComparison.OrdinalIgnoreCase));
        }

        public Device FindBySerial(string serial)
        {
            lock (Lock) return Devices.FirstOrDefault(d => d.AdbSerial == serial);
        }

        public Device AddDevice(string name, string serial)
        {
            var d = new Device
            {
                Token = NewToken(),
                AdbSerial = serial ?? ""
            };
            lock (Lock)
            {
                // two phones of the same model get their own name and folder ("Pixel 8", "Pixel 8 (2)")
                string baseName = string.IsNullOrWhiteSpace(name) ? "Phone" : name.Trim(), n = baseName;
                for (int i = 2; Devices.Any(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(x.Dest, Path.Combine(BackupRoot, Store.SafeName(n)), StringComparison.OrdinalIgnoreCase)); i++)
                    n = baseName + " (" + i + ")";
                d.Name = n;
                d.Dest = Path.Combine(BackupRoot, Store.SafeName(n));
                Devices.Add(d);
            }
            Save();
            return d;
        }

        public void RemoveDevice(Device d)
        {
            lock (Lock) Devices.Remove(d);
            Save();
        }

        static string NewToken()
        {
            var b = new byte[18];
            using (var r = System.Security.Cryptography.RandomNumberGenerator.Create()) r.GetBytes(b);
            return Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_');
        }

        static string E(string s) { return Uri.EscapeDataString(s ?? ""); }
        static string U(string s) { return Uri.UnescapeDataString(s ?? ""); }

        public static Config Load()
        {
            var c = new Config();
            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int i = raw.IndexOf('=');
                        if (i <= 0) continue;
                        string k = raw.Substring(0, i).Trim(), v = raw.Substring(i + 1);
                        switch (k)
                        {
                            case "BackupRoot": c.BackupRoot = U(v); break;
                            case "Excluded": c.Excluded = U(v); break;
                            case "RelayUrl": c.RelayUrl = U(v); break;
                            case "RelayKey": c.RelayKey = U(v); break;
                            case "RelayLimitOn": c.RelayLimitOn = v == "1"; break;
                            case "RelayLimitMB": int.TryParse(v, out c.RelayLimitMB); break;
                            case "RelayLimitAt": long.TryParse(v, out c.RelayLimitAt); break;
                            case "RelayUsagePc": c.RelayUsagePc = U(v); break;
                            case "RelayStats": c.RelayStats = U(v); break;
                            case "RelayDirty": c.RelayDirty = v == "1"; break;
                            case "RespectBatterySaver": c.RespectBatterySaver = v == "1"; break;
                            case "Notifications": c.Notifications = v == "1"; break;
                            case "UseAdb": c.UseAdb = v == "1"; break;
                            case "Theme": int.TryParse(v, out c.ThemeMode); break;
                            case "AdbPath": c.AdbPath = U(v); break;
                            case "Port": int.TryParse(v, out c.Port); break;
                            case "EveningHour": int.TryParse(v, out c.EveningHour); break;
                            case "EveningMinute": int.TryParse(v, out c.EveningMinute); break;
                            case "PauseUntil": c.PauseUntil = new DateTime(long.Parse(v)); break;
                            case "PauseUntilCharging": c.PauseUntilCharging = v == "1"; break;
                            case "PcId": c.PcId = v; break;
                            case "LastSync": c.LastSync = new DateTime(long.Parse(v)); break;
                            case "LastSyncFiles": int.TryParse(v, out c.LastSyncFiles); break;
                            case "Device":
                                var p = v.Split('|');
                                if (p.Length >= 7)
                                    c.Devices.Add(new Device
                                    {
                                        Token = U(p[0]), Name = U(p[1]), Dest = U(p[2]), AdbSerial = U(p[3]),
                                        LastSeen = new DateTime(long.Parse(p[4])), Files = long.Parse(p[5]), Bytes = long.Parse(p[6]),
                                        RelayId = p.Length > 7 ? U(p[7]) : "", RelaySecret = p.Length > 8 ? U(p[8]) : "",
                                        RelayUsage = p.Length > 9 ? U(p[9]) : "",
                                        PushFolders = p.Length > 10 ? U(p[10]).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList() : new List<string>(),
                                        PushDest = p.Length > 11 ? U(p[11]) : ""
                                    });
                                break;
                        }
                    }
                }
            }
            catch { }
            if (c.Port <= 0 || c.Port > 65535) c.Port = 47800;
            if (c.RelayLimitMB < 1) c.RelayLimitMB = 25;
            if (string.IsNullOrEmpty(c.PcId)) { c.PcId = Guid.NewGuid().ToString("N").Substring(0, 12); c.Save(); }
            return c;
        }

        public void Save()
        {
            lock (Lock)
            {
                var sb = new StringBuilder();
                sb.AppendLine("BackupRoot=" + E(BackupRoot));
                sb.AppendLine("Excluded=" + E(Excluded));
                sb.AppendLine("RelayUrl=" + E(RelayUrl));
                sb.AppendLine("RelayKey=" + E(RelayKey));
                sb.AppendLine("RelayLimitOn=" + (RelayLimitOn ? "1" : "0"));
                sb.AppendLine("RelayLimitMB=" + RelayLimitMB);
                sb.AppendLine("RelayLimitAt=" + RelayLimitAt);
                sb.AppendLine("RelayUsagePc=" + E(RelayUsagePc));
                sb.AppendLine("RelayStats=" + E(RelayStats));
                sb.AppendLine("RelayDirty=" + (RelayDirty ? "1" : "0"));
                sb.AppendLine("RespectBatterySaver=" + (RespectBatterySaver ? "1" : "0"));
                sb.AppendLine("Notifications=" + (Notifications ? "1" : "0"));
                sb.AppendLine("UseAdb=" + (UseAdb ? "1" : "0"));
                sb.AppendLine("Theme=" + ThemeMode);
                sb.AppendLine("AdbPath=" + E(AdbPath));
                sb.AppendLine("Port=" + Port);
                sb.AppendLine("EveningHour=" + EveningHour);
                sb.AppendLine("EveningMinute=" + EveningMinute);
                sb.AppendLine("PauseUntil=" + PauseUntil.Ticks);
                sb.AppendLine("PauseUntilCharging=" + (PauseUntilCharging ? "1" : "0"));
                sb.AppendLine("PcId=" + PcId);
                sb.AppendLine("LastSync=" + LastSync.Ticks);
                sb.AppendLine("LastSyncFiles=" + LastSyncFiles);
                foreach (var d in Devices)
                    sb.AppendLine("Device=" + string.Join("|", E(d.Token), E(d.Name), E(d.Dest), E(d.AdbSerial),
                        d.LastSeen.Ticks.ToString(), d.Files.ToString(), d.Bytes.ToString(), E(d.RelayId), E(d.RelaySecret), E(d.RelayUsage),
                        E(string.Join("\n", d.PushFolders)), E(d.PushDest)));
                try
                {
                    Directory.CreateDirectory(Dir);
                    var tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
                }
                catch { }
            }
        }

        // ---- Autostart (HKCU Run key) ----
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool AutoStart
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("BetterLink") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("BetterLink", "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue("BetterLink", false);
                }
            }
        }
    }
}
