using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Xml;

namespace CncRemoteServer
{
    public class AppConfig
    {
        public int port = 8899;
        public string pin = "130397";
        public string dogId = "00193A-993PLU-SE14";
        public string wirelessUrl = "http://127.0.0.1:7788";
        public string modbusHost = "127.0.0.1";
        public int modbusPort = 502;
        public string uploadDir = @"F:\File Cat";
        public string processDir = @"D:\SAT OXY\SAT OXY\SAT OXY\THONG SO CAT 12 KW RAYTOOL\OXY";
        public string aheadLogPath = @"C:\RaytoolSoftware\2DCutAhead2.0\Logs\AheadLog.txt";
        public string linuxWarningPath = @"C:\RaytoolSoftware\2DCutAhead2.0\System\LinuxWarning.xml";
        public string telegramBotToken = "";
        public string telegramChatId = "";
        public bool telegramEnabled = false;
        public string githubRepo = "";
        public int screenQuality = 55;
        public double screenScale = 0.85;
        public int screenFps = 30;
        public double safeTopLeftX = 0.0;
        public double safeTopLeftY = 0.0;
        public double safeTopRightX = 2050.0;
        public double safeTopRightY = 0.0;
        public double safeBottomLeftX = 0.0;
        public double safeBottomLeftY = 6200.0;
        public double safeBottomRightX = 2050.0;
        public double safeBottomRightY = 6200.0;
        public double safeRoX = 269.54;
        public double safeRoY = 286.21;
        public bool autoLaunch2DCut = true;
        public int autoLaunchDelaySec = 6;
        public bool autoConfirmBreakpointTips = true;
        public string cutAheadExePath = @"C:\RaytoolSoftware\2DCutAhead2.0\2DCutAhead2.0.exe";
        public bool useOpcUa = false;
        public string opcUaUrl = "opc.tcp://127.0.0.1:4840/EMServer";
    }

    public class AlarmEntry
    {
        public int id;
        public string vi;
        public string en;
        public string zh;
    }

    public class AlertItem
    {
        public long id;
        public string time;
        public string level;   // info, warn, error, success
        public string type;    // ALARM, ALARM_CLEARED, PAUSED, FINISHED, OFFLINE, ONLINE
        public string title;
        public string message;
    }

    public class TelemetrySnapshot
    {
        public bool modbusOnline;
        public bool wirelessOnline;
        public string timestamp;
        public int mode;
        public string modeName;
        public int state;
        public string stateName;
        public int power;
        public int freq;
        public int duty;
        public int feedOverride;
        public double speed;
        public double procTime;
        public double progress;
        public double x;
        public double y;
        public double z;
        public double f;
        public double setCutHeight;
        public double actualCutHeight;
        public int planCount;
        public int finishCount;
        public string currentFile;
        public bool hasAlarm;
        public bool isStoppedBreakPoint;
        public List<AlarmEntry> alarms = new List<AlarmEntry>();
    }

