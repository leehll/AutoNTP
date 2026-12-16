using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace AutoNTP
{
    internal static class Program
    {
        internal const string AppName = "AutoNTP";
        internal const string TaskName = "AutoNTP Time Sync";
        internal const string ConfigDirName = "AutoNTP";
        internal const string ConfigFileName = "AutoNTP.config";
        internal const string LogFileName = "AutoNTP.log";
        internal const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        internal const string ValueName = "AutoNTP";
        internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AutoNTP";

        // Verified public NTP servers (UDP/123 test on 2026-12-16 from mainland China).
        // Ordered by preference; the tool also selects by stratum + round-trip delay.
        private static readonly string[] DefaultServers =
        {
            "ntp.aliyun.com",
            "ntp1.aliyun.com",
            "ntp.ntsc.ac.cn",
            "time.cloudflare.com",
            "cn.pool.ntp.org",
            "pool.ntp.org",
            "time.windows.com"
        };

        private const double NtpEpochOffset = 2208988800.0;
        private const int NtpTimeoutMs = 2000;

        [STAThread]
        private static int Main(string[] args)
        {
            string mode = "";
            bool quiet = false;
            string customServer = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("/") || a.StartsWith("-"))
                {
                    string key = a.TrimStart('/', '-').ToLowerInvariant();
                    if (key == "sync" || key == "now") mode = "sync";
                    else if (key == "install") mode = "install";
                    else if (key == "uninstall") mode = "uninstall";
                    else if (key == "status") mode = "status";
                    else if (key == "help" || key == "h" || key == "?") mode = "help";
                    else if (key == "timeis") mode = "timeis";
                    else if (key == "quiet" || key == "q") quiet = true;
                    else if (key == "server" && i + 1 < args.Length) customServer = args[++i];
                }
            }

            if (mode.Length == 0)
            {
                // Source installer (anywhere else) with no args = install UI.
                // Installed copy with no args = silent sync (it is the running program).
                bool fromInstalled = string.Equals(
                    Path.GetFullPath(Assembly.GetExecutingAssembly().Location),
                    Path.GetFullPath(TargetExePath), StringComparison.OrdinalIgnoreCase);
                mode = fromInstalled ? "sync" : "install";
            }

            switch (mode)
            {
                case "install":
                    if (quiet) return InstallCore(null, customServer) ? 0 : 1;
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new InstallerForm(customServer));
                    return 0;
                case "sync":
                    return SyncCore(6, 8, 3, null);
                case "timeis":
                    return SyncFromTimeIs() ? 0 : 1;
                case "uninstall":
                    return UninstallCore() ? 0 : 1;
                case "status":
                    ShowStatus();
                    return 0;
                default:
                    ShowHelp();
                    return 0;
            }
        }

        // ---------- Paths ----------

        private static string ConfigDir
        {
            get
            {
                string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (string.IsNullOrEmpty(pd)) pd = Path.GetPathRoot(Assembly.GetExecutingAssembly().Location);
                return Path.Combine(pd, ConfigDirName);
            }
        }

        private static string InstallDir
        {
            get
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (string.IsNullOrEmpty(pf))
                {
                    string root = Path.GetPathRoot(ConfigDir);
                    if (string.IsNullOrEmpty(root)) root = @"C:\";
                    pf = Path.Combine(root, "Program Files");
                }
                return Path.Combine(pf, AppName);
            }
        }

        private static string TargetExePath { get { return Path.Combine(InstallDir, AppName + ".exe"); } }
        private static string ConfigPath { get { return Path.Combine(ConfigDir, ConfigFileName); } }
        private static string LogPath { get { return Path.Combine(ConfigDir, LogFileName); } }

        private static readonly object LogLock = new object();

        internal static void Log(string msg)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(ConfigDir);
                    string line = string.Format("{0} [{1}] {2}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        WindowsIdentity.GetCurrent().Name, msg);
                    File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { /* logging must never break sync */ }
        }

        private static bool IsAdmin()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        // ---------- Installer ----------

        internal static bool InstallCore(Action<string, int> report, string customServer)
        {
            try
            {
                if (!IsAdmin())
                {
                    Report(report, "需要管理员权限才能安装。", -1);
                    return false;
                }

                Report(report, "正在准备安装目录...", 5);
                Directory.CreateDirectory(ConfigDir);
                Directory.CreateDirectory(InstallDir);

                string src = Assembly.GetExecutingAssembly().Location;
                if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(TargetExePath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(src, TargetExePath, true);
                    Log("Installed executable to " + TargetExePath);
                }

                Report(report, "正在写入 NTP 服务器配置...", 15);
                List<string> servers = new List<string>(DefaultServers);
                if (!string.IsNullOrEmpty(customServer))
                {
                    servers.Clear();
                    servers.Add(customServer.Trim());
                }
                File.WriteAllLines(ConfigPath, servers.ToArray(), Encoding.UTF8);

                Report(report, "正在禁用 Windows Time 服务（避免覆盖同步结果）...", 25);
                DisableWindowsTimeService();

                Report(report, "正在设置时区（中国标准时间 UTC+8）...", 35);
                SetChinaTimeZone();

                Report(report, "正在创建开机自动同步任务...", 45);
                bool taskOk = CreateScheduledTask();
                bool logonOk = CreateLogonTask();
                // Remove any Run-key entry from older versions: the manifest requires
                // elevation, so a Run-key launch would show a UAC prompt at every logon.
                RemoveRunKey();
                if (!taskOk) Log("Scheduled task creation failed; relying on Run key.");
                if (!logonOk) Log("Logon task creation failed; relying on boot task.");

                Report(report, "正在注册卸载信息...", 55);
                RegisterUninstallEntry();

                Report(report, "正在首次同步系统时间...", 60);
                int sync = SyncCore(2, 3, 2, m => Report(report, m, -1));

                Report(report, sync == 0
                    ? "安装完成！以后每次开机都会在后台静默同步时间。"
                    : "安装完成，但首次同步未成功；开机后会自动重试。", 100);
                Log("Install finished, sync exit=" + sync);
                return true;
            }
            catch (Exception ex)
            {
                Log("Install failed: " + ex);
                Report(report, "安装失败: " + ex.Message, -1);
                return false;
            }
        }

        private static void Report(Action<string, int> report, string msg, int percent)
        {
            if (report != null) report(msg, percent);
            Log(msg);
        }

        private static bool UninstallCore()
        {
            try
            {
                if (!IsAdmin()) return false;
                if (TaskExists(TaskName))
                    RunProcess("schtasks.exe", "/delete /tn \"" + TaskName + "\" /f");
                using (Microsoft.Win32.RegistryKey key =
                    Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, true))
                    if (key != null) key.DeleteValue(ValueName, false);
                Microsoft.Win32.Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
                if (TaskExists(LogonTaskName))
                    RunProcess("schtasks.exe", "/delete /tn \"" + LogonTaskName + "\" /f");
                RunProcess("sc.exe", "config W32Time start= delayed-auto");
                RunProcess("net.exe", "start W32Time");
                Log("Uninstalled.");
                try { if (File.Exists(LogPath)) File.Delete(LogPath); } catch { }
                if (Directory.Exists(ConfigDir)) Directory.Delete(ConfigDir, true);
                // A running exe cannot delete its own folder: let a detached cmd do it.
                if (Directory.Exists(InstallDir))
                {
                    ProcessStartInfo psi = new ProcessStartInfo("cmd.exe",
                        "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + InstallDir + "\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    Process.Start(psi);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log("Uninstall failed: " + ex);
                return false;
            }
        }

        private static void RegisterUninstallEntry()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                    Microsoft.Win32.Registry.LocalMachine.CreateSubKey(UninstallKey))
                {
                    if (key == null) return;
                    key.SetValue("DisplayName", "AutoNTP 时间自动同步工具", Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("DisplayVersion", "1.1.0", Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("Publisher", "AutoNTP", Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("InstallLocation", InstallDir, Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("UninstallString", "\"" + TargetExePath + "\" /uninstall",
                        Microsoft.Win32.RegistryValueKind.String);
                    key.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    key.SetValue("EstimatedSize", 20, Microsoft.Win32.RegistryValueKind.DWord);
                }
            }
            catch (Exception ex) { Log("RegisterUninstallEntry failed: " + ex.Message); }
        }

        private static void DisableWindowsTimeService()
        {
            try
            {
                using (ServiceController sc = new ServiceController("W32Time"))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    }
                }
                RunProcess("sc.exe", "config W32Time start= disabled");
                Log("Windows Time service stopped and disabled.");
            }
            catch (Exception ex) { Log("Failed to disable W32Time: " + ex.Message); }
        }

        private static void SetChinaTimeZone()
        {
            try
            {
                int code;
                string current = RunProcess("cmd.exe", "/c tzutil /g", out code).Trim();
                if (!string.Equals(current, "China Standard Time", StringComparison.OrdinalIgnoreCase))
                {
                    RunProcess("cmd.exe", "/c tzutil /s \"China Standard Time\"");
                    Log("Timezone changed from " + current + " to China Standard Time.");
                }
            }
            catch (Exception ex) { Log("Timezone check failed: " + ex.Message); }
        }

        private static bool TaskExists(string name)
        {
            int code;
            // Exit code 0 = task exists; 1 = not found. Avoid localized field names.
            RunProcess("schtasks.exe", "/query /tn \"" + name + "\"", out code);
            return code == 0;
        }

        private static bool CreateScheduledTask()
        {
            try
            {
                // schtasks /create stamps StartBoundary with the CURRENT date. If the user
                // later sets the clock to an earlier date, the trigger start is in the future
                // and the task never fires. Register XML with NO StartBoundary: the trigger
                // is then always active regardless of what the system clock is changed to.
                string xml = BuildTaskXml("AutoNTP boot time sync", "S-1-5-18", true,
                    "<BootTrigger><Delay>PT1M</Delay><Enabled>true</Enabled></BootTrigger>");
                return RegisterTaskFromXml(TaskName, xml);
            }
            catch (Exception ex)
            {
                Log("CreateScheduledTask failed: " + ex.Message);
                return false;
            }
        }

        internal const string LogonTaskName = "AutoNTP Time Sync Logon";

        private static bool CreateLogonTask()
        {
            try
            {
                // Also sync at every logon, with the highest run level: Task Scheduler
                // starts it elevated without a UAC prompt, so it stays silent.
                string userSid = WindowsIdentity.GetCurrent().User.Value;
                string xml = BuildTaskXml("AutoNTP logon time sync", userSid, false,
                    "<LogonTrigger><Enabled>true</Enabled></LogonTrigger>");
                return RegisterTaskFromXml(LogonTaskName, xml);
            }
            catch (Exception ex)
            {
                Log("CreateLogonTask failed: " + ex.Message);
                return false;
            }
        }

        // Task XML without a StartBoundary (always active regardless of system date) and
        // with settings that prevent the task from being skipped on battery or idle.
        private static string BuildTaskXml(string description, string userId, bool isSystem,
            string triggerXml)
        {
            string runLevel = isSystem ? "HighestAvailable" : "HighestAvailable";
            string logonType = isSystem ? "" : "<LogonType>InteractiveToken</LogonType>";
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>" + SecurityEscape(description) + "</Description></RegistrationInfo>" +
                "<Triggers>" + triggerXml + "</Triggers>" +
                "<Principals><Principal id=\"Author\">" +
                "<UserId>" + userId + "</UserId>" + logonType +
                "<RunLevel>" + runLevel + "</RunLevel>" +
                "</Principal></Principals>" +
                "<Settings>" +
                "<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<AllowHardTerminate>true</AllowHardTerminate>" +
                "<StartWhenAvailable>true</StartWhenAvailable>" +
                "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>" +
                "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd>" +
                "<RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
                "<AllowStartOnDemand>true</AllowStartOnDemand>" +
                "<Enabled>true</Enabled>" +
                "<Hidden>false</Hidden>" +
                "<RunOnlyIfIdle>false</RunOnlyIfIdle>" +
                "<WakeToRun>false</WakeToRun>" +
                "<ExecutionTimeLimit>PT10M</ExecutionTimeLimit>" +
                "<Priority>7</Priority>" +
                "</Settings>" +
                "<Actions Context=\"Author\"><Exec>" +
                "<Command>\"" + SecurityEscape(TargetExePath) + "\"</Command>" +
                "<Arguments>/sync /quiet</Arguments>" +
                "</Exec></Actions>" +
                "</Task>";
        }

        private static string SecurityEscape(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                    .Replace("\"", "&quot;");
        }

        private static bool RegisterTaskFromXml(string name, string xml)
        {
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "AutoNTP-task-" + Guid.NewGuid().ToString("N") + ".xml");
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                int code;
                string outp = RunProcess("schtasks.exe",
                    "/create /tn \"" + name + "\" /xml \"" + tmp + "\" /f", out code);
                try { File.Delete(tmp); } catch { }
                Log("Register task '" + name + "' exit=" + code + " output: " + outp);
                return TaskExists(name);
            }
            catch (Exception ex)
            {
                Log("RegisterTaskFromXml failed: " + ex.Message);
                return false;
            }
        }

        private static void RemoveRunKey()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                    Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, true))
                    if (key != null) key.DeleteValue(ValueName, false);
            }
            catch { }
        }

        // ---------- Status / Help ----------

        private static void ShowStatus()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("安装目录: " + InstallDir + (Directory.Exists(InstallDir) ? " (存在)" : " (不存在)"));
            sb.AppendLine("程序副本: " + TargetExePath + (File.Exists(TargetExePath) ? " (存在)" : " (不存在)"));
            sb.AppendLine("计划任务: " + (TaskExists(TaskName) ? "已启用 (开机时自动同步)" : "未安装"));
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                    Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey, false))
                {
                    object v = key == null ? null : key.GetValue(ValueName);
                    sb.AppendLine("登录自启: " + (v == null ? "未安装" : v.ToString()));
                }
            }
            catch { sb.AppendLine("登录自启: 读取失败"); }
            try
            {
                using (ServiceController sc = new ServiceController("W32Time"))
                    sb.AppendLine("Windows Time 服务: " + sc.Status + " / " + sc.StartType);
            }
            catch { }
            sb.AppendLine("当前系统时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
            string text = sb.ToString();
            Log("STATUS:\n" + text);
            MessageBox.Show(text, "AutoNTP 状态", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void ShowHelp()
        {
            MessageBox.Show(
                "AutoNTP 时间自动同步工具 (Windows 7+)\n\n" +
                "双击 AutoNTP.exe 打开安装程序；安装后每次开机自动在后台静默同步时间，\n" +
                "不显示任何窗口。NTP 失败时会静默读取 time.is 网页时间校准。\n\n" +
                "命令行:\n" +
                "  /install    安装（配合 /quiet 可静默安装）\n" +
                "  /sync       立即同步（后台静默）\n" +
                "  /timeis     仅使用 time.is 网页时间校准\n" +
                "  /status     查看状态\n" +
                "  /uninstall  卸载\n" +
                "  /server <地址>  安装时指定 NTP 服务器",
                "AutoNTP", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------- Synchronization ----------

        private static List<string> LoadServers()
        {
            var list = new List<string>();
            try
            {
                if (File.Exists(ConfigPath))
                    list.AddRange(File.ReadAllLines(ConfigPath)
                        .Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith("#")));
            }
            catch { }
            if (list.Count == 0) list.AddRange(DefaultServers);
            return list;
        }

        private sealed class NtpResult
        {
            public string Host;
            public string Server;
            public int Stratum;
            public long OffsetMs;
            public long RttMs;
            public DateTime CorrectedUtc;
        }

        private static int SyncCore(int ntpRounds, int roundDelaySec, int timeIsAttempts,
            Action<string> report)
        {
            List<string> servers = LoadServers();

            for (int round = 1; round <= ntpRounds; round++)
            {
                if (report != null) report("正在同步系统时间（第 " + round + " 次尝试）...");
                Log("NTP sync attempt " + round);

                NtpResult best = QueryBestServer(servers);
                if (best != null)
                {
                    Log(string.Format("Selected NTP {0}: offset {1} ms, rtt {2} ms, stratum {3}",
                        best.Server, best.OffsetMs, best.RttMs, best.Stratum));
                    // Apply the measured offset to the CURRENT local clock: the result
                    // was captured when that server answered, which may be seconds ago.
                    if (SetSystemTime(DateTime.UtcNow.AddMilliseconds(best.OffsetMs)))
                    {
                        Thread.Sleep(300);
                        NtpResult verify = QueryServer(best.Host);
                        if (verify == null || Math.Abs(verify.OffsetMs) < 1500)
                        {
                            Log("Time synchronized via NTP successfully.");
                            if (report != null) report("时间同步成功（NTP）。");
                            return 0;
                        }
                        Log("Verification offset " + verify.OffsetMs + " ms; retrying.");
                    }
                    else
                    {
                        Log("SetSystemTime failed: " + Marshal.GetLastWin32Error());
                    }
                }

                if (round < ntpRounds) Thread.Sleep(roundDelaySec * 1000);
            }

            // NTP failed: fall back to time.is page time (silently, no browser window).
            for (int i = 1; i <= timeIsAttempts; i++)
            {
                if (report != null) report("NTP 同步失败，正在静默获取 time.is 网页时间...");
                Log("time.is fallback attempt " + i);
                if (SyncFromTimeIs())
                {
                    Log("Time synchronized via time.is successfully.");
                    if (report != null) report("已使用 time.is 网页时间校准。");
                    return 0;
                }
                if (i < timeIsAttempts) Thread.Sleep(5000);
            }

            Log("All time sync methods failed.");
            if (report != null) report("时间同步失败（NTP 与 time.is 均不可用）。");
            return 1;
        }

        private static NtpResult QueryBestServer(IEnumerable<string> servers)
        {
            NtpResult best = null;
            foreach (string server in servers)
            {
                NtpResult r = QueryServer(server);
                if (r == null)
                {
                    Log("NTP " + server + ": no response");
                    continue;
                }
                Log(string.Format("NTP {0}: stratum {1}, offset {2} ms, rtt {3} ms",
                    server, r.Stratum, r.OffsetMs, r.RttMs));
                // Prefer authoritative low-stratum sources with low network jitter.
                if (best == null || r.Stratum < best.Stratum ||
                    (r.Stratum == best.Stratum && r.RttMs < best.RttMs))
                    best = r;
            }
            return best;
        }

        private static NtpResult QueryServer(string host)
        {
            IPAddress[] ips;
            try { ips = Dns.GetHostAddresses(host); }
            catch { return null; }
            foreach (IPAddress ip in ips)
            {
                if (ip.AddressFamily != AddressFamily.InterNetwork &&
                    ip.AddressFamily != AddressFamily.InterNetworkV6) continue;
                try
                {
                    using (UdpClient udp = new UdpClient(ip.AddressFamily))
                    {
                        udp.Client.ReceiveTimeout = NtpTimeoutMs;
                        udp.Client.SendTimeout = NtpTimeoutMs;
                        byte[] req = new byte[48];
                        req[0] = 0x23; // LI=0, VN=4, Mode=3 (client)
                        IPEndPoint endpoint = new IPEndPoint(ip, 123);
                        double t1 = NtpNow();
                        udp.Send(req, req.Length, endpoint);
                        IPEndPoint remote = endpoint;
                        byte[] resp = udp.Receive(ref remote);
                        double t4 = NtpNow();
                        if (resp.Length < 48) continue;

                        int li = (resp[0] >> 6) & 0x03;
                        if (li == 3) continue;
                        int stratum = resp[1];
                        if (stratum == 0 || stratum > 15) continue;

                        double t2 = ReadNtpSeconds(resp, 32);
                        double t3 = ReadNtpSeconds(resp, 40);
                        if (t2 <= 0 || t3 <= 0) continue;

                        double rttSec = t4 - t1;
                        double offset = ((t2 - t1) + (t3 - t4)) / 2.0;
                        if (double.IsNaN(offset) || double.IsInfinity(offset)) continue;
                        if (Math.Abs(offset) > 100 * 365 * 24 * 3600.0) continue;

                        DateTime correctedUtc = NtpSecondsToUtc(NtpNow() + offset);
                        return new NtpResult
                        {
                            Host = host,
                            Server = host + " (" + ip + ")",
                            Stratum = stratum,
                            OffsetMs = (long)Math.Round(offset * 1000.0),
                            RttMs = (long)Math.Round(rttSec * 1000.0),
                            CorrectedUtc = correctedUtc
                        };
                    }
                }
                catch { /* try next address */ }
            }
            return null;
        }

        private static double ReadNtpSeconds(byte[] b, int offset)
        {
            ulong sec = 0, frac = 0;
            for (int i = 0; i < 4; i++)
            {
                sec = (sec << 8) | b[offset + i];
                frac = (frac << 8) | b[offset + 4 + i];
            }
            return (double)sec + (double)frac / 4294967296.0;
        }

        private static double NtpNow()
        {
            double unixSeconds = DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond - 62135596800.0;
            return unixSeconds + NtpEpochOffset;
        }

        private static DateTime NtpSecondsToUtc(double ntpSeconds)
        {
            // DateTime ticks are counted from 0001-01-01, not from the Unix epoch.
            double unixTicks = (ntpSeconds - NtpEpochOffset) * TimeSpan.TicksPerSecond +
                               62135596800.0 * TimeSpan.TicksPerSecond;
            if (double.IsNaN(unixTicks) || double.IsInfinity(unixTicks) ||
                unixTicks < DateTime.MinValue.Ticks || unixTicks > DateTime.MaxValue.Ticks)
                return DateTime.UtcNow;
            return new DateTime((long)Math.Round(unixTicks), DateTimeKind.Utc);
        }

        // Fallback: silently fetch https://time.is/ (no browser window), use the
        // page's HTTP Date header (atomic-clock-synced server time) as UTC.
        private static bool SyncFromTimeIs()
        {
            try
            {
                // Enable TLS 1.2 on older Windows 7 .NET 4.0 systems (numeric cast for
                // compatibility with reference assemblies that lack the enum value).
                ServicePointManager.SecurityProtocol =
                    (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls;

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://time.is/");
                req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                                "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
                req.Accept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
                req.Headers["Accept-Language"] = "en-US,en;q=0.9";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.KeepAlive = false;

                Stopwatch sw = Stopwatch.StartNew();
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    sw.Stop();
                    long headerMs = sw.ElapsedMilliseconds;
                    string dateHeader = resp.Headers["Date"];
                    if (string.IsNullOrEmpty(dateHeader)) return false;

                    DateTime serverUtc;
                    if (!DateTime.TryParseExact(dateHeader, "r", CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out serverUtc))
                        return false;

                    string html;
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        html = sr.ReadToEnd();
                    if (html.IndexOf("time.is", StringComparison.OrdinalIgnoreCase) < 0) return false;

                    Match m = Regex.Match(html, "<time[^>]*id=[\"']clock[\"'][^>]*>([^<]+)</time>");
                    string clock = m.Success ? m.Groups[1].Value.Trim() : "?";

                    // Date header has one-second precision; add half the measured RTT.
                    DateTime targetUtc = serverUtc.AddMilliseconds(headerMs / 2.0);
                    Log("time.is page fetched: Date=" + dateHeader + ", clock=" + clock +
                        ", rtt=" + headerMs + " ms");
                    if (!SetSystemTime(targetUtc))
                    {
                        Log("time.is SetSystemTime failed: " + Marshal.GetLastWin32Error());
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log("time.is fallback failed: " + ex.Message);
                return false;
            }
        }

        // ---------- Win32 time APIs ----------

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string systemName, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetSystemTime(ref SYSTEMTIME st);

        private static bool SetSystemTime(DateTime utc)
        {
            EnableSystemtimePrivilege();
            SYSTEMTIME st = new SYSTEMTIME
            {
                Year = (ushort)utc.Year,
                Month = (ushort)utc.Month,
                Day = (ushort)utc.Day,
                DayOfWeek = (ushort)utc.DayOfWeek,
                Hour = (ushort)utc.Hour,
                Minute = (ushort)utc.Minute,
                Second = (ushort)utc.Second,
                Milliseconds = (ushort)utc.Millisecond
            };
            return SetSystemTime(ref st);
        }

        private static void EnableSystemtimePrivilege()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out token)) return;
            try
            {
                LUID luid;
                if (LookupPrivilegeValue(null, "SeSystemtimePrivilege", out luid))
                {
                    TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Luid = luid,
                        Attributes = 2 // SE_PRIVILEGE_ENABLED
                    };
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally { CloseHandle(token); }
        }

        // ---------- Process helper ----------

        private static string RunProcess(string file, string arguments)
        {
            int dummy;
            return RunProcess(file, arguments, out dummy);
        }

        private static string RunProcess(string file, string arguments, out int exitCode)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, arguments)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(psi))
                {
                    if (p == null) { exitCode = -1; return ""; }
                    string outp = p.StandardOutput.ReadToEnd();
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    try { exitCode = p.ExitCode; }
                    catch { exitCode = -1; }
                    return outp + err;
                }
            }
            catch (Exception ex)
            {
                exitCode = -1;
                Log("RunProcess(" + file + ") failed: " + ex.Message);
                return "";
            }
        }
    }

    // WinForms installer window. Double-clicking AutoNTP.exe opens this window.
    internal sealed class InstallerForm : Form
    {
        private readonly string _customServer;
        private readonly Label _lblTitle;
        private readonly Label _lblDesc;
        private readonly Label _lblStatus;
        private readonly ProgressBar _bar;
        private readonly Button _btnInstall;
        private readonly Button _btnClose;
        private bool _busy;

        public InstallerForm(string customServer)
        {
            _customServer = customServer;
            Text = "AutoNTP 安装程序";
            ClientSize = new Size(520, 300);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9F);

            _lblTitle = new Label
            {
                Text = "AutoNTP 时间自动同步工具",
                Font = new Font("Microsoft YaHei UI", 16F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 90, 160),
                AutoSize = true,
                Location = new Point(24, 20)
            };
            _lblDesc = new Label
            {
                Text = "安装后程序会在后台静默运行，不显示任何窗口。\n" +
                       "每次开机自动同步系统时间；若 NTP 同步失败，\n" +
                       "会自动静默获取 time.is 网页时间并校准系统时间。",
                AutoSize = true,
                Location = new Point(26, 62),
                ForeColor = Color.FromArgb(70, 70, 70)
            };
            _bar = new ProgressBar
            {
                Location = new Point(26, 140),
                Size = new Size(466, 22),
                Minimum = 0,
                Maximum = 100
            };
            _lblStatus = new Label
            {
                Text = "点击“安装”开始。",
                AutoSize = true,
                Location = new Point(26, 172),
                ForeColor = Color.FromArgb(40, 40, 40)
            };
            _btnInstall = new Button
            {
                Text = "安装",
                Size = new Size(110, 34),
                Location = new Point(270, 236)
            };
            _btnInstall.Click += (s, e) => StartInstall();
            _btnClose = new Button
            {
                Text = "取消",
                Size = new Size(110, 34),
                Location = new Point(390, 236)
            };
            _btnClose.Click += (s, e) => Close();

            Controls.Add(_lblTitle);
            Controls.Add(_lblDesc);
            Controls.Add(_bar);
            Controls.Add(_lblStatus);
            Controls.Add(_btnInstall);
            Controls.Add(_btnClose);
            AcceptButton = _btnInstall;
            CancelButton = _btnClose;
        }

        private void StartInstall()
        {
            if (_busy) return;
            _busy = true;
            _btnInstall.Enabled = false;
            _btnClose.Enabled = false;
            _lblStatus.Text = "正在安装...";
            _bar.Value = 0;

            Thread t = new Thread(() =>
            {
                bool ok = Program.InstallCore((msg, pct) =>
                {
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            _lblStatus.Text = msg;
                            if (pct >= 0) _bar.Value = Math.Max(0, Math.Min(100, pct));
                        }));
                    }
                    catch { }
                }, _customServer);

                if (IsDisposed) return;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        _busy = false;
                        _btnInstall.Enabled = !ok;
                        _btnClose.Enabled = true;
                        _btnClose.Text = ok ? "完成" : "关闭";
                        if (ok) _bar.Value = 100;
                    }));
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }
    }
}