    static class NativeWin
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        public static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        public const uint WM_SETTEXT = 0x000C;
        public const uint EM_SETSEL = 0x00B1;
        public const uint MOUSEEVENTF_MOVE = 0x0001;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        public const uint MOUSEEVENTF_WHEEL = 0x0800;
        public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const int SW_RESTORE = 9;
    }

    class Program
    {
        public const string SERVER_VERSION = "1.10.1";

        // Real-time AheadLog watcher flag: distinguishes true Pause vs Stopped/Editable BreakPoint (both report Modbus state=5!)
        static volatile bool _isStoppedEditable = true;
        static DateTime _last2DCutCheckUtc = DateTime.MinValue;
        static volatile bool _cached2DCutRunning = false;

        // ==================== REAL VERIFIED STEP TRACKER (Backed by actual 2DCutAhead2.0 proof!) ====================
        public class VerifiedStep
        {
            public string key;
            public string label;
            public string status;  // idle, running, ok, fail
            public string detail;
            public string time;
        }

        static readonly object StepsLock = new object();
        static readonly List<VerifiedStep> VerifiedSteps = new List<VerifiedStep>
        {
            new VerifiedStep { key = "origin",  label = "1. Về gốc máy (Return Origin)",  status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "calib",   label = "2. Cân chỉnh đầu cắt (CAP Calib)", status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "drawing", label = "3. Tạo / Nạp bản vẽ cắt",          status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "sort",    label = "4. Sắp xếp cắt lỗ nhỏ trước",      status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "zeroref", label = "5. Chọn gốc Zero Ref",             status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "scale",   label = "6. Scale / Xoay bản vẽ",           status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "steel",   label = "7. Nạp thông số cắt thép",         status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "edge",    label = "8. Tìm cạnh (Edge Detection)",     status = "idle", detail = "Chưa thực hiện", time = "" },
            new VerifiedStep { key = "cut",     label = "9. Chạy cắt (Start / Hoàn tất)",   status = "idle", detail = "Chưa thực hiện", time = "" }
        };
        static string _lastVerifiedBanner = "";
        static string _lastVerifiedLevel = "info";
        static DateTime _lastVerifiedUtc = DateTime.MinValue;

        public static void ReportVerifiedStep(string key, string status, string detail)
        {
            string nowStr = DateTime.Now.ToString("HH:mm:ss");
            lock (StepsLock)
            {
                for (int i = 0; i < VerifiedSteps.Count; i++)
                {
                    if (VerifiedSteps[i].key == key)
                    {
                        VerifiedSteps[i].status = status;
                        VerifiedSteps[i].detail = detail;
                        VerifiedSteps[i].time = nowStr;
                        break;
                    }
                }
                if (status == "ok" || status == "fail" || (key == "cut" && status == "running"))
                {
                    _lastVerifiedBanner = detail;
                    _lastVerifiedLevel = (status == "fail") ? "fail" : "ok";
                    _lastVerifiedUtc = DateTime.UtcNow;
                }
            }
            LogServer("STEP-VERIFY", "[" + key + "][" + status.ToUpper() + "] " + detail);
        }

        static void ResetDrawingStepsForNewFile(string newFile)
        {
            string[] drawingKeys = new string[] { "drawing", "sort", "zeroref", "scale", "edge", "cut" };
            lock (StepsLock)
            {
                for (int i = 0; i < VerifiedSteps.Count; i++)
                {
                    if (Array.IndexOf(drawingKeys, VerifiedSteps[i].key) >= 0)
                    {
                        VerifiedSteps[i].status = "idle";
                        VerifiedSteps[i].detail = (VerifiedSteps[i].key == "drawing" && !string.IsNullOrEmpty(newFile))
                            ? ("Đã chuyển sang file: " + newFile)
                            : "Chưa thực hiện";
                        VerifiedSteps[i].time = (VerifiedSteps[i].key == "drawing" && !string.IsNullOrEmpty(newFile))
                            ? DateTime.Now.ToString("HH:mm:ss")
                            : "";
                    }
                }
                _lastVerifiedBanner = "";
                _lastVerifiedLevel = "info";
            }
            LogServer("FILE-CHANGE", "Detected new drawing on 2DCutAhead: " + newFile + " -> reset drawing-dependent checklist steps");
        }

        public static void ResetVerifiedSteps()
        {
            lock (StepsLock)
            {
                for (int i = 0; i < VerifiedSteps.Count; i++)
                {
                    VerifiedSteps[i].status = "idle";
                    VerifiedSteps[i].detail = "Chưa thực hiện";
                    VerifiedSteps[i].time = "";
                }
                _lastVerifiedBanner = "";
                _lastVerifiedLevel = "info";
            }
        }

        static List<Dictionary<string, object>> GetVerifiedStepsCopy()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            lock (StepsLock)
            {
                for (int i = 0; i < VerifiedSteps.Count; i++)
                {
                    VerifiedStep s = VerifiedSteps[i];
                    list.Add(new Dictionary<string, object>
                    {
                        { "key", s.key },
                        { "label", s.label },
                        { "status", s.status },
                        { "detail", s.detail },
                        { "time", s.time }
                    });
                }
            }
            return list;
        }

        static Dictionary<string, object> GetLastVerifiedReport()
        {
            lock (StepsLock)
            {
                string msg = _lastVerifiedBanner;
                if (!string.IsNullOrEmpty(msg) && (DateTime.UtcNow - _lastVerifiedUtc).TotalSeconds > 12) msg = "";
                return new Dictionary<string, object>
                {
                    { "message", msg },
                    { "level", _lastVerifiedLevel }
                };
            }
        }

        static string BaseDir;
        static string WwwDir;
        static string ConfigPath;
        static AppConfig Config = new AppConfig();
        static readonly object ConfigLock = new object();

        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };

        // Auth tokens
        static readonly HashSet<string> ValidTokens = new HashSet<string>();
        static readonly object TokenLock = new object();

        // Telemetry
        static TelemetrySnapshot LatestTelemetry = new TelemetrySnapshot();
        static readonly object TelemetryLock = new object();
        static ushort _modbusTxId = 1;

        // Alarm dictionary
        static readonly Dictionary<int, AlarmEntry> AlarmDict = new Dictionary<int, AlarmEntry>();

        static readonly object LogFileLock = new object();
        static string _logsDir = "";
        static string _lastLogPruneDay = "";

        public static void LogServer(string tag, string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "][" + tag + "] " + message;
            Console.WriteLine(line);
            try
            {
                if (string.IsNullOrEmpty(_logsDir))
                {
                    string b = !string.IsNullOrEmpty(BaseDir) ? BaseDir : AppDomain.CurrentDomain.BaseDirectory;
                    _logsDir = Path.Combine(b, "logs");
                }
                lock (LogFileLock)
                {
                    if (!Directory.Exists(_logsDir)) Directory.CreateDirectory(_logsDir);
                    string day = DateTime.Now.ToString("yyyyMMdd");
                    string file = Path.Combine(_logsDir, "server_" + day + ".log");
                    File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);

                    if (_lastLogPruneDay != day)
                    {
                        _lastLogPruneDay = day;
                        DateTime cutoff = DateTime.Now.Date.AddDays(-14);
                        foreach (string old in Directory.GetFiles(_logsDir, "server_*.log"))
                        {
                            try
                            {
                                if (File.GetLastWriteTime(old) < cutoff) File.Delete(old);
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
        }

        // Alerts ring buffer
        static readonly List<AlertItem> Alerts = new List<AlertItem>();
        static readonly object AlertLock = new object();
        static long _nextAlertId = 1;
        static readonly HashSet<int> _prevActiveAlarms = new HashSet<int>();
        static readonly Dictionary<int, DateTime> _lastAlarmAlertUtc = new Dictionary<int, DateTime>();
        static readonly Dictionary<int, int> _lastAlarmRepeatCount = new Dictionary<int, int>();
        static readonly Dictionary<int, AlertItem> _lastAlarmItem = new Dictionary<int, AlertItem>();
        static DateTime _lastPausedAlertUtc = DateTime.MinValue;
        static DateTime _lastClearedAlertUtc = DateTime.MinValue;
        static string _lastObservedFile = "";
        static int _prevState = -1;
        static int _prevMode = -1;
        static int _prevFinishCount = -1;
        static bool _prevModbusOnline = true;
        static int _modbusFailStreak = 0;

        // WirelessApp 32-key bitmask + safety watchdog
        static readonly bool[] KeyState = new bool[32];
        static readonly object KeyLock = new object();
        static readonly HashSet<int> HoldKeyIndices = new HashSet<int> { 9, 10, 21, 22, 24, 26, 29, 30 };
        static DateTime _lastHoldPingUtc = DateTime.MinValue;
        static DateTime _lastFnPressUtc = DateTime.MinValue;
        static DateTime _lastClientActivityUtc = DateTime.UtcNow;
        static bool _wirelessOnline = false;

        // JPEG encoder cache
        static ImageCodecInfo _jpegCodec;

        static bool IsRunningAsAdmin()
        {
            try
            {
                WindowsIdentity id = WindowsIdentity.GetCurrent();
                WindowsPrincipal p = new WindowsPrincipal(id);
                return p.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static void Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 32;
            try { NativeWin.SetProcessDPIAware(); } catch { }

            BaseDir = AppDomain.CurrentDomain.BaseDirectory;
            ConfigPath = Path.Combine(BaseDir, "config.json");
            WwwDir = Path.GetFullPath(Path.Combine(BaseDir, "..", "www"));
            if (!Directory.Exists(WwwDir))
            {
                string alt = Path.Combine(BaseDir, "www");
                if (Directory.Exists(alt)) WwwDir = alt;
            }

            _jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

            LoadConfig();
            LoadAlarmDictionary();
            EnsureUploadDir();

            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("============================================================");
            Console.WriteLine("  2DCutAhead2.0 Remote Bridge Server v" + SERVER_VERSION);
            Console.WriteLine("  Admin mode : " + (IsRunningAsAdmin() ? "YES (Full Screen/Mouse OK)" : "NO (Run as Admin for mouse click into 2DCutAhead)"));
            Console.WriteLine("  Upload dir : " + Config.uploadDir);
            Console.WriteLine("  WWW folder : " + WwwDir);
            Console.WriteLine("  Modbus TCP : " + Config.modbusHost + ":" + Config.modbusPort);
            Console.WriteLine("  WirelessApp: " + Config.wirelessUrl + " (DogID=" + Config.dogId + ")");
            Console.WriteLine("============================================================");

            LogServer("BOOT", "2DCutAhead2.0 Remote Bridge Server v" + SERVER_VERSION + " started (Admin=" + IsRunningAsAdmin() + ")");

            // Start background workers
            Thread tModbus = new Thread(ModbusPollLoop) { IsBackground = true };
            tModbus.Start();

            Thread tLogWatch = new Thread(AheadLogWatcherLoop) { IsBackground = true };
            tLogWatch.Start();

            Thread tWatchdog = new Thread(KeyWatchdogLoop) { IsBackground = true };
            tWatchdog.Start();

            Thread tHeartbeat = new Thread(WirelessHeartbeatLoop) { IsBackground = true };
            tHeartbeat.Start();

            Thread tTipsWatch = new Thread(BreakpointTipsWatcherLoop) { IsBackground = true };
            tTipsWatch.Start();

            // Auto-launch 2DCutAhead2.0 on Windows boot if enabled & not already running
            if (Config.autoLaunch2DCut)
            {
                Thread tAutoLaunch = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        int waitSec = Math.Max(2, Math.Min(60, Config.autoLaunchDelaySec));
                        Console.WriteLine("[BOOT] Auto-launch 2DCutAhead2.0 enabled (check after " + waitSec + "s)...");
                        Thread.Sleep(waitSec * 1000);
                        if (Process.GetProcessesByName("2DCutAhead2.0").Length == 0)
                        {
                            Dictionary<string, object> lr = Launch2DCutAhead(false);
                            Console.WriteLine("[BOOT] " + GetStr(lr, "message", GetStr(lr, "error", "Done")));
                        }
                        else
                        {
                            Console.WriteLine("[BOOT] 2DCutAhead2.0 is already running.");
                        }
                    }
                    catch (Exception ex) { LogServer("BOOT", "Auto-launch error: " + ex.Message); }
                }));
                tAutoLaunch.IsBackground = true;
                tAutoLaunch.Start();
            }

            // Start HTTP listener
            HttpListener listener = new HttpListener();
            string prefix = "http://+:" + Config.port + "/";
            try
            {
                listener.Prefixes.Add(prefix);
                listener.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARN] Cannot bind " + prefix + " (" + ex.Message + "). Trying localhost...");
                listener = new HttpListener();
                listener.Prefixes.Add("http://127.0.0.1:" + Config.port + "/");
                listener.Prefixes.Add("http://localhost:" + Config.port + "/");
                listener.Start();
            }

            Console.WriteLine("Server listening on port " + Config.port + ":");
            foreach (string ip in GetLocalIPs())
            {
                Console.WriteLine("  -> http://" + ip + ":" + Config.port + "/");
            }
            Console.WriteLine("Press Ctrl+C to stop.");

            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                ReleaseAllKeys("Server shutdown");
                Environment.Exit(0);
            };

            while (listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = listener.GetContext();
                    ThreadPool.QueueUserWorkItem(delegate { HandleRequest(ctx); });
                }
                catch (Exception ex)
                {
                    LogServer("HTTP", "Listener error: " + ex.Message);
                }
            }
        }

        static void LoadConfig()
        {
            lock (ConfigLock)
            {
                if (File.Exists(ConfigPath))
                {
                    try
                    {
                        string text = File.ReadAllText(ConfigPath, Encoding.UTF8);
                        AppConfig loaded = Json.Deserialize<AppConfig>(text);
                        if (loaded != null) Config = loaded;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[WARN] Load config.json failed: " + ex.Message);
                    }
                }
                else
                {
                    SaveConfig();
                }
            }
        }

        static void SaveConfig()
        {
            lock (ConfigLock)
            {
                try
                {
                    string json = FormatJson(Json.Serialize(Config));
                    File.WriteAllText(ConfigPath, json, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARN] Save config.json failed: " + ex.Message);
                }
            }
        }

        static void EnsureUploadDir()
        {
            try
            {
                if (!string.IsNullOrEmpty(Config.uploadDir) && !Directory.Exists(Config.uploadDir))
                    Directory.CreateDirectory(Config.uploadDir);
            }
            catch { }
        }

        static void LoadAlarmDictionary()
        {
            // Curated Vietnamese descriptions for common CNC laser alarms
            Dictionary<int, string> viMap = new Dictionary<int, string>
            {
                { 1, "Lỗi servo trục Y" },
                { 2, "Lỗi servo trục X" },
                { 3, "Lỗi servo trục Y1" },
                { 4, "Lỗi servo trục Z" },
                { 6, "Đầu cắt chạm phôi!" },
                { 40, "Trục Z vượt giới hạn mềm dưới" },
                { 53, "Chưa ở chế độ trục (Joint) để về gốc — bấm Xóa lỗi rồi chạy lại Return Origin" },
                { 60, "Sai số vị trí trục Z quá lớn" },
                { 141, "Điện dung cảm biến bất thường / tuột dây TRA" },
                { 934, "Kính bảo vệ dưới chưa đúng vị trí" },
                { 962, "Điện dung thay đổi >2000 khi thổi khí — kiểm tra vòng sứ bép cắt" },
                { 1072, "Lỗi theo dõi chiều cao vượt ngưỡng khi đang cắt" },
                { 1111, "Sau khi thay bép, điện dung tăng >1000 — cần kiểm tra & cân chỉnh" },
                { 1117, "Đã tắt tia Laser khẩn cấp do có báo động" },
                { 9011, "Lỗi chuyển chế độ Auto→Thủ công tạm thời (EMC_AXIS_ABORT/JOG) — bấm Dừng / Xóa lỗi 1 lần là hết, không ảnh hưởng phần cứng" },
                { 9036, "Trục Y chạm giới hạn cứng trên (Max)" },
                { 9044, "Trục Y chạm công tắc giới hạn cứng" },
                { 9045, "Trục Y chạm giới hạn cứng dưới (Min)" },
                { 10101, "Trục Z quá giới hạn mềm" },
                { 20021, "Các trục chưa về gốc máy (Home) — hãy về gốc trước" },
                { 20037, "Chênh lệch điện dung cảm biến quá lớn — cần cân chỉnh (Calibrate)" },
                { 20038, "Điện dung cảm biến tự thân quá lớn — cần cân chỉnh (Calibrate)" }
            };

            try
            {
                if (File.Exists(Config.linuxWarningPath))
                {
                    XmlDocument doc = new XmlDocument();
                    doc.Load(Config.linuxWarningPath);
                    XmlNodeList nodes = doc.SelectNodes("//AlarmID");
                    if (nodes != null)
                    {
                        foreach (XmlNode n in nodes)
                        {
                            XmlNode idNode = n.SelectSingleNode("ID");
                            if (idNode == null) continue;
                            int id;
                            if (!int.TryParse(idNode.InnerText.Trim(), out id)) continue;
                            XmlNode enNode = n.SelectSingleNode("en-US");
                            XmlNode zhNode = n.SelectSingleNode("zh-CN");
                            AlarmEntry entry = new AlarmEntry
                            {
                                id = id,
                                en = enNode != null ? enNode.InnerText.Trim() : "",
                                zh = zhNode != null ? zhNode.InnerText.Trim() : "",
                                vi = viMap.ContainsKey(id) ? viMap[id] : ""
                            };
                            AlarmDict[id] = entry;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARN] Load LinuxWarning.xml failed: " + ex.Message);
            }

            foreach (KeyValuePair<int, string> kv in viMap)
            {
                if (!AlarmDict.ContainsKey(kv.Key))
                {
                    AlarmDict[kv.Key] = new AlarmEntry { id = kv.Key, vi = kv.Value, en = kv.Value, zh = "" };
                }
            }
        }

        static AlarmEntry ResolveAlarm(int id)
        {
            AlarmEntry e;
            if (AlarmDict.TryGetValue(id, out e))
            {
                return new AlarmEntry
                {
                    id = e.id,
                    vi = !string.IsNullOrEmpty(e.vi) ? e.vi : (!string.IsNullOrEmpty(e.en) ? e.en : ("Mã lỗi #" + id)),
                    en = e.en,
                    zh = e.zh
                };
            }
            return new AlarmEntry { id = id, vi = "Mã lỗi #" + id, en = "Alarm #" + id, zh = "" };
        }

        static string GetModeName(int mode)
        {
            switch (mode)
            {
                case 2: return "Tự động (Auto)";
                case 3: return "Thủ công (Manual)";
                case 5: return "Về gốc (Home)";
                case 6: return "Lỗi (Error)";
                case 7: return "Điểm dừng (BreakPoint)";
                case 8: return "Lùi (LookBack)";
                case 9: return "Tiến (Forward)";
                default: return "Mode " + mode;
            }
        }

        static string GetStateName(int state)
        {
            switch (state)
            {
                case 2: return "Đang chạy";
                case 3: return "Dừng khẩn cấp";
                case 4: return "Sẵn sàng";
                case 5: return "Tạm dừng";
                case 6: return "Đang báo lỗi";
                default: return "State " + state;
            }
        }

        // ==================== MODBUS TCP POLLING (READ-ONLY) ====================
        static ushort[] ReadInputRegisters(NetworkStream stream, ushort startAddr, ushort count)
        {
            ushort tx = _modbusTxId++;
            byte[] req = new byte[12];
            req[0] = (byte)(tx >> 8);
            req[1] = (byte)(tx & 0xFF);
            req[2] = 0; req[3] = 0; // Protocol ID 0
            req[4] = 0; req[5] = 6; // Length 6
            req[6] = 1;             // Unit ID 1
            req[7] = 4;             // Function 04: Read Input Registers
            req[8] = (byte)(startAddr >> 8);
            req[9] = (byte)(startAddr & 0xFF);
            req[10] = (byte)(count >> 8);
            req[11] = (byte)(count & 0xFF);

            stream.Write(req, 0, 12);

            byte[] header = ReadExact(stream, 9);
            if (header == null) return null;
            int byteCount = header[8];
            byte[] payload = ReadExact(stream, byteCount);
            if (payload == null || payload.Length < count * 2) return null;

            ushort[] result = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = (ushort)((payload[i * 2] << 8) | payload[i * 2 + 1]);
            }
            return result;
        }

        static byte[] ReadExact(NetworkStream stream, int len)
        {
            byte[] buf = new byte[len];
            int got = 0;
            while (got < len)
            {
                int n = stream.Read(buf, got, len - got);
                if (n <= 0) return null;
                got += n;
            }
            return buf;
        }

        static double DecodeModbusFloatDCBA(ushort u0, ushort u1)
        {
            // Verified against 2DCutAhead2.0 ModbusDataTypeConvertOp.UshortArrayToFloat (DCBA byte order)
            byte[] b = new byte[4];
            b[0] = (byte)(u0 >> 8);
            b[1] = (byte)(u0 & 0xFF);
            b[2] = (byte)(u1 >> 8);
            b[3] = (byte)(u1 & 0xFF);
            float f = BitConverter.ToSingle(b, 0);
            if (float.IsNaN(f) || float.IsInfinity(f)) return 0.0;
            return Math.Round((double)f, 3);
        }

        static void ModbusPollLoop()
        {
            TcpClient tcp = null;
            NetworkStream stream = null;
            int slowTick = 0;
            int cachedPlan = 0, cachedFinish = 0;
            string cachedFile = "";

            while (true)
            {
                try
                {
                    if (tcp == null || !tcp.Connected)
                    {
                        if (tcp != null) { try { tcp.Close(); } catch { } }
                        tcp = new TcpClient();
                        IAsyncResult ar = tcp.BeginConnect(Config.modbusHost, Config.modbusPort, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(1000, false) || !tcp.Connected)
                        {
                            try { tcp.Close(); } catch { }
                            tcp = null;
                            HandleModbusOffline();
                            Thread.Sleep(1000);
                            continue;
                        }
                        tcp.EndConnect(ar);
                        tcp.ReceiveTimeout = 1500;
                        tcp.SendTimeout = 1500;
                        stream = tcp.GetStream();
                    }

                    ushort[] ir = ReadInputRegisters(stream, 0, 26);
                    ushort[] alm = ReadInputRegisters(stream, 600, 16);
                    if (ir == null || alm == null) throw new IOException("Read failed");

                    slowTick++;
                    if (slowTick >= 10 || cachedFinish == 0)
                    {
                        slowTick = 0;
                        ushort[] stat = ReadInputRegisters(stream, 300, 4);
                        if (stat != null)
                        {
                            cachedPlan = stat[0];
                            cachedFinish = stat[1];
                        }
                        ushort[] nc = ReadInputRegisters(stream, 800, 48);
                        if (nc != null)
                        {
                            List<byte> bytes = new List<byte>();
                            for (int i = 0; i < nc.Length; i++)
                            {
                                ushort u = nc[i];
                                if (u == 0) break;
                                bytes.Add((byte)(u & 0xFF));
                                byte hi = (byte)(u >> 8);
                                if (hi != 0) bytes.Add(hi);
                            }
                            string rawFile = bytes.Count > 0 ? Encoding.UTF8.GetString(bytes.ToArray()).Trim('\0', ' ') : "";
                            cachedFile = SanitizeCurrentFileName(rawFile);
                        }
                    }

                    bool stoppedBp = (ir[1] == 5) && (ir[0] == 7 || _isStoppedEditable);
                    string resolvedStateName = stoppedBp ? "Sẵn sàng" : GetStateName(ir[1]);

                    TelemetrySnapshot snap = new TelemetrySnapshot
                    {
                        modbusOnline = true,
                        wirelessOnline = _wirelessOnline,
                        timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        mode = ir[0],
                        modeName = GetModeName(ir[0]),
                        state = ir[1],
                        stateName = resolvedStateName,
                        isStoppedBreakPoint = stoppedBp,
                        power = ir[2],
                        freq = ir[3],
                        duty = ir[4],
                        feedOverride = ir[5],
                        speed = DecodeModbusFloatDCBA(ir[6], ir[7]),
                        procTime = DecodeModbusFloatDCBA(ir[8], ir[9]),
                        progress = DecodeModbusFloatDCBA(ir[10], ir[11]),
                        x = DecodeModbusFloatDCBA(ir[12], ir[13]),
                        y = DecodeModbusFloatDCBA(ir[14], ir[15]),
                        z = DecodeModbusFloatDCBA(ir[16], ir[17]),
                        f = DecodeModbusFloatDCBA(ir[18], ir[19]),
                        setCutHeight = DecodeModbusFloatDCBA(ir[20], ir[21]),
                        actualCutHeight = DecodeModbusFloatDCBA(ir[22], ir[23]),
                        planCount = cachedPlan,
                        finishCount = cachedFinish,
                        currentFile = cachedFile,
                        hasAlarm = alm[0] != 0
                    };

                    for (int i = 1; i < alm.Length; i++)
                    {
                        if (alm[i] > 0)
                        {
                            int aid = alm[i];
                            if (!snap.alarms.Any(a => a.id == aid))
                                snap.alarms.Add(ResolveAlarm(aid));
                        }
                    }
                    if (snap.alarms.Count > 0) snap.hasAlarm = true;

                    lock (TelemetryLock) { LatestTelemetry = snap; }

                    _modbusFailStreak = 0;
                    EvaluateAlerts(snap);
                    Thread.Sleep(90);
                }
                catch
                {
                    if (tcp != null) { try { tcp.Close(); } catch { } tcp = null; stream = null; }
                    HandleModbusOffline();
                    Thread.Sleep(1000);
                }
            }
        }

        static void HandleModbusOffline()
        {
            _modbusFailStreak++;
            lock (TelemetryLock)
            {
                LatestTelemetry.modbusOnline = false;
                LatestTelemetry.wirelessOnline = _wirelessOnline;
                LatestTelemetry.timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                LatestTelemetry.stateName = "Mất kết nối 2DCutAhead";
            }
            if (_prevModbusOnline && _modbusFailStreak >= 5)
            {
                _prevModbusOnline = false;
                AddAlert("warn", "OFFLINE", "Mất kết nối 2DCutAhead2.0", "Không đọc được Modbus TCP cổng " + Config.modbusPort + ". Kiểm tra xem phần mềm 2DCutAhead2.0 có đang mở không.");
            }
        }

        static readonly Regex ValidExtRx = new Regex(@"^(.*?\.(?:txt|dxf|nsp|nc|g|ngc|tap|cut))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static string _recentXmlCache = "";
        static DateTime _recentXmlLastReadUtc = DateTime.MinValue;

        static string SanitizeCurrentFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            // Strip any trailing garbage bytes / non-printable chars left over in Modbus registers 800..847
            string s = raw.Trim();
            int nulIdx = s.IndexOf('\0');
            if (nulIdx >= 0) s = s.Substring(0, nulIdx);
            s = Regex.Replace(s, @"[\x00-\x1F\x7F]+", "").Trim();
            if (string.IsNullOrEmpty(s)) return "";

            // Fix Modbus buffer overlap bugs (e.g., "1583.TXT.TXT", "1582.TXTXT")
            Match m = ValidExtRx.Match(s);
            if (m.Success)
            {
                s = m.Groups[1].Value.Trim();
            }

            // Cross-check against 2DCutAhead2.0 RecentOpenedFilePath.xml (cached 3s) for exact filename
            try
            {
                string xmlPath = @"C:\RaytoolSoftware\2DCutAhead2.0\MachineConfigParamters\RecentOpenedFilePath.xml";
                if (File.Exists(xmlPath) && (DateTime.UtcNow - _recentXmlLastReadUtc).TotalSeconds > 3)
                {
                    _recentXmlLastReadUtc = DateTime.UtcNow;
                    _recentXmlCache = File.ReadAllText(xmlPath, Encoding.UTF8);
                }
                if (!string.IsNullOrEmpty(_recentXmlCache))
                {
                    string stem = Path.GetFileNameWithoutExtension(s);
                    MatchCollection mc = Regex.Matches(_recentXmlCache, @"<string>([^<]+)</string>");
                    foreach (Match rm in mc)
                    {
                        string bn = Path.GetFileName(rm.Groups[1].Value.Trim());
                        if (string.Equals(bn, s, StringComparison.OrdinalIgnoreCase)) return bn;
                    }
                    if (!string.IsNullOrEmpty(stem))
                    {
                        foreach (Match rm in mc)
                        {
                            string bn = Path.GetFileName(rm.Groups[1].Value.Trim());
                            if (string.Equals(Path.GetFileNameWithoutExtension(bn), stem, StringComparison.OrdinalIgnoreCase))
                                return bn;
                        }
                    }
                }
            }
            catch { }
            return s;
        }

        static void EvaluateAlerts(TelemetrySnapshot snap)
        {
            if (!_prevModbusOnline)
            {
                _prevModbusOnline = true;
                AddAlert("info", "ONLINE", "Đã kết nối lại 2DCutAhead2.0", "Hệ thống CNC đã trực tuyến trở lại.");
            }

            // Track active drawing change on PC -> reset drawing-dependent verified steps so checklist stays truthful
            if (!string.IsNullOrEmpty(snap.currentFile))
            {
                if (!string.IsNullOrEmpty(_lastObservedFile) && !string.Equals(_lastObservedFile, snap.currentFile, StringComparison.OrdinalIgnoreCase))
                {
                    ResetDrawingStepsForNewFile(snap.currentFile);
                }
                _lastObservedFile = snap.currentFile;
            }

            // 1. Check new Alarms (coalesce repeated identical alarm IDs within 15s, e.g. #6 touch-plate flapping)
            HashSet<int> currentAlarmIds = new HashSet<int>();
            DateTime nowUtc = DateTime.UtcNow;
            foreach (AlarmEntry a in snap.alarms)
            {
                currentAlarmIds.Add(a.id);
                if (!_prevActiveAlarms.Contains(a.id))
                {
                    string desc = a.vi;
                    if (!string.IsNullOrEmpty(a.en) && a.en != a.vi) desc += " (" + a.en + ")";
                    string fullMsg = desc + "\nFile: " + snap.currentFile + " | X=" + snap.x + ", Y=" + snap.y;

                    DateTime prevUtc;
                    AlertItem prevItem;
                    if (_lastAlarmAlertUtc.TryGetValue(a.id, out prevUtc) &&
                        _lastAlarmItem.TryGetValue(a.id, out prevItem) &&
                        (nowUtc - prevUtc).TotalSeconds < 15.0)
                    {
                        int cnt = 2;
                        int oldCnt;
                        if (_lastAlarmRepeatCount.TryGetValue(a.id, out oldCnt)) cnt = oldCnt + 1;
                        _lastAlarmRepeatCount[a.id] = cnt;
                        _lastAlarmAlertUtc[a.id] = nowUtc;
                        lock (AlertLock)
                        {
                            prevItem.time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                            prevItem.title = "BÁO ĐỘNG MÁY CNC [#" + a.id + "] (×" + cnt + ")";
                            prevItem.message = fullMsg;
                        }
                        LogServer("ALARM-REPEAT", "#" + a.id + " x" + cnt + " | " + desc + " | File=" + snap.currentFile + " X=" + snap.x + " Y=" + snap.y);
                    }
                    else
                    {
                        AlertItem created = AddAlert("error", "ALARM", "BÁO ĐỘNG MÁY CNC [#" + a.id + "]", fullMsg);
                        _lastAlarmAlertUtc[a.id] = nowUtc;
                        _lastAlarmRepeatCount[a.id] = 1;
                        _lastAlarmItem[a.id] = created;
                    }
                }
            }
            if (_prevActiveAlarms.Count > 0 && currentAlarmIds.Count == 0)
            {
                if ((nowUtc - _lastClearedAlertUtc).TotalSeconds >= 15.0)
                {
                    _lastClearedAlertUtc = nowUtc;
                    AddAlert("success", "ALARM_CLEARED", "Đã xóa hết cảnh báo", "Máy CNC không còn lỗi.");
                }
                else
                {
                    LogServer("ALARM-CLEARED", "Suppressed rapid duplicate ALARM_CLEARED (<15s)");
                }
            }
            _prevActiveAlarms.Clear();
            foreach (int id in currentAlarmIds) _prevActiveAlarms.Add(id);

            // 2. Check Running (Auto cutting) -> Pause (debounce 5s and ignore Forward/Back/BreakPoint!)
            if (_prevState == 2 && _prevMode == 2 && snap.state == 5 && !snap.isStoppedBreakPoint && snap.mode != 8 && snap.mode != 9)
            {
                if ((nowUtc - _lastPausedAlertUtc).TotalSeconds >= 5.0)
                {
                    _lastPausedAlertUtc = nowUtc;
                    AddAlert("warn", "PAUSED", "Máy CNC đã TẠM DỪNG (Pause)", "File: " + snap.currentFile + " | Tiến độ: " + snap.progress + "% | Thời gian: " + Math.Round(snap.procTime, 1) + "s");
                }
                else
                {
                    LogServer("PAUSE-SKIP", "Debounced rapid PAUSED (<5s) File=" + snap.currentFile + " Progress=" + snap.progress + "%");
                }
            }
            else if (_prevState == 2 && snap.state == 3)
            {
                AddAlert("error", "EMERGENCY", "DỪNG KHẨN CẤP (Emergency Stop)", "Nút dừng khẩn cấp đã được kích hoạt!");
            }
            _prevState = snap.state;
            _prevMode = snap.mode;

            // 3. Check Job Finished (FinishCount incremented)
            if (_prevFinishCount >= 0 && snap.finishCount > _prevFinishCount)
            {
                AddAlert("success", "FINISHED", "Đã cắt xong 1 lượt!", "File: " + snap.currentFile + " | Tổng hoàn thành: " + snap.finishCount + " | Thời gian: " + Math.Round(snap.procTime, 1) + "s");
            }
            _prevFinishCount = snap.finishCount;
        }

        static AlertItem AddAlert(string level, string type, string title, string message)
        {
            AlertItem item;
            lock (AlertLock)
            {
                item = new AlertItem
                {
                    id = _nextAlertId++,
                    time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    level = level,
                    type = type,
                    title = title,
                    message = message
                };
                Alerts.Add(item);
                if (Alerts.Count > 200) Alerts.RemoveAt(0);
            }
            LogServer("ALERT-" + level.ToUpper(), title + " - " + message.Replace("\n", " | "));

            if (Config.telegramEnabled && !string.IsNullOrWhiteSpace(Config.telegramBotToken) && !string.IsNullOrWhiteSpace(Config.telegramChatId))
            {
                string icon = level == "error" ? "🚨" : (level == "warn" ? "⚠️" : (level == "success" ? "✅" : "ℹ️"));
                string text = icon + " *" + title + "*\n" + message + "\n🕒 " + item.time;
                ThreadPool.QueueUserWorkItem(delegate { SendTelegramMessage(Config.telegramBotToken, Config.telegramChatId, text); });
            }
            return item;
        }

        static string SendTelegramMessage(string token, string chatId, string text)
        {
            try
            {
                string url = "https://api.telegram.org/bot" + token.Trim() + "/sendMessage";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = 8000;
                Dictionary<string, object> payload = new Dictionary<string, object>();
                payload["chat_id"] = chatId.Trim();
                payload["text"] = text;
                payload["parse_mode"] = "Markdown";
                byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(payload));
                using (Stream s = req.GetRequestStream()) { s.Write(data, 0, data.Length); }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    return "OK: " + sr.ReadToEnd();
                }
            }
            catch (WebException wex)
            {
                string body = "";
                try
                {
                    if (wex.Response != null)
                        using (StreamReader sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                            body = sr.ReadToEnd();
                }
                catch { }
                return "ERR: " + wex.Message + " " + body;
            }
            catch (Exception ex)
            {
                return "ERR: " + ex.Message;
            }
        }

        // ==================== WIRELESS APP (PORT 7788) ====================
        static string BuildKeyStateString()
        {
            char[] c = new char[32];
            for (int i = 0; i < 32; i++) c[i] = KeyState[i] ? '1' : '0';
            return new string(c);
        }

        static bool PostWirelessJson(string path, Dictionary<string, string> body)
        {
            try
            {
                string url = Config.wirelessUrl.TrimEnd('/') + path;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = 1500;
                byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(body));
                using (Stream s = req.GetRequestStream()) { s.Write(data, 0, data.Length); }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    _wirelessOnline = ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300);
                    return _wirelessOnline;
                }
            }
            catch
            {
                _wirelessOnline = false;
                return false;
            }
        }

        static bool SendCurrentKeysToWireless()
        {
            string bits;
            lock (KeyLock) { bits = BuildKeyStateString(); }
            Dictionary<string, string> payload = new Dictionary<string, string>();
            payload["DogID"] = Config.dogId;
            payload["KeysState"] = bits;
            return PostWirelessJson("/PersonInfoQuery/WirelessAppKeysState", payload);
        }

        static void ReleaseAllKeys(string reason)
        {
            bool anyChanged = false;
            lock (KeyLock)
            {
                for (int i = 0; i < 32; i++)
                {
                    if (KeyState[i]) { KeyState[i] = false; anyChanged = true; }
                }
            }
            if (anyChanged)
            {
                LogServer("SAFETY", "Released all keys (" + reason + ")");
                SendCurrentKeysToWireless();
            }
        }

        static void KeyWatchdogLoop()
        {
            while (true)
            {
                Thread.Sleep(60);
                UiBot.CheckHoldWatchdog();
                bool anyHoldActive = false;
                lock (KeyLock)
                {
                    foreach (int idx in HoldKeyIndices)
                    {
                        if (KeyState[idx]) { anyHoldActive = true; break; }
                    }
                    if (anyHoldActive && (DateTime.UtcNow - _lastHoldPingUtc).TotalMilliseconds > 750)
                    {
                        foreach (int idx in HoldKeyIndices) KeyState[idx] = false;
                        LogServer("WATCHDOG", "Hold keepalive timeout (>750ms) -> auto released Jog keys!");
                        SendCurrentKeysToWireless();
                    }
                    if (KeyState[19] && (DateTime.UtcNow - _lastFnPressUtc).TotalMilliseconds > 15000)
                    {
                        KeyState[19] = false;
                        LogServer("WATCHDOG", "Fn hold timeout (>15s) -> auto released Fn!");
                        SendCurrentKeysToWireless();
                    }
                }
            }
        }

        static void WirelessHeartbeatLoop()
        {
            while (true)
            {
                try
                {
                    // Send ClientLinkState heartbeat every 1.2s when any client was recently active or hold key active
                    Dictionary<string, string> payload = new Dictionary<string, string>();
                    payload["DogID"] = Config.dogId;
                    payload["StateOk"] = "ok";
                    PostWirelessJson("/PersonInfoQuery/ClientLinkState", payload);
                }
                catch { }
                Thread.Sleep(1200);
            }
        }

        // ==================== ALWAYS-ON BREAKPOINT TIPS AUTO-YES WATCHER ====================
        static void BreakpointTipsWatcherLoop()
        {
            while (true)
            {
                try
                {
                    bool enabled;
                    lock (ConfigLock) { enabled = Config.autoConfirmBreakpointTips; }
                    if (!enabled)
                    {
                        Thread.Sleep(400);
                        continue;
                    }
                    if (UiBot.TryAutoConfirmBreakpointTipsBackground())
                    {
                        Thread.Sleep(350);
                        continue;
                    }
                }
                catch { }
                Thread.Sleep(150);
            }
        }

        // ==================== SCREEN CAPTURE & INPUT ====================
        static IntPtr Find2DCutWindow()
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
                if (procs != null && procs.Length > 0 && procs[0].MainWindowHandle != IntPtr.Zero)
                    return procs[0].MainWindowHandle;
            }
            catch { }
            return IntPtr.Zero;
        }

        static void Bring2DCutToFrontIfMinimized()
        {
            try
            {
                IntPtr h = Find2DCutWindow();
                if (h != IntPtr.Zero)
                {
                    if (NativeWin.IsIconic(h)) NativeWin.ShowWindow(h, NativeWin.SW_RESTORE);
                    NativeWin.SetForegroundWindow(h);
                }
            }
            catch { }
        }

        static Rectangle GetCaptureRect(bool targetWindow)
        {
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            if (targetWindow)
            {
                try
                {
                    IntPtr h = Find2DCutWindow();
                    if (h != IntPtr.Zero && !NativeWin.IsIconic(h))
                    {
                        NativeWin.RECT r;
                        if (NativeWin.GetWindowRect(h, out r))
                        {
                            Rectangle winRect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                            Rectangle clipped = Rectangle.Intersect(winRect, screen);
                            if (clipped.Width >= 200 && clipped.Height >= 150)
                                return clipped;
                        }
                    }
                }
                catch { }
            }
            return screen;
        }

        static byte[] CaptureScreenJpeg(int quality, double scale, bool targetWindow)
        {
            Rectangle rect = GetCaptureRect(targetWindow);
            if (quality < 15) quality = 15;
            if (quality > 90) quality = 90;
            if (scale < 0.25) scale = 0.25;
            if (scale > 1.0) scale = 1.0;

            using (Bitmap bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy);
                }

                Bitmap toEncode = bmp;
                Bitmap resized = null;
                if (scale < 0.99)
                {
                    int nw = Math.Max(160, (int)(rect.Width * scale));
                    int nh = Math.Max(90, (int)(rect.Height * scale));
                    resized = new Bitmap(nw, nh, PixelFormat.Format24bppRgb);
                    using (Graphics g2 = Graphics.FromImage(resized))
                    {
                        g2.InterpolationMode = InterpolationMode.Bilinear;
                        g2.DrawImage(bmp, 0, 0, nw, nh);
                    }
                    toEncode = resized;
                }

                try
                {
                    using (MemoryStream ms = new MemoryStream())
                    {
                        if (_jpegCodec != null)
                        {
                            EncoderParameters ep = new EncoderParameters(1);
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                            toEncode.Save(ms, _jpegCodec, ep);
                        }
                        else
                        {
                            toEncode.Save(ms, ImageFormat.Jpeg);
                        }
                        return ms.ToArray();
                    }
                }
                finally
                {
                    if (resized != null) resized.Dispose();
                }
            }
        }

        static void StreamScreenMjpeg(HttpListenerResponse res, int quality, double scale, int fps, bool targetWindow)
        {
            if (quality < 15) quality = 15;
            if (quality > 90) quality = 90;
            if (scale < 0.3) scale = 0.3;
            if (scale > 1.0) scale = 1.0;
            if (fps < 1) fps = 1;
            if (fps > 60) fps = 60;

            if (targetWindow) Bring2DCutToFrontIfMinimized();

            int frameIntervalMs = Math.Max(15, 1000 / fps);
            string boundary = "mjpegframe";
            res.ContentType = "multipart/x-mixed-replace; boundary=" + boundary;
            res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            res.Headers["Pragma"] = "no-cache";
            res.SendChunked = true;

            EncoderParameters ep = null;
            if (_jpegCodec != null)
            {
                ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            }

            Bitmap capBmp = null;
            Bitmap scaleBmp = null;
            int capW = 0, capH = 0, outW = 0, outH = 0;
            Stopwatch sw = new Stopwatch();

            try
            {
                using (MemoryStream ms = new MemoryStream(128 * 1024))
                {
                    while (true)
                    {
                        sw.Restart();
                        Rectangle rect = GetCaptureRect(targetWindow);
                        if (rect.Width < 50 || rect.Height < 50) rect = Screen.PrimaryScreen.Bounds;

                        if (capBmp == null || capW != rect.Width || capH != rect.Height)
                        {
                            if (capBmp != null) capBmp.Dispose();
                            capW = rect.Width;
                            capH = rect.Height;
                            capBmp = new Bitmap(capW, capH, PixelFormat.Format24bppRgb);
                        }

                        using (Graphics g = Graphics.FromImage(capBmp))
                        {
                            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy);
                        }

                        Bitmap toSave = capBmp;
                        if (scale < 0.99)
                        {
                            int nw = Math.Max(240, (int)(capW * scale));
                            int nh = Math.Max(140, (int)(capH * scale));
                            if (scaleBmp == null || outW != nw || outH != nh)
                            {
                                if (scaleBmp != null) scaleBmp.Dispose();
                                outW = nw; outH = nh;
                                scaleBmp = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
                            }
                            using (Graphics g2 = Graphics.FromImage(scaleBmp))
                            {
                                g2.InterpolationMode = InterpolationMode.Low;
                                g2.CompositingQuality = CompositingQuality.HighSpeed;
                                g2.DrawImage(capBmp, 0, 0, outW, outH);
                            }
                            toSave = scaleBmp;
                        }

                        ms.SetLength(0);
                        if (_jpegCodec != null && ep != null) toSave.Save(ms, _jpegCodec, ep);
                        else toSave.Save(ms, ImageFormat.Jpeg);

                        byte[] header = Encoding.ASCII.GetBytes(
                            "--" + boundary + "\r\nContent-Type: image/jpeg\r\nContent-Length: " + ms.Length + "\r\n\r\n");
                        byte[] tail = Encoding.ASCII.GetBytes("\r\n");

                        res.OutputStream.Write(header, 0, header.Length);
                        res.OutputStream.Write(ms.GetBuffer(), 0, (int)ms.Length);
                        res.OutputStream.Write(tail, 0, tail.Length);
                        res.OutputStream.Flush();

                        int elapsed = (int)sw.ElapsedMilliseconds;
                        int sleep = frameIntervalMs - elapsed;
                        if (sleep > 1) Thread.Sleep(sleep);
                    }
                }
            }
            catch
            {
                // Client disconnected
            }
            finally
            {
                if (capBmp != null) capBmp.Dispose();
                if (scaleBmp != null) scaleBmp.Dispose();
                try { res.Close(); } catch { }
            }
        }

        static void PerformMouseAction(string action, double nx, double ny, int delta, bool targetWindow)
        {
            Rectangle rect = GetCaptureRect(targetWindow);
            int x = rect.Left + (int)Math.Round(Math.Max(0.0, Math.Min(1.0, nx)) * rect.Width);
            int y = rect.Top + (int)Math.Round(Math.Max(0.0, Math.Min(1.0, ny)) * rect.Height);

            NativeWin.SetCursorPos(x, y);
            Thread.Sleep(15);

            switch (action)
            {
                case "click":
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(25);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    break;
                case "dblclick":
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(20);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(60);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(20);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    break;
                case "rightclick":
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(25);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                    break;
                case "down":
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    break;
                case "move":
                    break;
                case "up":
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    break;
                case "wheel":
                    UiBot.PerformCadWheel(delta);
                    break;
            }
        }

        static void PerformKeyboardAction(string action, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (action == "text")
            {
                Bring2DCutToFrontIfMinimized();
                Thread.Sleep(30);
                SendKeys.SendWait(value);
                return;
            }

            // Focus 2DCutAhead2.0 & black CAD canvas before sending shortcuts so Ctrl+A / Delete / Ctrl+Q / Ctrl+Z always work!
            UiBot.FocusCadCanvasForKey(value);

            // Shortcut / Special key
            Dictionary<string, byte> vkMap = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase)
            {
                { "ENTER", 0x0D }, { "ESC", 0x1B }, { "ESCAPE", 0x1B }, { "SPACE", 0x20 },
                { "TAB", 0x09 }, { "BACKSPACE", 0x08 }, { "DELETE", 0x2E }, { "DEL", 0x2E },
                { "LEFT", 0x25 }, { "UP", 0x26 }, { "RIGHT", 0x27 }, { "DOWN", 0x28 },
                { "F1", 0x70 }, { "F2", 0x71 }, { "F3", 0x72 }, { "F4", 0x73 },
                { "F5", 0x74 }, { "F6", 0x75 }, { "F7", 0x76 }, { "F8", 0x77 },
                { "CTRL", 0x11 }, { "ALT", 0x12 }, { "SHIFT", 0x10 }
            };

            string[] parts = value.Split('+');
            List<byte> keys = new List<byte>();
            foreach (string raw in parts)
            {
                string p = raw.Trim();
                byte vk;
                if (vkMap.TryGetValue(p, out vk)) keys.Add(vk);
                else if (p.Length == 1)
                {
                    char ch = char.ToUpperInvariant(p[0]);
                    if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
                        keys.Add((byte)ch);
                }
            }
            if (keys.Count == 0) return;

            for (int i = 0; i < keys.Count; i++)
            {
                NativeWin.keybd_event(keys[i], 0, 0, UIntPtr.Zero);
                Thread.Sleep(15);
            }
            for (int i = keys.Count - 1; i >= 0; i--)
            {
                NativeWin.keybd_event(keys[i], 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
                Thread.Sleep(15);
            }
        }

        // ==================== AHEADLOG REALTIME STATE TRACKER (0% CPU TAIL) ====================
        static string _lastImportedSteelName = "";

        static void ProcessAheadLogLineForState(string line, bool isLive)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (line.IndexOf("Nesting in Editable mode!", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("Stop in Cutting process", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("Stop in Manual", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _isStoppedEditable = true;
            }
            else if (line.IndexOf("Pause in normal cutting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     line.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     line.IndexOf("Send continue command to CNC and PLC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     line.IndexOf("Nesting in Read-only mode!", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _isStoppedEditable = false;
            }

            if (!isLive) return;

            // Real-time passive verification from 2DCutAhead2.0's own internal logs (works even when operated on PC/remote!)
            int impIdx = line.IndexOf("Imported process parameters", StringComparison.OrdinalIgnoreCase);
            if (impIdx >= 0)
            {
                string rawPath = line.Substring(impIdx + 27).Trim();
                _lastImportedSteelName = Path.GetFileNameWithoutExtension(rawPath);
                ReportVerifiedStep("steel", "running", "Đang lưu thông số: " + _lastImportedSteelName + "...");
            }
            else if (line.IndexOf("Save process parameters succeeded", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string nm = string.IsNullOrEmpty(_lastImportedSteelName) ? "thông số cắt" : _lastImportedSteelName;
                ReportVerifiedStep("steel", "ok", "2DCutAhead xác nhận đã lưu: " + nm);
            }
            else if (line.IndexOf("The angles calculated by edge seeking", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int pos = line.IndexOf("positions are:", StringComparison.OrdinalIgnoreCase);
                string info = (pos >= 0) ? line.Substring(pos + 14).Trim() : "";
                ReportVerifiedStep("edge", "ok", "2DCutAhead xác nhận Tìm cạnh tự động đạt (" + info + ")");
            }
            else if (line.IndexOf("Angle obtained by", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     line.IndexOf("EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int pos = line.LastIndexOf("is:", StringComparison.OrdinalIgnoreCase);
                string ang = (pos >= 0) ? line.Substring(pos + 3).Trim() : "";
                ReportVerifiedStep("edge", "ok", "2DCutAhead xác nhận Tìm cạnh tay đạt (Góc: " + ang + "°)");
            }
            else if (line.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     line.IndexOf("EdgeDetect", StringComparison.OrdinalIgnoreCase) < 0)
            {
                TelemetrySnapshot cur = GetTelemetryCopy();
                if (cur == null || cur.mode != 5)
                    ReportVerifiedStep("cut", "running", "2DCutAhead đã gửi lệnh chạy tới bộ điều khiển CNC!");
            }
            else if (line.IndexOf("Cutting file:", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     line.IndexOf("Cutting time:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int pos = line.IndexOf("Cutting file:", StringComparison.OrdinalIgnoreCase);
                string summary = line.Substring(pos).Trim();
                ReportVerifiedStep("cut", "ok", "Hoàn tất cắt! " + summary);
            }
        }

        static void AheadLogWatcherLoop()
        {
            long lastPos = 0;
            bool initialized = false;
            while (true)
            {
                try
                {
                    string logPath = Config.aheadLogPath;
                    if (!string.IsNullOrEmpty(logPath) && File.Exists(logPath))
                    {
                        using (FileStream fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            long len = fs.Length;
                            if (!initialized)
                            {
                                long start = Math.Max(0, len - 16384);
                                fs.Seek(start, SeekOrigin.Begin);
                                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                                {
                                    if (start > 0) sr.ReadLine();
                                    string l;
                                    while ((l = sr.ReadLine()) != null) ProcessAheadLogLineForState(l, false);
                                }
                                lastPos = len;
                                initialized = true;
                            }
                            else
                            {
                                if (len < lastPos) lastPos = 0; // Log rotated
                                if (len > lastPos)
                                {
                                    fs.Seek(lastPos, SeekOrigin.Begin);
                                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                                    {
                                        string l;
                                        while ((l = sr.ReadLine()) != null) ProcessAheadLogLineForState(l, true);
                                    }
                                    lastPos = len;
                                }
                            }
                        }
                    }
                }
                catch { }
                Thread.Sleep(150);
            }
        }

        static bool GetIsStoppedEditable() { return _isStoppedEditable; }

        // ==================== WEBSOCKET REALTIME CONTROL (<5ms) ====================
        static TelemetrySnapshot GetTelemetryCopy()
        {
            lock (TelemetryLock) { return LatestTelemetry; }
        }

        static bool Is2DCutRunningCached()
        {
            TelemetrySnapshot s = GetTelemetryCopy();
            if (s != null && s.modbusOnline)
            {
                _cached2DCutRunning = true;
                return true;
            }
            if ((DateTime.UtcNow - _last2DCutCheckUtc).TotalMilliseconds < 2000) return _cached2DCutRunning;
            _last2DCutCheckUtc = DateTime.UtcNow;
            try
            {
                _cached2DCutRunning = Process.GetProcessesByName("2DCutAhead2.0").Length > 0;
            }
            catch { _cached2DCutRunning = false; }
            return _cached2DCutRunning;
        }

        static Dictionary<string, object> Launch2DCutAhead(bool bringToFrontIfRunning)
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
                if (procs != null && procs.Length > 0)
                {
                    _cached2DCutRunning = true;
                    if (bringToFrontIfRunning) Bring2DCutToFrontIfMinimized();
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "alreadyRunning", true },
                        { "message", "Phần mềm 2DCutAhead2.0 đang mở sẵn!" }
                    };
                }

                string exePath;
                lock (ConfigLock) { exePath = Config.cutAheadExePath; }
                if (string.IsNullOrWhiteSpace(exePath))
                    exePath = @"C:\RaytoolSoftware\2DCutAhead2.0\2DCutAhead2.0.exe";
                if (!File.Exists(exePath))
                    return Err("Không tìm thấy file 2DCutAhead2.0.exe tại: " + exePath);

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exePath;
                psi.WorkingDirectory = Path.GetDirectoryName(exePath);
                psi.UseShellExecute = true;
                Process.Start(psi);
                _cached2DCutRunning = true;
                _last2DCutCheckUtc = DateTime.UtcNow;
                Console.WriteLine("[SYSTEM] Launched 2DCutAhead2.0: " + exePath);
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "alreadyRunning", false },
                    { "message", "Đã gửi lệnh mở 2DCutAhead2.0! Đợi 10–15 giây để máy tính kết nối bộ điều khiển CNC." }
                };
            }
            catch (Exception ex)
            {
                return Err("Không mở được 2DCutAhead2.0: " + ex.Message);
            }
        }

        static Dictionary<string, object> BuildSafePointsDict()
        {
            lock (ConfigLock)
            {
                return new Dictionary<string, object>
                {
                    { "top_left", new Dictionary<string, object> { { "label", "Góc Trên Bên Trái" }, { "x", Config.safeTopLeftX }, { "y", Config.safeTopLeftY } } },
                    { "top_right", new Dictionary<string, object> { { "label", "Góc Trên Bên Phải" }, { "x", Config.safeTopRightX }, { "y", Config.safeTopRightY } } },
                    { "bottom_left", new Dictionary<string, object> { { "label", "Góc Dưới Bên Trái" }, { "x", Config.safeBottomLeftX }, { "y", Config.safeBottomLeftY } } },
                    { "bottom_right", new Dictionary<string, object> { { "label", "Góc Dưới Bên Phải" }, { "x", Config.safeBottomRightX }, { "y", Config.safeBottomRightY } } },
                    { "ro", new Dictionary<string, object> { { "label", "Điểm An Toàn RO" }, { "x", Config.safeRoX }, { "y", Config.safeRoY } } }
                };
            }
        }

        static Dictionary<string, object> BuildStatusPayload()
        {
            TelemetrySnapshot snap = GetTelemetryCopy();
            string keyBits;
            lock (KeyLock) { keyBits = BuildKeyStateString(); }
            long latestAlertId;
            lock (AlertLock) { latestAlertId = Alerts.Count > 0 ? Alerts[Alerts.Count - 1].id : 0; }

            Dictionary<string, object> outObj = new Dictionary<string, object>();
            outObj["telemetry"] = snap;
            outObj["keysState"] = keyBits;
            outObj["latestAlertId"] = latestAlertId;
            outObj["isAdmin"] = IsRunningAsAdmin();
            outObj["is2DCutRunning"] = Is2DCutRunningCached();
            outObj["version"] = SERVER_VERSION;
            outObj["safeMove"] = UiBot.GetSafeMoveState();
            outObj["safePoints"] = BuildSafePointsDict();
            outObj["verifiedSteps"] = GetVerifiedStepsCopy();
            outObj["lastVerified"] = GetLastVerifiedReport();
            outObj["useOpcUa"] = Config.useOpcUa;
            outObj["opcUaConnected"] = OpcUaBridge.IsConnected;
            return outObj;
        }

        static void HandleWebSocket(HttpListenerContext ctx)
        {
            if (!IsAuthorized(ctx.Request))
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Close();
                return;
            }

            WebSocket ws = null;
            bool closed = false;
            object sendLock = new object();
            JavaScriptSerializer wsJson = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };

            try
            {
                HttpListenerWebSocketContext wsCtx = ctx.AcceptWebSocketAsync(null).Result;
                ws = wsCtx.WebSocket;
                Console.WriteLine("[WS] Client connected (" + ctx.Request.RemoteEndPoint + ")");

                // Push live telemetry every 150ms over the open WebSocket
                Thread pusher = new Thread(new ThreadStart(delegate
                {
                    JavaScriptSerializer pushJson = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                    while (!closed && ws != null && ws.State == WebSocketState.Open)
                    {
                        try
                        {
                            Dictionary<string, object> msg = new Dictionary<string, object>();
                            msg["type"] = "status";
                            msg["data"] = BuildStatusPayload();
                            byte[] payload = Encoding.UTF8.GetBytes(pushJson.Serialize(msg));
                            lock (sendLock)
                            {
                                if (!closed && ws.State == WebSocketState.Open)
                                {
                                    ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
                                }
                            }
                        }
                        catch { break; }
                        Thread.Sleep(150);
                    }
                }));
                pusher.IsBackground = true;
                pusher.Start();

                // Read incoming low-latency control commands
                byte[] buf = new byte[4096];
                while (ws.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(); } catch { }
                        break;
                    }
                    if (result.MessageType != WebSocketMessageType.Text || result.Count <= 0) continue;

                    string raw = Encoding.UTF8.GetString(buf, 0, result.Count);
                    _lastClientActivityUtc = DateTime.UtcNow;

                    Dictionary<string, object> cmd = null;
                    try { cmd = wsJson.Deserialize<Dictionary<string, object>>(raw); } catch { continue; }
                    if (cmd == null) continue;

                    string t = GetStr(cmd, "t", "");
                    Dictionary<string, object> resObj = null;

                    if (t == "d")
                    {
                        int k = GetInt(cmd, "k", -1);
                        if (k >= 0 && k <= 31) resObj = UiBot.HoldControlKey(k, true, GetTelemetryCopy);
                    }
                    else if (t == "u")
                    {
                        int k = GetInt(cmd, "k", -1);
                        if (k >= 0 && k <= 31) resObj = UiBot.HoldControlKey(k, false, GetTelemetryCopy);
                    }
                    else if (t == "tap")
                    {
                        int k = GetInt(cmd, "k", -1);
                        if (k >= 0 && k <= 31)
                        {
                            // Run multi-step keys (Start/Frame/DryRun breakpoint confirm, Edge Seek, CAP Calib) asynchronously so WebSocket NEVER lags!
                            if (k == 0 || k == 16 || k == 18 || k == 20 || k == 28)
                            {
                                TelemetrySnapshot snapNow = GetTelemetryCopy();
                                bool stoppedNow = _isStoppedEditable;
                                bool opcNow = Config.useOpcUa;
                                string opcUrlNow = Config.opcUaUrl;
                                string logPathNow = Config.aheadLogPath;
                                ThreadPool.QueueUserWorkItem(delegate
                                {
                                    Dictionary<string, object> r = UiBot.TapControlKey(k, snapNow, stoppedNow, opcNow, opcUrlNow, GetTelemetryCopy, logPathNow);
                                    if (r != null && r.ContainsKey("ok") && !Convert.ToBoolean(r["ok"]))
                                    {
                                        try
                                        {
                                            Dictionary<string, object> ack = new Dictionary<string, object>
                                            {
                                                { "type", "err" },
                                                { "error", GetStr(r, "error", "Lỗi lệnh điều khiển") }
                                            };
                                            JavaScriptSerializer asyncJson = new JavaScriptSerializer();
                                            byte[] errBytes = Encoding.UTF8.GetBytes(asyncJson.Serialize(ack));
                                            lock (sendLock)
                                            {
                                                if (!closed && ws != null && ws.State == WebSocketState.Open)
                                                    ws.SendAsync(new ArraySegment<byte>(errBytes), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
                                            }
                                        }
                                        catch { }
                                    }
                                });
                            }
                            else
                            {
                                resObj = UiBot.TapControlKey(k, GetTelemetryCopy(), _isStoppedEditable, Config.useOpcUa, Config.opcUaUrl, GetTelemetryCopy, Config.aheadLogPath);
                            }
                        }
                    }
                    else if (t == "mod")
                    {
                        int k = GetInt(cmd, "k", -1);
                        bool v = GetInt(cmd, "v", 0) != 0 || GetBool(cmd, "v", false);
                        if (k == 27 || k == 31) resObj = UiBot.SetModifierHold(k, v);
                    }
                    else if (t == "fn")
                    {
                        bool v = GetInt(cmd, "v", 0) != 0 || GetBool(cmd, "v", false);
                        lock (KeyLock)
                        {
                            KeyState[19] = v;
                            if (v) _lastFnPressUtc = DateTime.UtcNow;
                        }
                    }
                    else if (t == "p")
                    {
                        UiBot.PingHold();
                        lock (KeyLock) { _lastHoldPingUtc = DateTime.UtcNow; }
                    }
                    else if (t == "rel")
                    {
                        UiBot.ReleaseMouseHold("WS release-all");
                        ReleaseAllKeys("WS release-all");
                    }
                    else if (t == "ejd")
                    {
                        string dir = GetStr(cmd, "dir", "");
                        resObj = UiBot.HoldModalEdgeJog(dir, true);
                    }
                    else if (t == "eju")
                    {
                        resObj = UiBot.HoldModalEdgeJog("", false);
                    }

                    // Send error feedback immediately if a control command failed
                    if (resObj != null && resObj.ContainsKey("ok") && !Convert.ToBoolean(resObj["ok"]))
                    {
                        Dictionary<string, object> ack = new Dictionary<string, object>
                        {
                            { "type", "err" },
                            { "error", GetStr(resObj, "error", "Lỗi lệnh điều khiển") }
                        };
                        byte[] errBytes = Encoding.UTF8.GetBytes(wsJson.Serialize(ack));
                        lock (sendLock)
                        {
                            if (!closed && ws.State == WebSocketState.Open)
                                ws.SendAsync(new ArraySegment<byte>(errBytes), WebSocketMessageType.Text, true, CancellationToken.None).Wait();
                        }
                    }
                }
            }
            catch { }
            finally
            {
                closed = true;
                // SAFETY: if phone drops Wi-Fi/4G while holding Jog or Fast/Step, immediately release!
                UiBot.ReleaseMouseHold("WS client disconnected");
                if (ws != null) { try { ws.Dispose(); } catch { } }
                Console.WriteLine("[WS] Client disconnected");
            }
        }

        // ==================== HTTP HANDLER ====================
        static void HandleRequest(HttpListenerContext ctx)
        {
            HttpListenerRequest req = ctx.Request;
            HttpListenerResponse res = ctx.Response;
            string path = req.Url.AbsolutePath;

            // Instant WebSocket channel for zero-lag Jog/Control + live telemetry
            if (path == "/ws" && req.IsWebSocketRequest)
            {
                Thread wsThread = new Thread(new ThreadStart(delegate { HandleWebSocket(ctx); }));
                wsThread.IsBackground = true;
                wsThread.Start();
                return;
            }

            AddCors(res);

            if (req.HttpMethod == "OPTIONS")
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            try
            {
                // Public endpoints
                if (path == "/api/server-info")
                {
                    WriteJson(res, BuildServerInfo());
                    return;
                }
                // Localhost-only helper so 2DCutAhead2.0 OPC UA DownLoadNCFileFromUrl can fetch DXF/TXT locally
                if (path == "/api/opc-file" && req.HttpMethod == "GET")
                {
                    if (req.RemoteEndPoint == null || !IPAddress.IsLoopback(req.RemoteEndPoint.Address))
                    {
                        res.StatusCode = 403; res.Close(); return;
                    }
                    string fname = SanitizeFileName(req.QueryString["f"] ?? "");
                    string relPath = req.QueryString["rel"] ?? "";
                    string full = !string.IsNullOrEmpty(relPath) ? ResolveSafePath(relPath) : Path.Combine(Path.Combine(Config.uploadDir, "_AutoShapes"), fname);
                    if (string.IsNullOrEmpty(full) || !File.Exists(full)) { res.StatusCode = 404; res.Close(); return; }
                    byte[] bytes = File.ReadAllBytes(full);
                    res.ContentType = "application/octet-stream";
                    res.Headers["Content-Disposition"] = "attachment; filename=\"" + Path.GetFileName(full) + "\"";
                    res.ContentLength64 = bytes.Length;
                    res.OutputStream.Write(bytes, 0, bytes.Length);
                    res.Close();
                    return;
                }
                if (path == "/api/auth/login" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string pin = GetStr(body, "pin", "");
                    if (pin == Config.pin)
                    {
                        // Deterministic persistent token derived from PIN so restarting PC Server never logs the phone out!
                        string token = GetPersistentPinToken();
                        lock (TokenLock) { ValidTokens.Add(token); }
                        Dictionary<string, object> resp = new Dictionary<string, object>();
                        resp["ok"] = true;
                        resp["token"] = token;
                        resp["serverInfo"] = BuildServerInfo();
                        WriteJson(res, resp);
                    }
                    else
                    {
                        res.StatusCode = 401;
                        WriteJson(res, new Dictionary<string, object> { { "ok", false }, { "error", "Sai mã PIN!" } });
                    }
                    return;
                }

                // Static Web UI files
                if (!path.StartsWith("/api/"))
                {
                    ServeStaticFile(res, path);
                    return;
                }

                // Authenticated API endpoints
                if (!IsAuthorized(req))
                {
                    res.StatusCode = 401;
                    WriteJson(res, new Dictionary<string, object> { { "ok", false }, { "error", "Chưa đăng nhập hoặc phiên hết hạn" } });
                    return;
                }

                _lastClientActivityUtc = DateTime.UtcNow;

                if (path == "/api/status")
                {
                    WriteJson(res, BuildStatusPayload());
                    return;
                }

                if (path == "/api/alerts")
                {
                    long since = 0;
                    long.TryParse(req.QueryString["since"], out since);
                    List<AlertItem> list;
                    lock (AlertLock)
                    {
                        list = Alerts.Where(a => a.id > since).ToList();
                    }
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "alerts", list } });
                    return;
                }

                if (path == "/api/alerts/clear" && req.HttpMethod == "POST")
                {
                    lock (AlertLock) { Alerts.Clear(); }
                    WriteJson(res, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (path == "/api/steps/reset" && req.HttpMethod == "POST")
                {
                    ResetVerifiedSteps();
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "message", "Đã đặt lại danh sách bước cho tấm mới!" } });
                    return;
                }

                if (path == "/api/logs")
                {
                    int lines = 80;
                    int.TryParse(req.QueryString["lines"], out lines);
                    if (lines < 10) lines = 10;
                    if (lines > 300) lines = 300;
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "lines", ReadRecentLogs(lines) } });
                    return;
                }

                // ---- Direct WPF OperationPanel Key Control (Real clicks on 2DCutAhead2.0!) ----
                if (path == "/api/key/tap" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    int idx = GetInt(body, "keyIndex", -1);
                    if (idx < 0 || idx > 31) { res.StatusCode = 400; WriteJson(res, Err("Invalid keyIndex")); return; }
                    WriteJson(res, UiBot.TapControlKey(idx, GetTelemetryCopy(), _isStoppedEditable, Config.useOpcUa, Config.opcUaUrl, GetTelemetryCopy, Config.aheadLogPath));
                    return;
                }

                if (path == "/api/key/toggle" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    int idx = GetInt(body, "keyIndex", -1);
                    bool pressed = GetBool(body, "pressed", false);
                    if (idx < 0 || idx > 31) { res.StatusCode = 400; WriteJson(res, Err("Invalid keyIndex")); return; }
                    WriteJson(res, UiBot.SetModifierHold(idx, pressed));
                    return;
                }

                if (path == "/api/key/mod" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    int idx = GetInt(body, "keyIndex", -1);
                    bool pressed = GetBool(body, "pressed", false);
                    if (idx != 27 && idx != 31) { res.StatusCode = 400; WriteJson(res, Err("Invalid modifier keyIndex")); return; }
                    WriteJson(res, UiBot.SetModifierHold(idx, pressed));
                    return;
                }

                // ---- Closed-Loop Safe Point Auto-Move (4 Corners) ----
                if (path == "/api/safe-move" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string target = GetStr(body, "target", "").Trim().ToLowerInvariant();
                    double tx = 0, ty = 0;
                    string label = "";
                    lock (ConfigLock)
                    {
                        if (target == "top_left") { label = "Góc Trên Bên Trái"; tx = Config.safeTopLeftX; ty = Config.safeTopLeftY; }
                        else if (target == "top_right") { label = "Góc Trên Bên Phải"; tx = Config.safeTopRightX; ty = Config.safeTopRightY; }
                        else if (target == "bottom_left") { label = "Góc Dưới Bên Trái"; tx = Config.safeBottomLeftX; ty = Config.safeBottomLeftY; }
                        else if (target == "bottom_right") { label = "Góc Dưới Bên Phải"; tx = Config.safeBottomRightX; ty = Config.safeBottomRightY; }
                        else if (target == "ro") { label = "Điểm An Toàn RO"; tx = Config.safeRoX; ty = Config.safeRoY; }
                        else { res.StatusCode = 400; WriteJson(res, Err("Điểm an toàn không hợp lệ: " + target)); return; }
                    }
                    WriteJson(res, UiBot.StartSafeMove(target, label, tx, ty, GetTelemetryCopy, GetIsStoppedEditable));
                    return;
                }

                // ---- 1-Tap Return Origin RO Sequence (Về Điểm An Toàn RO -> CNC -> Return Origin -> Start origin) ----
                if (path == "/api/return-origin-ro" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    bool moveRoFirst = GetBool(body, "moveRoFirst", true);
                    double roX, roY;
                    lock (ConfigLock)
                    {
                        roX = Config.safeRoX;
                        roY = Config.safeRoY;
                    }
                    WriteJson(res, UiBot.StartReturnOriginRoSequence(moveRoFirst, roX, roY, GetTelemetryCopy, GetIsStoppedEditable));
                    return;
                }

                if (path == "/api/return-origin-ro/cancel" && req.HttpMethod == "POST")
                {
                    UiBot.CancelSafeMove("Người dùng bấm Hủy Return Origin trên điện thoại");
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "message", "Đã gửi lệnh dừng Return Origin" } });
                    return;
                }

                // ---- Launch 2DCutAhead2.0 remotely ----
                if (path == "/api/system/launch-2dcut" && req.HttpMethod == "POST")
                {
                    WriteJson(res, Launch2DCutAhead(true));
                    return;
                }

                // ---- Parametric DXF Shape Generator (Circle/Flange, Rect/Baseplate, Triangle Gusset) ----
                if (path == "/api/shape/create" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    WriteJson(res, UiBot.CreateAndLoadShape(Config.uploadDir, body, Config.useOpcUa, Config.opcUaUrl, "http://127.0.0.1:" + Config.port));
                    return;
                }

                // ---- OPC UA Connection Test ----
                if (path == "/api/opcua/test" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string url = GetStr(body, "opcUaUrl", Config.opcUaUrl).Trim();
                    WriteJson(res, OpcUaBridge.TestConnection(url));
                    return;
                }

                if (path == "/api/safe-move/cancel" && req.HttpMethod == "POST")
                {
                    UiBot.CancelSafeMove("Người dùng bấm Hủy trên điện thoại");
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "message", "Đã gửi lệnh hủy về Điểm An Toàn" } });
                    return;
                }

                if (path == "/api/key/hold" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    int idx = GetInt(body, "keyIndex", -1);
                    bool pressed = GetBool(body, "pressed", false);
                    if (idx < 0 || idx > 31) { res.StatusCode = 400; WriteJson(res, Err("Invalid keyIndex")); return; }
                    WriteJson(res, UiBot.HoldControlKey(idx, pressed, GetTelemetryCopy));
                    return;
                }

                if (path == "/api/edge-jog" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string dir = GetStr(body, "dir", "");
                    bool pressed = GetBool(body, "pressed", false);
                    WriteJson(res, UiBot.HoldModalEdgeJog(dir, pressed));
                    return;
                }

                if (path == "/api/key/fn" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    bool pressed = GetBool(body, "pressed", false);
                    lock (KeyLock)
                    {
                        KeyState[19] = pressed;
                        if (pressed) _lastFnPressUtc = DateTime.UtcNow;
                    }
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "fnPressed", pressed } });
                    return;
                }

                if (path == "/api/key/ping" && req.HttpMethod == "POST")
                {
                    UiBot.PingHold();
                    lock (KeyLock) { _lastHoldPingUtc = DateTime.UtcNow; }
                    WriteJson(res, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (path == "/api/key/release-all" && req.HttpMethod == "POST")
                {
                    UiBot.ReleaseMouseHold("User release-all");
                    ReleaseAllKeys("User release-all");
                    WriteJson(res, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (path == "/api/debug/wpf-controls")
                {
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "controls", UiBot.DebugListWpfControls() } });
                    return;
                }

                // ---- Live Screen & Remote Mouse/Keyboard ----
                if (path == "/api/screen/mjpeg")
                {
                    int q = Config.screenQuality;
                    double sc = Config.screenScale;
                    int fps = Config.screenFps;
                    bool win = req.QueryString["window"] != "0";
                    if (!string.IsNullOrEmpty(req.QueryString["q"])) int.TryParse(req.QueryString["q"], out q);
                    if (!string.IsNullOrEmpty(req.QueryString["scale"])) double.TryParse(req.QueryString["scale"], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out sc);
                    if (!string.IsNullOrEmpty(req.QueryString["fps"])) int.TryParse(req.QueryString["fps"], out fps);
                    StreamScreenMjpeg(res, q, sc, fps, win);
                    return;
                }

                if (path == "/api/screen.jpg")
                {
                    int q = Config.screenQuality;
                    double sc = Config.screenScale;
                    bool win = req.QueryString["window"] != "0";
                    if (!string.IsNullOrEmpty(req.QueryString["q"])) int.TryParse(req.QueryString["q"], out q);
                    if (!string.IsNullOrEmpty(req.QueryString["scale"])) double.TryParse(req.QueryString["scale"], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out sc);

                    byte[] jpg = CaptureScreenJpeg(q, sc, win);
                    res.ContentType = "image/jpeg";
                    res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                    res.ContentLength64 = jpg.Length;
                    res.OutputStream.Write(jpg, 0, jpg.Length);
                    res.Close();
                    return;
                }

                if (path == "/api/mouse" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string action = GetStr(body, "action", "click");
                    double nx = GetDouble(body, "nx", 0.5);
                    double ny = GetDouble(body, "ny", 0.5);
                    int delta = GetInt(body, "delta", 0);
                    bool win = GetBool(body, "window", true);
                    PerformMouseAction(action, nx, ny, delta, win);
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "isAdmin", IsRunningAsAdmin() } });
                    return;
                }

                if (path == "/api/keyboard" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string action = GetStr(body, "action", "shortcut");
                    string val = GetStr(body, "value", "");
                    PerformKeyboardAction(action, val);
                    WriteJson(res, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (path == "/api/window/focus" && req.HttpMethod == "POST")
                {
                    bool ok = false;
                    try
                    {
                        Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
                        if (procs.Length > 0 && procs[0].MainWindowHandle != IntPtr.Zero)
                        {
                            if (NativeWin.IsIconic(procs[0].MainWindowHandle))
                                NativeWin.ShowWindow(procs[0].MainWindowHandle, NativeWin.SW_RESTORE);
                            ok = NativeWin.SetForegroundWindow(procs[0].MainWindowHandle);
                        }
                    }
                    catch { }
                    WriteJson(res, new Dictionary<string, object> { { "ok", ok } });
                    return;
                }

                // ---- File Manager (F:\File Cat) ----
                if (path == "/api/files" && req.HttpMethod == "GET")
                {
                    string subdir = req.QueryString["subdir"] ?? "";
                    string extFilter = (req.QueryString["ext"] ?? ".txt").Trim().ToLowerInvariant();
                    string targetDir = ResolveSafePath(subdir);
                    if (targetDir == null || !Directory.Exists(targetDir))
                    {
                        res.StatusCode = 404;
                        WriteJson(res, Err("Không tìm thấy thư mục"));
                        return;
                    }
                    HashSet<string> allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".txt", ".dxf", ".dwg" };
                    List<object> items = new List<object>();
                    foreach (DirectoryInfo d in new DirectoryInfo(targetDir).GetDirectories().OrderBy(x => x.Name))
                    {
                        items.Add(new Dictionary<string, object>
                        {
                            { "name", d.Name },
                            { "isDir", true },
                            { "size", 0 },
                            { "ext", "" },
                            { "created", d.CreationTime.ToString("yyyy-MM-dd HH:mm") },
                            { "modified", d.LastWriteTime.ToString("yyyy-MM-dd HH:mm") },
                            { "relPath", string.IsNullOrEmpty(subdir) ? d.Name : (subdir.TrimEnd('\\', '/') + "/" + d.Name) }
                        });
                    }
                    foreach (FileInfo f in new DirectoryInfo(targetDir).GetFiles().OrderByDescending(x => x.CreationTime))
                    {
                        string ext = (f.Extension ?? "").ToLowerInvariant();
                        if (!allowedExts.Contains(ext)) continue;
                        if (extFilter != "all" && extFilter != "" && ext != extFilter) continue;

                        items.Add(new Dictionary<string, object>
                        {
                            { "name", f.Name },
                            { "isDir", false },
                            { "size", f.Length },
                            { "ext", ext },
                            { "created", f.CreationTime.ToString("yyyy-MM-dd HH:mm") },
                            { "modified", f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") },
                            { "relPath", string.IsNullOrEmpty(subdir) ? f.Name : (subdir.TrimEnd('\\', '/') + "/" + f.Name) }
                        });
                    }
                    WriteJson(res, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "rootDir", Config.uploadDir },
                        { "subdir", subdir },
                        { "ext", extFilter },
                        { "items", items }
                    });
                    return;
                }

                if (path == "/api/files/upload" && req.HttpMethod == "POST")
                {
                    string fileName = req.QueryString["name"];
                    if (string.IsNullOrEmpty(fileName)) fileName = req.Headers["X-File-Name"];
                    if (!string.IsNullOrEmpty(fileName)) fileName = Uri.UnescapeDataString(fileName);
                    fileName = SanitizeFileName(fileName);
                    if (string.IsNullOrEmpty(fileName)) { res.StatusCode = 400; WriteJson(res, Err("Tên file không hợp lệ")); return; }

                    string subdir = req.QueryString["subdir"] ?? "";
                    string targetDir = ResolveSafePath(subdir);
                    if (targetDir == null) { res.StatusCode = 400; WriteJson(res, Err("Thư mục không hợp lệ")); return; }
                    if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);

                    string fullPath = Path.Combine(targetDir, fileName);
                    using (FileStream fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write))
                    {
                        req.InputStream.CopyTo(fs);
                    }
                    FileInfo fi = new FileInfo(fullPath);
                    Console.WriteLine("[FILE] Uploaded: " + fullPath + " (" + fi.Length + " bytes)");
                    WriteJson(res, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "path", fullPath },
                        { "name", fileName },
                        { "size", fi.Length }
                    });
                    return;
                }

                if (path == "/api/files" && req.HttpMethod == "DELETE")
                {
                    string rel = req.QueryString["path"] ?? "";
                    string full = ResolveSafePath(rel);
                    if (full == null || full.Equals(Path.GetFullPath(Config.uploadDir), StringComparison.OrdinalIgnoreCase))
                    {
                        res.StatusCode = 400; WriteJson(res, Err("Đường dẫn không hợp lệ")); return;
                    }
                    if (File.Exists(full)) { File.Delete(full); WriteJson(res, new Dictionary<string, object> { { "ok", true } }); return; }
                    if (Directory.Exists(full)) { Directory.Delete(full, true); WriteJson(res, new Dictionary<string, object> { { "ok", true } }); return; }
                    res.StatusCode = 404; WriteJson(res, Err("File không tồn tại"));
                    return;
                }

                if (path == "/api/files/mkdir" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string rel = GetStr(body, "path", "");
                    string full = ResolveSafePath(rel);
                    if (full == null) { res.StatusCode = 400; WriteJson(res, Err("Tên thư mục không hợp lệ")); return; }
                    Directory.CreateDirectory(full);
                    WriteJson(res, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (path == "/api/files/copy-path" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string rel = GetStr(body, "path", "");
                    string full = ResolveSafePath(rel);
                    if (full == null || !File.Exists(full)) { res.StatusCode = 404; WriteJson(res, Err("File không tồn tại")); return; }
                    Thread sta = new Thread(new ThreadStart(delegate { try { Clipboard.SetText(full); } catch { } }));
                    sta.SetApartmentState(ApartmentState.STA);
                    sta.Start();
                    sta.Join(1000);
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "fullPath", full } });
                    return;
                }

                // ---- Process Parameters / Steel Thickness (D:\SAT OXY\...\OXY) ----
                if (path == "/api/process-files" && req.HttpMethod == "GET")
                {
                    string root = Config.processDir ?? "";
                    List<object> items = new List<object>();
                    if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                    {
                        Regex rxMm = new Regex(@"(\d+(?:[.,]\d+)?)\s*(?:mm|ly)\b", RegexOptions.IgnoreCase);
                        List<FileInfo> files = new DirectoryInfo(root).GetFiles().ToList();
                        files.Sort(delegate(FileInfo a, FileInfo b)
                        {
                            Match ma = rxMm.Match(a.Name);
                            Match mb = rxMm.Match(b.Name);
                            double va = double.MaxValue, vb = double.MaxValue;
                            if (ma.Success) double.TryParse(ma.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out va);
                            if (mb.Success) double.TryParse(mb.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out vb);
                            int cmp = va.CompareTo(vb);
                            if (cmp != 0) return cmp;
                            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                        });

                        foreach (FileInfo f in files)
                        {
                            string baseName = Path.GetFileNameWithoutExtension(f.Name);
                            Match mm = rxMm.Match(baseName);
                            string label = baseName;
                            double thicknessVal = -1;
                            if (mm.Success)
                            {
                                double tv;
                                if (double.TryParse(mm.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out tv))
                                {
                                    thicknessVal = tv;
                                    string mmTag = tv.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "mm";
                                    label = mmTag + " • " + baseName;
                                }
                            }
                            items.Add(new Dictionary<string, object>
                            {
                                { "name", f.Name },
                                { "displayName", label },
                                { "thicknessMm", thicknessVal },
                                { "size", f.Length },
                                { "modified", f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") },
                                { "fullPath", f.FullName }
                            });
                        }
                    }
                    WriteJson(res, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "rootDir", root },
                        { "exists", !string.IsNullOrEmpty(root) && Directory.Exists(root) },
                        { "items", items }
                    });
                    return;
                }

                if (path == "/api/process-files/copy-path" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string name = SanitizeFileName(GetStr(body, "name", ""));
                    string root = Path.GetFullPath(Config.processDir ?? "");
                    string full = Path.GetFullPath(Path.Combine(root, name));
                    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                    {
                        res.StatusCode = 404; WriteJson(res, Err("Không tìm thấy file thông số cắt")); return;
                    }
                    Thread sta = new Thread(new ThreadStart(delegate { try { Clipboard.SetText(full); } catch { } }));
                    sta.SetApartmentState(ApartmentState.STA);
                    sta.Start();
                    sta.Join(1000);
                    WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "fullPath", full } });
                    return;
                }

                // ---- Workflow Automation (CAD / Layer / Edge / Origin) ----
                if (path == "/api/workflow" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string action = GetStr(body, "action", "");
                    if (action == "import-file")
                    {
                        string rel = GetStr(body, "path", "");
                        string full = ResolveSafePath(rel);
                        if (full == null) { res.StatusCode = 400; WriteJson(res, Err("Đường dẫn file không hợp lệ")); return; }
                        if (Config.useOpcUa && !GetBool(body, "addParts", false))
                        {
                            string dlUrl = "http://127.0.0.1:" + Config.port + "/api/opc-file?rel=" + Uri.EscapeDataString(rel);
                            string opcErr;
                            if (OpcUaBridge.TryLoadFileUrl(Config.opcUaUrl, dlUrl, out opcErr))
                            {
                                WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "message", "Đã nạp bản vẽ qua OPC UA: " + Path.GetFileName(full) } });
                                return;
                            }
                        }
                        body["fullPath"] = full;
                    }
                    else if (action == "import-steel")
                    {
                        string name = SanitizeFileName(GetStr(body, "name", ""));
                        string root = Path.GetFullPath(Config.processDir ?? "");
                        string full = Path.GetFullPath(Path.Combine(root, name));
                        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { res.StatusCode = 400; WriteJson(res, Err("File thông số không hợp lệ")); return; }
                        body["fullPath"] = full;
                    }
                    WriteJson(res, UiBot.Execute(action, body, GetTelemetryCopy, Config.aheadLogPath));
                    return;
                }

                // ---- Settings & Telegram ----
                if (path == "/api/settings" && req.HttpMethod == "GET")
                {
                    lock (ConfigLock)
                    {
                        Dictionary<string, object> cfg = new Dictionary<string, object>
                        {
                            { "port", Config.port },
                            { "dogId", Config.dogId },
                            { "uploadDir", Config.uploadDir },
                            { "processDir", Config.processDir },
                            { "telegramBotToken", Config.telegramBotToken },
                            { "telegramChatId", Config.telegramChatId },
                            { "telegramEnabled", Config.telegramEnabled },
                            { "githubRepo", Config.githubRepo },
                            { "screenQuality", Config.screenQuality },
                            { "screenScale", Config.screenScale },
                            { "screenFps", Config.screenFps },
                            { "safeTopLeftX", Config.safeTopLeftX },
                            { "safeTopLeftY", Config.safeTopLeftY },
                            { "safeTopRightX", Config.safeTopRightX },
                            { "safeTopRightY", Config.safeTopRightY },
                            { "safeBottomLeftX", Config.safeBottomLeftX },
                            { "safeBottomLeftY", Config.safeBottomLeftY },
                            { "safeBottomRightX", Config.safeBottomRightX },
                            { "safeBottomRightY", Config.safeBottomRightY },
                            { "safeRoX", Config.safeRoX },
                            { "safeRoY", Config.safeRoY },
                            { "autoLaunch2DCut", Config.autoLaunch2DCut },
                            { "autoLaunchDelaySec", Config.autoLaunchDelaySec },
                            { "autoConfirmBreakpointTips", Config.autoConfirmBreakpointTips },
                            { "cutAheadExePath", Config.cutAheadExePath },
                            { "useOpcUa", Config.useOpcUa },
                            { "opcUaUrl", Config.opcUaUrl }
                        };
                        WriteJson(res, new Dictionary<string, object> { { "ok", true }, { "settings", cfg } });
                    }
                    return;
                }

                if (path == "/api/settings" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    lock (ConfigLock)
                    {
                        if (body.ContainsKey("newPin"))
                        {
                            string np = GetStr(body, "newPin", "").Trim();
                            if (np.Length >= 4) Config.pin = np;
                        }
                        if (body.ContainsKey("uploadDir")) Config.uploadDir = GetStr(body, "uploadDir", Config.uploadDir).Trim();
                        if (body.ContainsKey("processDir")) Config.processDir = GetStr(body, "processDir", Config.processDir).Trim();
                        if (body.ContainsKey("dogId")) Config.dogId = GetStr(body, "dogId", Config.dogId).Trim();
                        if (body.ContainsKey("telegramBotToken")) Config.telegramBotToken = GetStr(body, "telegramBotToken", "").Trim();
                        if (body.ContainsKey("telegramChatId")) Config.telegramChatId = GetStr(body, "telegramChatId", "").Trim();
                        if (body.ContainsKey("telegramEnabled")) Config.telegramEnabled = GetBool(body, "telegramEnabled", false);
                        if (body.ContainsKey("githubRepo")) Config.githubRepo = GetStr(body, "githubRepo", "").Trim();
                        if (body.ContainsKey("screenQuality")) Config.screenQuality = GetInt(body, "screenQuality", Config.screenQuality);
                        if (body.ContainsKey("screenScale")) Config.screenScale = GetDouble(body, "screenScale", Config.screenScale);
                        if (body.ContainsKey("screenFps")) Config.screenFps = GetInt(body, "screenFps", Config.screenFps);
                        if (body.ContainsKey("safeTopLeftX")) Config.safeTopLeftX = GetDouble(body, "safeTopLeftX", Config.safeTopLeftX);
                        if (body.ContainsKey("safeTopLeftY")) Config.safeTopLeftY = GetDouble(body, "safeTopLeftY", Config.safeTopLeftY);
                        if (body.ContainsKey("safeTopRightX")) Config.safeTopRightX = GetDouble(body, "safeTopRightX", Config.safeTopRightX);
                        if (body.ContainsKey("safeTopRightY")) Config.safeTopRightY = GetDouble(body, "safeTopRightY", Config.safeTopRightY);
                        if (body.ContainsKey("safeBottomLeftX")) Config.safeBottomLeftX = GetDouble(body, "safeBottomLeftX", Config.safeBottomLeftX);
                        if (body.ContainsKey("safeBottomLeftY")) Config.safeBottomLeftY = GetDouble(body, "safeBottomLeftY", Config.safeBottomLeftY);
                        if (body.ContainsKey("safeBottomRightX")) Config.safeBottomRightX = GetDouble(body, "safeBottomRightX", Config.safeBottomRightX);
                        if (body.ContainsKey("safeBottomRightY")) Config.safeBottomRightY = GetDouble(body, "safeBottomRightY", Config.safeBottomRightY);
                        if (body.ContainsKey("safeRoX")) Config.safeRoX = GetDouble(body, "safeRoX", Config.safeRoX);
                        if (body.ContainsKey("safeRoY")) Config.safeRoY = GetDouble(body, "safeRoY", Config.safeRoY);
                        if (body.ContainsKey("autoLaunch2DCut")) Config.autoLaunch2DCut = GetBool(body, "autoLaunch2DCut", Config.autoLaunch2DCut);
                        if (body.ContainsKey("autoLaunchDelaySec")) Config.autoLaunchDelaySec = Math.Max(2, Math.Min(60, GetInt(body, "autoLaunchDelaySec", Config.autoLaunchDelaySec)));
                        if (body.ContainsKey("autoConfirmBreakpointTips")) Config.autoConfirmBreakpointTips = GetBool(body, "autoConfirmBreakpointTips", Config.autoConfirmBreakpointTips);
                        if (body.ContainsKey("cutAheadExePath")) Config.cutAheadExePath = GetStr(body, "cutAheadExePath", Config.cutAheadExePath).Trim();
                        if (body.ContainsKey("useOpcUa")) Config.useOpcUa = GetBool(body, "useOpcUa", Config.useOpcUa);
                        if (body.ContainsKey("opcUaUrl")) Config.opcUaUrl = GetStr(body, "opcUaUrl", Config.opcUaUrl).Trim();
                    }
                    EnsureUploadDir();
                    SaveConfig();
                    WriteJson(res, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (path == "/api/telegram/test" && req.HttpMethod == "POST")
                {
                    Dictionary<string, object> body = ReadJsonBody(req);
                    string tok = GetStr(body, "telegramBotToken", Config.telegramBotToken);
                    string cid = GetStr(body, "telegramChatId", Config.telegramChatId);
                    if (string.IsNullOrWhiteSpace(tok) || string.IsNullOrWhiteSpace(cid))
                    {
                        res.StatusCode = 400;
                        WriteJson(res, Err("Vui lòng nhập đầy đủ Bot Token và Chat ID"));
                        return;
                    }
                    string r = SendTelegramMessage(tok, cid, "✅ *2DCutAhead2.0 Remote* kết nối Telegram Bot thành công!\n🕒 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    bool ok = r.StartsWith("OK:");
                    WriteJson(res, new Dictionary<string, object> { { "ok", ok }, { "detail", r } });
                    return;
                }

                res.StatusCode = 404;
                WriteJson(res, Err("API not found: " + path));
            }
            catch (Exception ex)
            {
                LogServer("HTTP-500", req.HttpMethod + " " + req.Url.AbsolutePath + " -> " + ex.Message);
                try
                {
                    res.StatusCode = 500;
                    WriteJson(res, Err(ex.Message));
                }
                catch { }
            }
        }

        // ==================== HELPERS ====================
        static Dictionary<string, object> BuildServerInfo()
        {
            List<string> ips = GetLocalIPs();
            string tailscaleIp = ips.FirstOrDefault(ip => ip.StartsWith("100."));
            return new Dictionary<string, object>
            {
                { "version", SERVER_VERSION },
                { "port", Config.port },
                { "ips", ips },
                { "tailscaleIp", tailscaleIp ?? "" },
                { "isAdmin", IsRunningAsAdmin() },
                { "githubRepo", Config.githubRepo },
                { "uploadDir", Config.uploadDir }
            };
        }

        static List<string> GetLocalIPs()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string s = ua.Address.ToString();
                            if (!s.StartsWith("169.254.") && !list.Contains(s)) list.Add(s);
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        static string GetPersistentPinToken()
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes("2DCutAheadRemote::" + (Config.pin ?? "")));
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        static bool IsAuthorized(HttpListenerRequest req)
        {
            string tok = req.Headers["X-Auth-Token"];
            if (string.IsNullOrEmpty(tok)) tok = req.QueryString["token"];
            if (string.IsNullOrEmpty(tok)) return false;
            if (tok == GetPersistentPinToken()) return true;
            lock (TokenLock) { return ValidTokens.Contains(tok); }
        }

        static string ResolveSafePath(string rel)
        {
            try
            {
                string root = Path.GetFullPath(Config.uploadDir);
                if (string.IsNullOrWhiteSpace(rel)) return root;
                string clean = rel.Replace('/', '\\').TrimStart('\\');
                string full = Path.GetFullPath(Path.Combine(root, clean));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                return full;
            }
            catch { return null; }
        }

        static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string justName = Path.GetFileName(name.Trim());
            foreach (char c in Path.GetInvalidFileNameChars()) justName = justName.Replace(c, '_');
            return justName;
        }

        static List<string> ReadRecentLogs(int maxLines)
        {
            List<string> result = new List<string>();
            try
            {
                if (!File.Exists(Config.aheadLogPath)) return result;
                using (FileStream fs = new FileStream(Config.aheadLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    long start = Math.Max(0, len - 64 * 1024);
                    fs.Seek(start, SeekOrigin.Begin);
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        if (start > 0) sr.ReadLine(); // skip partial line
                        List<string> all = new List<string>();
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (line.Contains("OPCWrite@") || line.Contains("ThriftOp@")) continue;
                            all.Add(line);
                        }
                        int skip = Math.Max(0, all.Count - maxLines);
                        for (int i = skip; i < all.Count; i++) result.Add(all[i]);
                    }
                }
            }
            catch { }
            return result;
        }

        static void ServeStaticFile(HttpListenerResponse res, string urlPath)
        {
            if (string.IsNullOrEmpty(urlPath) || urlPath == "/") urlPath = "/index.html";
            string rel = urlPath.TrimStart('/').Replace('/', '\\');
            string root = Path.GetFullPath(WwwDir);
            string full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                res.StatusCode = 404;
                byte[] b = Encoding.UTF8.GetBytes("Not found");
                res.OutputStream.Write(b, 0, b.Length);
                res.Close();
                return;
            }

            string ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext == ".html") res.ContentType = "text/html; charset=utf-8";
            else if (ext == ".css") res.ContentType = "text/css; charset=utf-8";
            else if (ext == ".js") res.ContentType = "application/javascript; charset=utf-8";
            else if (ext == ".json") res.ContentType = "application/json; charset=utf-8";
            else if (ext == ".png") res.ContentType = "image/png";
            else if (ext == ".svg") res.ContentType = "image/svg+xml";
            else if (ext == ".ico") res.ContentType = "image/x-icon";
            else res.ContentType = "application/octet-stream";

            byte[] data = File.ReadAllBytes(full);
            res.ContentLength64 = data.Length;
            res.OutputStream.Write(data, 0, data.Length);
            res.Close();
        }

        static void AddCors(HttpListenerResponse res)
        {
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-Auth-Token, X-File-Name";
            res.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        }

        static void WriteJson(HttpListenerResponse res, object obj)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
            byte[] data = Encoding.UTF8.GetBytes(ser.Serialize(obj));
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = data.Length;
            res.OutputStream.Write(data, 0, data.Length);
            res.Close();
        }

        static Dictionary<string, object> Err(string msg)
        {
            return new Dictionary<string, object> { { "ok", false }, { "error", msg } };
        }

        static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            try
            {
                using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
                {
                    string s = sr.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(s)) return new Dictionary<string, object>();
                    JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                    Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(s);
                    return d ?? new Dictionary<string, object>();
                }
            }
            catch { return new Dictionary<string, object>(); }
        }

        static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v);
            return def;
        }

        static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int r;
                if (int.TryParse(Convert.ToString(v), out r)) return r;
            }
            return def;
        }

        static double GetDouble(Dictionary<string, object> d, string k, double def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                double r;
                if (double.TryParse(Convert.ToString(v), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out r)) return r;
            }
            return def;
        }

        static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                bool r;
                if (bool.TryParse(Convert.ToString(v), out r)) return r;
            }
            return def;
        }

        static string FormatJson(string raw)
        {
            StringBuilder sb = new StringBuilder();
            bool inStr = false;
            int indent = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '"' && (i == 0 || raw[i - 1] != '\\')) inStr = !inStr;
                if (!inStr)
                {
                    if (ch == '{' || ch == '[') { sb.Append(ch); sb.AppendLine(); indent++; sb.Append(' ', indent * 2); }
                    else if (ch == '}' || ch == ']') { sb.AppendLine(); indent = Math.Max(0, indent - 1); sb.Append(' ', indent * 2); sb.Append(ch); }
                    else if (ch == ',') { sb.Append(ch); sb.AppendLine(); sb.Append(' ', indent * 2); }
                    else if (ch == ':') { sb.Append(": "); }
                    else if (!char.IsWhiteSpace(ch)) { sb.Append(ch); }
                }
                else sb.Append(ch);
            }
            return sb.ToString();
        }
    }
}
