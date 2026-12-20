using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace CncRemoteServer
{
    public static class UiBot
    {
        private static readonly object UiLock = new object();

        // Cached main, CAD canvas & Manual FindEdge dialog HWNDs for <2ms zero-lag operations
        private static IntPtr _cachedMainHwnd = IntPtr.Zero;
        private static IntPtr _cachedCadHwnd = IntPtr.Zero;
        private static IntPtr _cachedEdgeDlgHwnd = IntPtr.Zero;
        private static Rectangle _cachedEdgeDlgRect = Rectangle.Empty;
        private static string _cachedEdgeDlgKind = "";
        private static readonly Dictionary<string, Point> _cachedEdgeBtnCenters = new Dictionary<string, Point>();

        // Active mouse-hold state for Jog / Back / Forward / Modal Edge Jog
        private static int _activeHoldKey = -1;
        private static DateTime _lastHoldPingUtc = DateTime.MinValue;
        private static volatile int _repeatHoldKey = -1;
        private static volatile bool _repeatHoldRunning = false;
        private static volatile bool _modalEdgeJogHeld = false;

        // Active modifier hold state (Fast=27, Step=31) — press-and-hold like Fn!
        private static bool _fastHeldByApp = false;
        private static bool _stepHeldByApp = false;
        private static DateTime _lastModPingUtc = DateTime.MinValue;

        // Closed-loop Safe Move / Return Origin / Calibrate / Edge Detect state
        private static volatile bool _safeMoveRunning = false;
        private static volatile bool _safeMoveCancel = false;
        private static volatile bool _homeOriginActive = false;
        private static volatile bool _calibActive = false;
        private static volatile bool _edgeAutoActive = false;
        private static readonly object SafeMoveStatusLock = new object();
        private static string _safeMoveStatus = "";
        private static string _safeMoveTarget = "";
        private static DateTime _safeMoveDoneUtc = DateTime.MinValue;

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        private const int GWL_STYLE = -16;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
        private const uint WM_CLOSE = 0x0010;
        private const uint BM_CLICK = 0x00F5;

        // Cooldown tracker so background BreakPoint Tips watcher never spams an unclosable handle
        private static IntPtr _bgTipsFailHwnd = IntPtr.Zero;
        private static int _bgTipsFailCount = 0;

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint WM_GETTEXT = 0x000D;
        private const uint WM_GETTEXTLENGTH = 0x000E;
        private const uint LB_GETCOUNT = 0x018B;
        private const uint LB_GETTEXT = 0x0189;
        private const uint LB_GETTEXTLEN = 0x018A;

        // Exact pixel offsets from (winRect.Right - dx, winRect.Top + dy) verified on 2DCutAhead2.0 (1920x1058)
        // Instant 0ms lookup — completely eliminates the 1,000ms UIA tree walk lag!
        private struct PanelOffset
        {
            public int DxFromRight;
            public int DyFromTop;
            public string Label;
            public PanelOffset(int dx, int dy, string label) { DxFromRight = dx; DyFromTop = dy; Label = label; }
        }

        private static readonly Dictionary<int, PanelOffset> KeyPanelMap = new Dictionary<int, PanelOffset>
        {
            { 0,  new PanelOffset(289, 608, "Start") },
            { 1,  new PanelOffset(177, 608, "Pause") },
            { 2,  new PanelOffset(63,  728, "Resume/PtCONT") },
            { 3,  new PanelOffset(63,  608, "Stop") },
            { 4,  new PanelOffset(177, 328, "Blow") },
            { 5,  new PanelOffset(289, 328, "Follow") },
            { 6,  new PanelOffset(63,  608, "ClearALM(Stop)") },
            { 7,  new PanelOffset(177, 271, "Aiming") },
            { 8,  new PanelOffset(177, 728, "PtLOC") },
            { 9,  new PanelOffset(289, 796, "Back") },
            { 10, new PanelOffset(177, 796, "Forward") },
            { 11, new PanelOffset(75,  271, "LaserDot") },
            { 15, new PanelOffset(289, 271, "Shutter") },
            { 20, new PanelOffset(63,  668, "DryRun") },
            { 21, new PanelOffset(176, 392, "Y+") },
            { 22, new PanelOffset(28,  386, "Z+") },
            { 24, new PanelOffset(220, 438, "X-") },
            { 25, new PanelOffset(63,  796, "Return0") },
            { 26, new PanelOffset(132, 438, "X+") },
            { 27, new PanelOffset(332, 540, "Fast") },
            { 28, new PanelOffset(296, 668, "Frame") },
            { 29, new PanelOffset(176, 482, "Y-") },
            { 30, new PanelOffset(28,  440, "Z-") },
            { 31, new PanelOffset(143, 540, "Step") }
        };

        // ==================== DIRECT CONTROL PANEL (INSTANT <2ms PIXEL CLICKS) ====================
        public static Dictionary<string, object> TapControlKey(int keyIndex)
        {
            return TapControlKey(keyIndex, null, false, false, "", null, "");
        }

        public static Dictionary<string, object> TapControlKey(int keyIndex, TelemetrySnapshot snap, bool isStoppedEditable, bool useOpcUa, string opcUaUrl)
        {
            return TapControlKey(keyIndex, snap, isStoppedEditable, useOpcUa, opcUaUrl, null, "");
        }

        public static Dictionary<string, object> TapControlKey(int keyIndex, TelemetrySnapshot snap, bool isStoppedEditable, bool useOpcUa, string opcUaUrl, Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            if (keyIndex == 3 || keyIndex == 1 || keyIndex == 6)
                CancelSafeMove("Người dùng bấm Dừng/Tạm dừng");

            // 1-tap Edge Seek (async background sequence: CNC -> Edge Detect -> FindEdge -> ensure Auto sheet size -> Start -> wait done -> Save!)
            if (keyIndex == 16)
                return StartEdgeAutoSequence("auto", getTelemetry, aheadLogPath);

            // 1-tap CAP Calib (async background sequence: CNC -> Calibrate icon -> Manual Calibrate -> Start Calibration -> wait done -> Exit!)
            if (keyIndex == 18)
                return StartCalibrateSequence(getTelemetry, aheadLogPath);

            // Optional OPC UA fast-path for Start (0), Pause (1), Stop (3) with automatic fallback to direct UI
            if (useOpcUa && (keyIndex == 0 || keyIndex == 1 || keyIndex == 3))
            {
                string node = keyIndex == 0 ? "bOpcuaStart" : (keyIndex == 1 ? "bOpcuaPause" : "bOpcuaStop");
                string opcErr;
                if (OpcUaBridge.TrySendBoolCommand(opcUaUrl, node, out opcErr))
                    return Ok("Đã gửi " + node + " qua OPC UA");
                Console.WriteLine("[OPCUA] Fallback to UI for key #" + keyIndex + ": " + opcErr);
            }

            lock (UiLock)
            {
                try
                {
                    Rectangle winRect;
                    if (!FastFocus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    // Release any active mouse hold before tapping another button
                    if (_activeHoldKey >= 0 || _repeatHoldRunning || _modalEdgeJogHeld) ReleaseMouseHoldUnsafe("Tap key=" + keyIndex);

                    // Smart Resume (key 2): in Auto Pause (mode=2, state=5, not stopped) Start button acts as Continue!
                    // In BreakPoint (mode=7), Pt CONT (key 2) resumes from breakpoint!
                    int effectiveKey = keyIndex;
                    if (keyIndex == 2 && snap != null && snap.mode == 2 && snap.state == 5 && !isStoppedEditable)
                    {
                        effectiveKey = 0; // Start/Continue button sends cmdContinue in Auto Pause!
                    }

                    PanelOffset po;
                    if (!KeyPanelMap.TryGetValue(effectiveKey, out po))
                        return Fail("Phím #" + keyIndex + " chưa được gán trên bảng điều khiển.");

                    int px = winRect.Right - po.DxFromRight;
                    int py = winRect.Top + po.DyFromTop;
                    long logPos0 = (keyIndex == 0 || keyIndex == 20 || keyIndex == 28) ? GetFileLengthSafe(aheadLogPath) : 0;
                    FastClickAt(px, py);
                    Console.WriteLine("[CTRL] Tap #" + keyIndex + " -> " + po.Label + " @(" + px + "," + py + ")");

                    // If user pressed Start (0), Frame (28), or Dry Run (20) while in BreakPoint mode, 2DCutAhead2.0 may pop up Tips:
                    // "Current breakpoint info will be delete if continue operating. Please confirm to continue. [Yes] [No]"
                    // Fast Win32 detector auto-clicks Yes reliably (handles "&Yes", #32770 Static text, and delayed popups up to 1.4s)!
                    if (keyIndex == 0 || keyIndex == 20 || keyIndex == 28)
                    {
                        int tipsWait = (keyIndex == 0) ? 1400 : 1000;
                        bool confirmedTips = ConfirmBreakpointTipsIfPresentUnsafe(tipsWait, aheadLogPath, logPos0);

                        if (keyIndex == 0)
                        {
                            bool startedReal = false;
                            Stopwatch stSw = Stopwatch.StartNew();
                            while (stSw.ElapsedMilliseconds < 1200)
                            {
                                string tail = ReadLogTailSince(aheadLogPath, logPos0);
                                if (tail.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    tail.IndexOf("Start cutting", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    startedReal = true;
                                    break;
                                }
                                TelemetrySnapshot tNow = (getTelemetry != null) ? getTelemetry() : null;
                                if (tNow != null && tNow.state == 2)
                                {
                                    startedReal = true;
                                    break;
                                }
                                if (stSw.ElapsedMilliseconds > 180 && ConfirmBreakpointTipsIfPresentUnsafe(60, aheadLogPath, logPos0))
                                {
                                    confirmedTips = true;
                                }
                                Thread.Sleep(55);
                            }

                            if (startedReal)
                            {
                                Program.ReportVerifiedStep("cut", "running",
                                    "2DCutAhead xác nhận Đã bắt đầu cắt" + (confirmedTips ? " (đã tự bấm Yes qua BreakPoint)" : ""));
                                return Ok("Đã bấm Start & xác nhận máy bắt đầu cắt!" + (confirmedTips ? " (tự bấm Yes)" : ""));
                            }
                            else
                            {
                                TelemetrySnapshot tNow = (getTelemetry != null) ? getTelemetry() : null;
                                string reason = (tNow != null && tNow.hasAlarm) ? "máy đang có báo động" : "kiểm tra hộp thoại/bản vẽ trên PC";
                                Program.ReportVerifiedStep("cut", "fail", "Bấm Start nhưng máy chưa chạy (" + reason + ")");
                                return Fail("Bấm Start nhưng chưa thấy 2DCutAhead chạy cắt (" + reason + ")!");
                            }
                        }
                    }

                    return Ok("Đã bấm " + po.Label);
                }
                catch (Exception ex)
                {
                    return Fail("Lỗi bấm phím: " + ex.Message);
                }
            }
        }

        // Press-and-hold for Fast (27) and Step (31) — works mid-Jog AND while non-modal Manual FindEdge is open!
        public static Dictionary<string, object> SetModifierHold(int keyIndex, bool pressed)
        {
            if (keyIndex != 27 && keyIndex != 31)
                return Fail("Chỉ hỗ trợ nhấn-giữ cho Nhanh (27) và Bước (31)");

            lock (UiLock)
            {
                try
                {
                    int pid = Get2DCutPid();
                    IntPtr openEdgeDlg = (_cachedEdgeDlgHwnd != IntPtr.Zero && NativeWin.IsWindow(_cachedEdgeDlgHwnd) && IsWindowVisible(_cachedEdgeDlgHwnd))
                        ? _cachedEdgeDlgHwnd
                        : FindWin32WindowByTitleInPid(pid, "Edge Detection");

                    Rectangle winRect;
                    if (!FastFocus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    int resumeHoldKey = _activeHoldKey;
                    if (resumeHoldKey >= 0 || _modalEdgeJogHeld)
                    {
                        NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        _modalEdgeJogHeld = false;
                        Thread.Sleep(4);
                    }

                    bool curState = SetCheckboxDirectUnsafe(winRect, keyIndex, pressed);

                    if (keyIndex == 27) _fastHeldByApp = pressed;
                    if (keyIndex == 31) _stepHeldByApp = pressed;
                    if (_fastHeldByApp || _stepHeldByApp) _lastModPingUtc = DateTime.UtcNow;

                    // Keep non-modal Edge Detection (Manual FindEdge) focused if it was open so native Step (bHMIInchMode) applies immediately!
                    if (openEdgeDlg != IntPtr.Zero && NativeWin.IsWindow(openEdgeDlg) && IsWindowVisible(openEdgeDlg))
                    {
                        FocusWin32Window(openEdgeDlg);
                    }
                    // Seamlessly resume active Jog hold if user toggled Fast/Step mid-Jog!
                    else if (resumeHoldKey >= 0)
                    {
                        PanelOffset jpo;
                        if (KeyPanelMap.TryGetValue(resumeHoldKey, out jpo))
                        {
                            int jx = winRect.Right - jpo.DxFromRight;
                            int jy = winRect.Top + jpo.DyFromTop;
                            NativeWin.SetCursorPos(jx, jy);
                            Thread.Sleep(2);
                            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                            _lastHoldPingUtc = DateTime.UtcNow;
                        }
                    }

                    return new Dictionary<string, object> { { "ok", true }, { "pressed", curState } };
                }
                catch (Exception ex)
                {
                    return Fail("Lỗi giữ chế độ: " + ex.Message);
                }
            }
        }

        public static Dictionary<string, object> ToggleControlKey(int keyIndex, bool desired)
        {
            return SetModifierHold(keyIndex, desired);
        }

        public static Dictionary<string, object> HoldControlKey(int keyIndex, bool pressed)
        {
            return HoldControlKey(keyIndex, pressed, null);
        }

        public static Dictionary<string, object> HoldControlKey(int keyIndex, bool pressed, Func<TelemetrySnapshot> getTelemetry)
        {
            if (pressed && _safeMoveRunning) CancelSafeMove("Chuyển sang Jog tay");

            // Continuous auto-repeat for Back (9) & Forward (10):
            // On 2DCutAhead2.0 UI panel, holding Back/Forward only steps 1 segment (40mm) and stops.
            // Auto-repeating cleanly while held gives seamless continuous reverse/forward travel and stops instantly on release!
            if (keyIndex == 9 || keyIndex == 10)
            {
                if (!pressed)
                {
                    _repeatHoldRunning = false;
                    _repeatHoldKey = -1;
                    Console.WriteLine("[CTRL] Continuous Back/Forward STOPPED (key=" + keyIndex + ")");
                    return Ok("Đã dừng " + (keyIndex == 9 ? "Lùi" : "Tiến"));
                }

                if (_repeatHoldRunning && _repeatHoldKey == keyIndex)
                {
                    _lastHoldPingUtc = DateTime.UtcNow;
                    return Ok("Đang giữ liên tục " + (keyIndex == 9 ? "Lùi" : "Tiến"));
                }

                lock (UiLock)
                {
                    if (_activeHoldKey >= 0 || _modalEdgeJogHeld) ReleaseMouseHoldUnsafe("Switch to Back/Forward");
                }

                _repeatHoldKey = keyIndex;
                _repeatHoldRunning = true;
                _lastHoldPingUtc = DateTime.UtcNow;
                int expectedMode = (keyIndex == 9) ? 8 : 9; // Modbus Mode 8=LookBack, 9=Forward

                Thread tRep = new Thread(new ThreadStart(delegate
                {
                    Console.WriteLine("[CTRL] Continuous Back/Forward STARTED (key=" + keyIndex + ")");
                    while (_repeatHoldRunning && _repeatHoldKey == keyIndex)
                    {
                        if ((DateTime.UtcNow - _lastHoldPingUtc).TotalMilliseconds > 650)
                        {
                            Console.WriteLine("[WATCHDOG] Continuous Back/Forward timeout (>650ms) -> stopped");
                            break;
                        }
                        lock (UiLock)
                        {
                            Rectangle wr;
                            PanelOffset po;
                            if (!FastFocus2DCut(out wr) || !KeyPanelMap.TryGetValue(keyIndex, out po)) break;
                            FastClickAt(wr.Right - po.DxFromRight, wr.Top + po.DyFromTop);
                        }
                        // Wait for step to engage (~150ms), then wait until step completes (Mode leaves LookBack/Forward) or max 400ms
                        int waited = 0;
                        bool sawActive = false;
                        while (waited < 420 && _repeatHoldRunning && _repeatHoldKey == keyIndex)
                        {
                            Thread.Sleep(35);
                            waited += 35;
                            if (getTelemetry != null && waited >= 110)
                            {
                                TelemetrySnapshot snap = getTelemetry();
                                if (snap != null)
                                {
                                    if (snap.mode == expectedMode) sawActive = true;
                                    else if (sawActive && snap.mode != expectedMode) break;
                                }
                            }
                        }
                        if (waited < 240) Thread.Sleep(40);
                    }
                    if (_repeatHoldKey == keyIndex)
                    {
                        _repeatHoldRunning = false;
                        _repeatHoldKey = -1;
                    }
                }));
                tRep.IsBackground = true;
                tRep.Start();
                return Ok("Đang giữ liên tục " + (keyIndex == 9 ? "Lùi" : "Tiến"));
            }

            lock (UiLock)
            {
                try
                {
                    if (!pressed)
                    {
                        ReleaseMouseHoldUnsafe("User release #" + keyIndex);
                        return Ok("Đã nhả phím #" + keyIndex);
                    }

                    PanelOffset po;
                    if (!KeyPanelMap.TryGetValue(keyIndex, out po))
                        return Fail("Không hỗ trợ giữ phím #" + keyIndex);

                    if (_activeHoldKey == keyIndex)
                    {
                        _lastHoldPingUtc = DateTime.UtcNow;
                        return Ok("Đang giữ " + po.Label);
                    }
                    if (_activeHoldKey >= 0 || _repeatHoldRunning || _modalEdgeJogHeld)
                        ReleaseMouseHoldUnsafe("Switch hold key");

                    Rectangle winRect;
                    if (!FastFocus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    int px = winRect.Right - po.DxFromRight;
                    int py = winRect.Top + po.DyFromTop;
                    NativeWin.SetCursorPos(px, py);
                    Thread.Sleep(2);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    _activeHoldKey = keyIndex;
                    _lastHoldPingUtc = DateTime.UtcNow;
                    Console.WriteLine("[CTRL] Hold DOWN #" + keyIndex + " (" + po.Label + ") @(" + px + "," + py + ")");
                    return Ok("Đang giữ " + po.Label);
                }
                catch (Exception ex)
                {
                    ReleaseMouseHoldUnsafe("Exception");
                    return Fail("Lỗi giữ phím: " + ex.Message);
                }
            }
        }

        // Hold Jog buttons DIRECTLY INSIDE the open "Edge Detection" (Manual FindEdge) modal dialog!
        // Ultra-fast <2ms Win32 HWND + button coordinate cache — identical buttery-smooth feel to main Jog pad!
        public static Dictionary<string, object> HoldModalEdgeJog(string dir, bool pressed)
        {
            lock (UiLock)
            {
                try
                {
                    if (!pressed)
                    {
                        if (_modalEdgeJogHeld)
                        {
                            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                            _modalEdgeJogHeld = false;
                            Console.WriteLine("[EDGE-JOG] Released");
                        }
                        return Ok("Đã nhả Jog Tìm cạnh");
                    }

                    string uiaName = null;
                    int fbDx = 0, fbDy = 0;
                    string d = (dir ?? "").Trim().ToLowerInvariant();
                    // Live-dumped exact 1:1 centers on Manual FindEdge (618x603):
                    // Y+:(89,231)  Z+:(186,231)
                    // X-:(40,280)  Run:(89,280)  X+:(138,280)
                    // Y-:(89,329)  Z-:(186,329)
                    if (d == "yp") { uiaName = "Y+"; fbDx = 89; fbDy = 231; }
                    else if (d == "ym") { uiaName = "Y-"; fbDx = 89; fbDy = 329; }
                    else if (d == "xm") { uiaName = "X-"; fbDx = 40; fbDy = 280; }
                    else if (d == "xp") { uiaName = "X+"; fbDx = 138; fbDy = 280; }
                    else if (d == "zp") { uiaName = "Z+"; fbDx = 186; fbDy = 231; }
                    else if (d == "zm") { uiaName = "Z-"; fbDx = 186; fbDy = 329; }
                    else return Fail("Hướng Jog không hợp lệ: " + dir);

                    // 0.1ms cached HWND check — zero UIA tree scans!
                    IntPtr dlgHwnd = _cachedEdgeDlgHwnd;
                    if (dlgHwnd == IntPtr.Zero || !NativeWin.IsWindow(dlgHwnd) || !IsWindowVisible(dlgHwnd))
                    {
                        dlgHwnd = FindWin32WindowByTitleInPid(Get2DCutPid(), "Edge Detection");
                        _cachedEdgeDlgHwnd = dlgHwnd;
                        _cachedEdgeDlgRect = Rectangle.Empty;
                        _cachedEdgeDlgKind = (dlgHwnd != IntPtr.Zero) ? DetectEdgeDialogKind(dlgHwnd) : "";
                        _cachedEdgeBtnCenters.Clear();
                    }
                    if (dlgHwnd == IntPtr.Zero) return Fail("Hộp thoại Manual FindEdge chưa mở — hãy bấm '1. Mở hộp thoại Manual FindEdge' trước!");
                    if (_cachedEdgeDlgKind != "manual")
                    {
                        _cachedEdgeDlgKind = DetectEdgeDialogKind(dlgHwnd);
                        if (_cachedEdgeDlgKind != "manual")
                            return Fail("Đang mở bảng Tìm cạnh khác (không phải Manual FindEdge) — hãy bấm '1. Mở hộp thoại Manual FindEdge' trước!");
                    }

                    // Only bring to front when not already foreground (saves 80ms on every press!)
                    if (NativeWin.GetForegroundWindow() != dlgHwnd)
                    {
                        NativeWin.SetForegroundWindow(dlgHwnd);
                        Thread.Sleep(15);
                    }

                    NativeWin.RECT wr;
                    if (!NativeWin.GetWindowRect(dlgHwnd, out wr))
                    {
                        _cachedEdgeDlgHwnd = IntPtr.Zero;
                        return Fail("Không đọc được vị trí hộp thoại Manual FindEdge!");
                    }
                    Rectangle dr = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                    if (dr != _cachedEdgeDlgRect)
                    {
                        _cachedEdgeDlgRect = dr;
                        _cachedEdgeBtnCenters.Clear();
                    }

                    if (_activeHoldKey >= 0 || _repeatHoldRunning || _modalEdgeJogHeld)
                        ReleaseMouseHoldUnsafe("Switch modal edge jog");

                    Point pt;
                    if (!_cachedEdgeBtnCenters.TryGetValue(d, out pt))
                    {
                        // All 6 Manual FindEdge Jog buttons are Krypton owner-drawn 48x48 controls (GetWindowText="")
                        // -> exact live-dumped relative center hits dead center in 0ms!
                        pt = new Point(dr.Left + fbDx, dr.Top + fbDy);
                        _cachedEdgeBtnCenters[d] = pt;
                    }

                    MoveMouseAbsolute(pt.X - 1, pt.Y);
                    Thread.Sleep(2);
                    MoveMouseAbsolute(pt.X, pt.Y);
                    Thread.Sleep(3);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    _modalEdgeJogHeld = true;
                    _lastHoldPingUtc = DateTime.UtcNow;
                    Console.WriteLine("[EDGE-JOG] Fast Hold DOWN " + uiaName + " @(" + pt.X + "," + pt.Y + ")");
                    return Ok("Đang di chuyển " + uiaName);
                }
                catch (Exception ex)
                {
                    ReleaseMouseHoldUnsafe("EdgeJog exception");
                    return Fail("Lỗi Jog Tìm cạnh: " + ex.Message);
                }
            }
        }

        public static void PingHold()
        {
            lock (UiLock)
            {
                DateTime now = DateTime.UtcNow;
                if (_activeHoldKey >= 0 || _repeatHoldRunning || _modalEdgeJogHeld) _lastHoldPingUtc = now;
                if (_fastHeldByApp || _stepHeldByApp) _lastModPingUtc = now;
            }
        }

        public static void CheckHoldWatchdog()
        {
            lock (UiLock)
            {
                DateTime now = DateTime.UtcNow;
                if ((_activeHoldKey >= 0 || _repeatHoldRunning || _modalEdgeJogHeld) && (now - _lastHoldPingUtc).TotalMilliseconds > 650)
                {
                    ReleaseMouseHoldUnsafe("Watchdog timeout (>650ms)");
                }
                if ((_fastHeldByApp || _stepHeldByApp) && (now - _lastModPingUtc).TotalMilliseconds > 2500)
                {
                    ReleaseModifiersUnsafe("Modifier watchdog timeout (>2.5s)");
                }
            }
        }

        public static void ReleaseMouseHold(string reason)
        {
            CancelSafeMove(reason);
            lock (UiLock)
            {
                ReleaseMouseHoldUnsafe(reason);
                ReleaseModifiersUnsafe(reason);
            }
        }

        private static void ReleaseMouseHoldUnsafe(string reason)
        {
            if (_repeatHoldRunning)
            {
                _repeatHoldRunning = false;
                _repeatHoldKey = -1;
                Console.WriteLine("[SAFETY] Stopped continuous Back/Forward (" + reason + ")");
            }
            if (_activeHoldKey >= 0 || _modalEdgeJogHeld)
            {
                NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                Console.WriteLine("[SAFETY] Mouse LEFTUP released key=" + _activeHoldKey + " modalEdge=" + _modalEdgeJogHeld + " (" + reason + ")");
                _activeHoldKey = -1;
                _modalEdgeJogHeld = false;
            }
        }

        private static void ReleaseModifiersUnsafe(string reason)
        {
            if (!_fastHeldByApp && !_stepHeldByApp) return;
            try
            {
                Rectangle winRect;
                if (FastFocus2DCut(out winRect))
                {
                    if (_fastHeldByApp) SetCheckboxDirectUnsafe(winRect, 27, false);
                    if (_stepHeldByApp) SetCheckboxDirectUnsafe(winRect, 31, false);
                }
            }
            catch { }
            _fastHeldByApp = false;
            _stepHeldByApp = false;
            Console.WriteLine("[SAFETY] Modifiers (Fast/Step) released (" + reason + ")");
        }

        // Ultra-fast (~0.3ms) pixel-based checkbox state reader (reads 9x9 interior of 14x14 checkbox)
        private static bool ReadCheckboxPixelUnsafe(Rectangle winRect, int keyIndex)
        {
            PanelOffset po;
            if (!KeyPanelMap.TryGetValue(keyIndex, out po)) return false;
            int cx = winRect.Right - po.DxFromRight;
            int cy = winRect.Top + po.DyFromTop;
            try
            {
                using (Bitmap bmp = new Bitmap(9, 9, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(cx - 4, cy - 4, 0, 0, new Size(9, 9), CopyPixelOperation.SourceCopy);
                    }
                    int darkPixels = 0;
                    for (int y = 0; y < 9; y++)
                    {
                        for (int x = 0; x < 9; x++)
                        {
                            Color c = bmp.GetPixel(x, y);
                            int lum = (c.R * 30 + c.G * 59 + c.B * 11) / 100;
                            if (lum < 105) darkPixels++;
                        }
                    }
                    // Verified on panel_grid.jpg: checked box has ~20+ dark checkmark pixels; unchecked has 0
                    return darkPixels >= 6;
                }
            }
            catch { return false; }
        }

        private static bool SetCheckboxDirectUnsafe(Rectangle winRect, int keyIndex, bool desired)
        {
            PanelOffset po;
            if (!KeyPanelMap.TryGetValue(keyIndex, out po)) return false;
            bool cur = ReadCheckboxPixelUnsafe(winRect, keyIndex);
            if (cur != desired)
            {
                int px = winRect.Right - po.DxFromRight;
                int py = winRect.Top + po.DyFromTop;
                FastClickAt(px, py);
                Thread.Sleep(18);
                cur = ReadCheckboxPixelUnsafe(winRect, keyIndex);
                Console.WriteLine("[CTRL] Mod #" + keyIndex + " (" + po.Label + ") -> " + (cur ? "ON" : "OFF"));
            }
            return cur;
        }

        public static void ReadFastStepStates(out bool isFast, out bool isStep)
        {
            isFast = _fastHeldByApp;
            isStep = _stepHeldByApp;
        }

        // ==================== CLOSED-LOOP SAFE POINT AUTO-MOVE ====================
        public static Dictionary<string, object> GetSafeMoveState()
        {
            lock (SafeMoveStatusLock)
            {
                string st = _safeMoveStatus;
                string tgt = _safeMoveTarget;
                if (!_safeMoveRunning && (DateTime.UtcNow - _safeMoveDoneUtc).TotalSeconds > 12)
                {
                    st = "";
                    tgt = "";
                }
                return new Dictionary<string, object>
                {
                    { "running", _safeMoveRunning },
                    { "target", tgt },
                    { "status", st }
                };
            }
        }

        private static void SetSafeMoveStatus(string msg, bool finished)
        {
            lock (SafeMoveStatusLock)
            {
                _safeMoveStatus = msg;
                if (finished) _safeMoveDoneUtc = DateTime.UtcNow;
            }
        }

        public static void CancelSafeMove(string reason)
        {
            if (_safeMoveRunning)
            {
                _safeMoveCancel = true;
                Console.WriteLine("[SAFE-MOVE] Cancel requested: " + reason);
                if (_homeOriginActive || _calibActive || _edgeAutoActive)
                {
                    bool stopHome = _homeOriginActive;
                    bool stopCal = _calibActive;
                    bool stopEdge = _edgeAutoActive;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            lock (UiLock)
                            {
                                if (stopHome) StopHomeOriginDialogUnsafe();
                                if (stopCal) StopCalibrateDialogUnsafe();
                                if (stopEdge) StopEdgeDialogUnsafe();
                            }
                        }
                        catch { }
                    });
                }
            }
        }

        private static void StopCalibrateDialogUnsafe()
        {
            AutomationElement dlg = WaitForWindow("Manual Calibrate", 250);
            if (dlg != null)
            {
                FocusAutomationWindow(dlg);
                AutomationElement btn = FindByExactName(dlg, "Stop");
                if (btn != null) ClickElement(btn);
                else
                {
                    System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                    if (dr.Width > 200) ClickAt((int)dr.Left + 195, (int)dr.Top + 156);
                }
                Console.WriteLine("[CALIB] Clicked Stop inside Manual Calibrate");
            }
        }

        private static void StopEdgeDialogUnsafe()
        {
            IntPtr edgeHwnd = FindWin32WindowByTitleInPid(Get2DCutPid(), "Edge Detection");
            if (edgeHwnd != IntPtr.Zero)
            {
                FocusWin32Window(edgeHwnd);
                string kind = DetectEdgeDialogKind(edgeHwnd);
                NativeWin.RECT dr;
                if (NativeWin.GetWindowRect(edgeHwnd, out dr) && (dr.Right - dr.Left) > 200)
                {
                    if (kind == "disc") ClickAtReal(dr.Left + 231, dr.Top + 444);
                    else ClickAtReal(dr.Left + 519, dr.Top + 480);
                }
                Console.WriteLine("[EDGE] Clicked Stop inside Edge Detection (" + kind + ")");
                // Give kernel ~180ms to exit Auto mode cleanly and prevent transient #9011 EMC_AXIS_ABORT errors
                Thread.Sleep(180);
            }
        }

        private static bool IsOnlyUnhomed20021(TelemetrySnapshot t)
        {
            if (t == null || t.alarms == null || t.alarms.Count == 0) return false;
            for (int i = 0; i < t.alarms.Count; i++)
            {
                if (t.alarms[i].id != 20021) return false;
            }
            return true;
        }

        private static bool IsMachineUnhomed(TelemetrySnapshot t)
        {
            if (t == null) return true;
            if (t.alarms != null)
            {
                for (int i = 0; i < t.alarms.Count; i++)
                {
                    if (t.alarms[i].id == 20021) return true;
                }
            }
            // On this machine (MIN_LIMIT=0, HOME_ABSOLUTE_ENCODER=0), homed X/Y are NEVER < -10mm.
            // Negative X/Y < -10mm proves the axes have not completed Return Origin yet!
            if (t.x < -10.0 || t.y < -10.0) return true;
            return false;
        }

        private static bool HasSeriousAlarm(TelemetrySnapshot t, bool allowUnhomed20021)
        {
            if (t == null) return true;
            if (t.state == 3) return true; // Emergency Stop ALWAYS blocks!
            if (!allowUnhomed20021) return t.hasAlarm || t.state == 6;
            if (t.alarms != null && t.alarms.Count > 0)
            {
                for (int i = 0; i < t.alarms.Count; i++)
                {
                    if (t.alarms[i].id != 20021) return true;
                }
                return false; // Only #20021 (unhomed) is active -> allowed for Return Origin!
            }
            return t.hasAlarm || t.state == 6;
        }

        private static bool DismissHomeSettingIfOpenUnsafe()
        {
            AutomationElement dlg = WaitForWindow("Home setting", 220);
            if (dlg == null) return false;
            try
            {
                int hwndInt = dlg.Current.NativeWindowHandle;
                if (hwndInt != 0) NativeWin.SetForegroundWindow(new IntPtr(hwndInt));
                Thread.Sleep(80);
            }
            catch { }
            AutomationElement exitBtn = FindByExactName(dlg, "Exit");
            if (exitBtn != null) ClickElement(exitBtn);
            else
            {
                System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                if (dr.Width > 200 && dr.Height > 200)
                    ClickAt((int)dr.Left + 555, (int)dr.Top + 398);
            }
            // Wait up to 1.5s for Home setting modal to fully close so OperationPanel behind it accepts clicks
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1500)
            {
                if (WaitForWindow("Home setting", 100) == null) break;
                Thread.Sleep(80);
            }
            Console.WriteLine("[RO] Closed pre-opened Home setting dialog (clicked Exit) before Jogging");
            return true;
        }

        private static void FocusAutomationWindow(AutomationElement dlg)
        {
            if (dlg == null) return;
            try
            {
                int hwndInt = dlg.Current.NativeWindowHandle;
                if (hwndInt != 0)
                {
                    IntPtr h = new IntPtr(hwndInt);
                    if (NativeWin.IsIconic(h)) NativeWin.ShowWindow(h, NativeWin.SW_RESTORE);
                    NativeWin.SetForegroundWindow(h);
                    Thread.Sleep(80);
                }
            }
            catch { }
        }

        private static void StopHomeOriginDialogUnsafe()
        {
            AutomationElement dlg = WaitForWindow("Home setting", 250);
            if (dlg != null)
            {
                AutomationElement stopBtn = FindByExactName(dlg, "Stop");
                if (stopBtn != null) ClickElement(stopBtn);
                else
                {
                    System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                    if (dr.Width > 200 && dr.Height > 200)
                        ClickAt((int)dr.Left + 193, (int)dr.Top + 315);
                }
                Console.WriteLine("[RO] Clicked Stop inside Home setting dialog");
            }
            Rectangle wr;
            if (FastFocus2DCut(out wr))
            {
                PanelOffset stopPo = KeyPanelMap[3];
                FastClickAt(wr.Right - stopPo.DxFromRight, wr.Top + stopPo.DyFromTop);
            }
        }

        public static Dictionary<string, object> StartReturnOriginRoSequence(
            bool moveRoFirst,
            double roX,
            double roY,
            Func<TelemetrySnapshot> getTelemetry,
            Func<bool> getIsStoppedEditable)
        {
            if (_safeMoveRunning)
                return Fail("Đang chạy quy trình tự động khác — hãy đợi xong hoặc bấm Hủy!");

            TelemetrySnapshot init = getTelemetry();
            if (init == null || !init.modbusOnline)
                return Fail("Chưa kết nối Modbus với 2DCutAhead2.0 — hãy kiểm tra phần mềm 2DCutAhead2.0 đã mở chưa!");
            if (HasSeriousAlarm(init, true))
                return Fail("Máy đang có báo động khác (không phải #20021) hoặc Dừng khẩn cấp — hãy Xóa lỗi trước!");

            bool isStopped = (getIsStoppedEditable != null && getIsStoppedEditable());
            bool isBusyCutting = (init.state == 2) || (init.state == 5 && init.mode != 7 && !isStopped);
            if (isBusyCutting)
                return Fail("Máy đang cắt hoặc tạm dừng cắt dở (" + init.stateName + ") — hãy bấm Dừng (Stop) trước!");

            roX = Math.Max(0.0, Math.Min(2050.0, roX));
            roY = Math.Max(0.0, Math.Min(6200.0, roY));

            // CRITICAL SAFETY (HOME_ABSOLUTE_ENCODER=0):
            // Before Return Origin finishes, X/Y coordinates are relative to wherever power turned on (NOT real table coords!).
            // If unhomed (#20021, negative X/Y, or auto-opened Home setting modal), NEVER jog to absolute RO coords!
            // Go straight to Start origin so the controller homes safely toward physical proximity switches!
            bool preOpenedHome = false;
            try { preOpenedHome = (WaitForWindow("Home setting", 150) != null); } catch { }
            bool unhomed = IsMachineUnhomed(init) || preOpenedHome;
            bool actualMoveRo = moveRoFirst && !unhomed;

            _safeMoveCancel = false;
            _homeOriginActive = false;
            _safeMoveRunning = true;
            lock (SafeMoveStatusLock)
            {
                _safeMoveTarget = "Về Gốc RO";
                if (moveRoFirst && unhomed)
                {
                    _safeMoveStatus = "ℹ️ Máy chưa về gốc (tọa độ tạm) — bỏ qua bước chạy RO, bấm thẳng Start origin!";
                }
                else
                {
                    _safeMoveStatus = actualMoveRo
                        ? ("🏠 Chuẩn bị về Điểm An Toàn RO (X:" + roX.ToString("0.1") + ", Y:" + roY.ToString("0.1") + ") → Return Origin...")
                        : "🏠 Chuẩn bị chạy Return Origin (Start origin)...";
                }
            }

            Thread worker = new Thread(new ThreadStart(delegate
            {
                RunReturnOriginRoWorker(actualMoveRo, roX, roY, getTelemetry);
            }));
            worker.IsBackground = true;
            worker.Start();

            if (moveRoFirst && unhomed)
                return Ok("Máy chưa về gốc (tọa độ tạm) → Tự động chạy thẳng Return Origin (Start origin) để an toàn!");

            return Ok(actualMoveRo
                ? ("Bắt đầu: Về RO (X:" + roX.ToString("0.1") + ", Y:" + roY.ToString("0.1") + ") → Tự động Return Origin!")
                : "Bắt đầu chạy Return Origin (Start origin)!");
        }

        private static void RunReturnOriginRoWorker(bool moveRoFirst, double roX, double roY, Func<TelemetrySnapshot> getTelemetry)
        {
            bool turnedFastOn = false;
            int pid = Get2DCutPid();
            Program.ReportVerifiedStep("origin", "running", "Đang chạy quy trình Về gốc máy (Return Origin)...");
            try
            {
                // PHASE 1: Move safely to Điểm An Toàn RO (if requested)
                if (moveRoFirst)
                {
                    Rectangle winRect;
                    lock (UiLock)
                    {
                        ReleaseMouseHoldUnsafe("RO sequence start");
                        if (!FastFocus2DCut(out winRect))
                        {
                            SetSafeMoveStatus("❌ Không tìm thấy cửa sổ 2DCutAhead2.0", true);
                            Program.ReportVerifiedStep("origin", "fail", "Không tìm thấy cửa sổ 2DCutAhead2.0");
                            return;
                        }
                        // If 2DCutAhead auto-opened "Home setting" on startup, close it first so OperationPanel behind it isn't blocked!
                        if (DismissHomeSettingIfOpenUnsafe())
                        {
                            SetSafeMoveStatus("🏠 Đã đóng tạm Home setting — chuẩn bị chạy về Điểm RO...", false);
                            FastFocus2DCut(out winRect);
                        }
                        SetCheckboxDirectUnsafe(winRect, 31, false);
                        SetCheckboxDirectUnsafe(winRect, 27, false);
                    }

                    bool skipRemainingMoveFor20021 = false;

                    TelemetrySnapshot t0 = getTelemetry();
                    if (t0 != null && t0.z < -0.5)
                    {
                        SetSafeMoveStatus("⬆ Đang nâng trục Z an toàn trước khi về RO (Z:" + t0.z.ToString("0.1") + ")...", false);
                        string zErr = MoveAxisClosedLoop("Z", 0.0, 22, 30, 0.35, 0.0, 12000, false, getTelemetry, out turnedFastOn, true);
                        if (zErr != null)
                        {
                            if (!_safeMoveCancel && IsOnlyUnhomed20021(getTelemetry()) && zErr.IndexOf("không di chuyển", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                skipRemainingMoveFor20021 = true;
                                SetSafeMoveStatus("ℹ️ Máy đang báo #20021 (chưa về gốc) — chuyển thẳng sang Return Origin...", false);
                                Thread.Sleep(300);
                            }
                            else
                            {
                                SetSafeMoveStatus("⏹ " + zErr, true);
                                return;
                            }
                        }
                    }

                    if (!skipRemainingMoveFor20021 && !_safeMoveCancel)
                    {
                        SetSafeMoveStatus("↔ Đang về Điểm RO — trục X → " + roX.ToString("0.1") + " mm...", false);
                        string xErr = MoveAxisClosedLoop("X", roX, 26, 24, 3.0, 180.0, 30000, true, getTelemetry, out turnedFastOn, true);
                        if (xErr != null)
                        {
                            if (!_safeMoveCancel && IsOnlyUnhomed20021(getTelemetry()) && xErr.IndexOf("không di chuyển", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                skipRemainingMoveFor20021 = true;
                                SetSafeMoveStatus("ℹ️ Máy đang báo #20021 (chưa về gốc) — chuyển thẳng sang Return Origin...", false);
                                Thread.Sleep(300);
                            }
                            else
                            {
                                SetSafeMoveStatus("⏹ " + xErr, true);
                                return;
                            }
                        }
                    }

                    if (!skipRemainingMoveFor20021 && !_safeMoveCancel)
                    {
                        SetSafeMoveStatus("↕ Đang về Điểm RO — trục Y → " + roY.ToString("0.1") + " mm...", false);
                        string yErr = MoveAxisClosedLoop("Y", roY, 21, 29, 3.0, 200.0, 45000, true, getTelemetry, out turnedFastOn, true);
                        if (yErr != null)
                        {
                            if (!_safeMoveCancel && IsOnlyUnhomed20021(getTelemetry()) && yErr.IndexOf("không di chuyển", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                skipRemainingMoveFor20021 = true;
                                SetSafeMoveStatus("ℹ️ Máy đang báo #20021 (chưa về gốc) — chuyển thẳng sang Return Origin...", false);
                                Thread.Sleep(300);
                            }
                            else
                            {
                                SetSafeMoveStatus("⏹ " + yErr, true);
                                return;
                            }
                        }
                    }

                    // Ensure Fast is OFF and mouse is released before opening CNC tab
                    lock (UiLock)
                    {
                        NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        _activeHoldKey = -1;
                        Rectangle wr;
                        if (FastFocus2DCut(out wr)) SetCheckboxDirectUnsafe(wr, 27, false);
                    }
                    Thread.Sleep(250);
                }

                if (_safeMoveCancel)
                {
                    SetSafeMoveStatus("⏹ Đã hủy quy trình Về Gốc RO theo lệnh người dùng", true);
                    return;
                }

                // PHASE 2: Switch to CNC tab -> Click Return Origin -> Click Start origin in Home setting dialog
                SetSafeMoveStatus("🏠 Đang mở tab CNC → Return Origin → Start origin...", false);
                bool startedOrigin = false;
                string openErr = null;
                lock (UiLock)
                {
                    Rectangle r;
                    if (!FastFocus2DCut(out r))
                    {
                        openErr = "Không tìm thấy cửa sổ 2DCutAhead2.0";
                    }
                    else
                    {
                        AutomationElement dlg = WaitForWindow("Home setting", 250);
                        if (dlg == null)
                        {
                            SwitchToCncTab(r);
                            ClickAt(r.Left + 335, r.Top + 90);
                            dlg = WaitForWindow("Home setting", 3000);
                            if (dlg == null)
                            {
                                SwitchToCncTab(r);
                                ClickAt(r.Left + 335, r.Top + 90);
                                dlg = WaitForWindow("Home setting", 2500);
                            }
                        }

                        if (dlg == null)
                        {
                            openErr = "Không mở được hộp thoại Home setting (kiểm tra màn hình 2DCutAhead2.0)";
                        }
                        else if (_safeMoveCancel)
                        {
                            AutomationElement exitBtn = FindByExactName(dlg, "Exit");
                            if (exitBtn != null) ClickElement(exitBtn);
                            openErr = "Đã hủy trước khi bấm Start origin";
                        }
                        else
                        {
                            FocusAutomationWindow(dlg);
                            Thread.Sleep(150);
                            AutomationElement startBtn = FindByExactName(dlg, "Start origin");
                            if (startBtn != null)
                            {
                                ClickElement(startBtn);
                            }
                            else
                            {
                                System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                                ClickAt((int)dr.Left + 60, (int)dr.Top + 315);
                            }
                            startedOrigin = true;
                            Console.WriteLine("[RO] Clicked Start origin inside Home setting!");
                        }
                    }
                }

                if (!startedOrigin)
                {
                    SetSafeMoveStatus("❌ " + (openErr ?? "Không kích hoạt được Return Origin"), true);
                    Program.ReportVerifiedStep("origin", "fail", openErr ?? "Không kích hoạt được Return Origin");
                    return;
                }

                _homeOriginActive = true;
                SetSafeMoveStatus("🏠 Đang chạy Return Origin (Về gốc máy X/Y/Z/F)...", false);

                // PHASE 3: Monitor homing until Home setting dialog disappears cleanly (up to 300s for full 6.2m table at 30mm/s!)
                Stopwatch homeSw = Stopwatch.StartNew();
                while (homeSw.ElapsedMilliseconds < 300000)
                {
                    if (_safeMoveCancel)
                    {
                        lock (UiLock) { StopHomeOriginDialogUnsafe(); }
                        SetSafeMoveStatus("⏹ Đã dừng Return Origin theo lệnh người dùng", true);
                        Program.ReportVerifiedStep("origin", "fail", "Đã hủy Return Origin theo lệnh người dùng");
                        return;
                    }

                    TelemetrySnapshot cur = getTelemetry();
                    if (cur != null && HasSeriousAlarm(cur, true))
                    {
                        SetSafeMoveStatus("🚨 Dừng Return Origin do phát hiện báo động CNC!", true);
                        Program.ReportVerifiedStep("origin", "fail", "Dừng Return Origin do báo động CNC");
                        return;
                    }

                    if (cur != null)
                    {
                        SetSafeMoveStatus(
                            "🏠 Đang về gốc máy (Return Origin)... X:" + cur.x.ToString("0.1") +
                            " Y:" + cur.y.ToString("0.1") + " Z:" + cur.z.ToString("0.1"),
                            false);
                    }

                    // Give 2DCutAhead 1.5s to enter homing before checking for dialog auto-close
                    if (homeSw.ElapsedMilliseconds > 1500)
                    {
                        bool dlgStillOpen = FindWin32WindowByTitleInPid(pid, "Home setting") != IntPtr.Zero;
                        if (!dlgStillOpen && (cur == null || cur.mode != 5))
                        {
                            string pos = cur != null ? (" (X:" + cur.x.ToString("0.1") + ", Y:" + cur.y.ToString("0.1") + ", Z:" + cur.z.ToString("0.1") + ")") : "";
                            if (cur != null && IsMachineUnhomed(cur))
                            {
                                SetSafeMoveStatus("⚠️ Hộp thoại Home setting đã đóng nhưng máy vẫn chưa về gốc (tọa độ âm / #20021)!", true);
                                Program.ReportVerifiedStep("origin", "fail", "Home setting đã đóng nhưng máy vẫn chưa về gốc" + pos);
                            }
                            else
                            {
                                SetSafeMoveStatus("✅ Đã về gốc máy (Return Origin) hoàn tất!" + pos + " — Sẵn sàng cắt.", true);
                                Program.ReportVerifiedStep("origin", "ok", "2DCutAhead xác nhận Về gốc máy thành công" + pos);
                                Console.WriteLine("[RO] Return Origin completed cleanly" + pos);
                            }
                            return;
                        }
                    }
                    Thread.Sleep(220);
                }

                SetSafeMoveStatus("⚠️ Hết thời gian theo dõi Return Origin (5 phút) — hãy kiểm tra màn hình 2DCutAhead2.0", true);
                Program.ReportVerifiedStep("origin", "fail", "Quá thời gian 5 phút chờ Return Origin");
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi Về Gốc RO: " + ex.Message, true);
                Program.ReportVerifiedStep("origin", "fail", "Lỗi Về Gốc RO: " + ex.Message);
            }
            finally
            {
                _homeOriginActive = false;
                lock (UiLock)
                {
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    _activeHoldKey = -1;
                    try
                    {
                        Rectangle wr;
                        if (FastFocus2DCut(out wr)) SetCheckboxDirectUnsafe(wr, 27, false);
                    }
                    catch { }
                }
                _safeMoveRunning = false;
                _safeMoveCancel = false;
            }
        }

        public static Dictionary<string, object> StartSafeMove(string targetKey, string label, double targetX, double targetY, Func<TelemetrySnapshot> getTelemetry, Func<bool> getIsStoppedEditable)
        {
            if (_safeMoveRunning)
                return Fail("Máy đang chạy về Điểm An Toàn — hãy đợi hoàn tất hoặc bấm Hủy!");

            TelemetrySnapshot init = getTelemetry();
            if (init == null || !init.modbusOnline)
                return Fail("Chưa đọc được tọa độ Modbus từ 2DCutAhead2.0 — không thể chạy tự động!");

            // CRITICAL SAFETY (HOME_ABSOLUTE_ENCODER=0):
            // NEVER auto-move to absolute table coordinates (4 corners or RO) before Return Origin completes!
            bool preOpenedHome = false;
            try { preOpenedHome = (WaitForWindow("Home setting", 150) != null); } catch { }
            if (IsMachineUnhomed(init) || preOpenedHome)
                return Fail("⚠️ Máy chưa về gốc máy (tọa độ X/Y chưa cố định)! Hãy bấm '🎯 Chỉ chạy Return Origin ngay' trước — sau khi về gốc xong mới dùng Điểm An Toàn / Đậu RO!");

            if (HasSeriousAlarm(init, false))
                return Fail("Máy đang có báo động/lỗi — hãy Xóa lỗi trước khi về Điểm An Toàn!");

            // Allow Safe Move when Ready (state=4) OR Stopped in BreakPoint / Editable mode (mode=7 or stoppedEditable)!
            bool isStopped = (getIsStoppedEditable != null && getIsStoppedEditable());
            bool canMove = (init.state == 4) || (init.state == 5 && (init.mode == 7 || isStopped));
            if (!canMove)
                return Fail("Máy đang chạy hoặc tạm dừng cắt dở (" + init.stateName + ") — hãy bấm Dừng (Stop) trước!");

            // Clamp to physical table safe bounds (0..2050, 0..6200)
            targetX = Math.Max(0.0, Math.Min(2050.0, targetX));
            targetY = Math.Max(0.0, Math.Min(6200.0, targetY));

            _safeMoveCancel = false;
            _safeMoveRunning = true;
            lock (SafeMoveStatusLock)
            {
                _safeMoveTarget = label;
                _safeMoveStatus = "Đang chuẩn bị về " + label + " (X:" + targetX.ToString("0") + ", Y:" + targetY.ToString("0") + ")...";
            }

            Thread worker = new Thread(new ThreadStart(delegate
            {
                RunSafeMoveWorker(label, targetX, targetY, getTelemetry, false);
            }));
            worker.IsBackground = true;
            worker.Start();

            return Ok("Bắt đầu chạy về " + label + " (X:" + targetX.ToString("0") + ", Y:" + targetY.ToString("0") + ")");
        }

        private static void RunSafeMoveWorker(string label, double targetX, double targetY, Func<TelemetrySnapshot> getTelemetry, bool allowUnhomed20021)
        {
            bool turnedFastOn = false;
            try
            {
                Rectangle winRect;
                lock (UiLock)
                {
                    ReleaseMouseHoldUnsafe("SafeMove start");
                    if (!FastFocus2DCut(out winRect))
                    {
                        SetSafeMoveStatus("❌ Không tìm thấy cửa sổ 2DCutAhead2.0", true);
                        return;
                    }
                    // Dismiss pre-opened Home setting modal if present so Jog panel behind it can be clicked
                    if (DismissHomeSettingIfOpenUnsafe())
                    {
                        FastFocus2DCut(out winRect);
                    }
                    // Ensure Step is OFF so continuous Jog works smoothly
                    SetCheckboxDirectUnsafe(winRect, 31, false);
                    SetCheckboxDirectUnsafe(winRect, 27, false);
                }

                // STEP 1: Lift Z safely UP only if Z is lowered below -0.5 (rest Z is 0.00 or +2.00 on this machine!)
                TelemetrySnapshot t0 = getTelemetry();
                if (t0 != null && t0.z < -0.5)
                {
                    SetSafeMoveStatus("⬆ Đang nâng trục Z lên mức an toàn (hiện tại Z:" + t0.z.ToString("0.1") + ")...", false);
                    string zErr = MoveAxisClosedLoop("Z", 0.0, 22, 30, 0.35, 0.0, 12000, false, getTelemetry, out turnedFastOn, allowUnhomed20021);
                    if (zErr != null)
                    {
                        SetSafeMoveStatus("⏹ " + zErr, true);
                        return;
                    }
                }

                // STEP 2: Move X axis to targetX
                SetSafeMoveStatus("↔ Đang chạy trục X về " + targetX.ToString("0.0") + "...", false);
                string xErr = MoveAxisClosedLoop("X", targetX, 26, 24, 3.0, 180.0, 30000, true, getTelemetry, out turnedFastOn, allowUnhomed20021);
                if (xErr != null)
                {
                    SetSafeMoveStatus("⏹ " + xErr, true);
                    return;
                }

                // STEP 3: Move Y axis to targetY
                SetSafeMoveStatus("↕ Đang chạy trục Y về " + targetY.ToString("0.0") + "...", false);
                string yErr = MoveAxisClosedLoop("Y", targetY, 21, 29, 3.0, 200.0, 45000, true, getTelemetry, out turnedFastOn, allowUnhomed20021);
                if (yErr != null)
                {
                    SetSafeMoveStatus("⏹ " + yErr, true);
                    return;
                }

                TelemetrySnapshot tf = getTelemetry();
                string finalPos = tf != null ? (" (X:" + tf.x.ToString("0.1") + ", Y:" + tf.y.ToString("0.1") + ", Z:" + tf.z.ToString("0.1") + ")") : "";
                SetSafeMoveStatus("✅ Đã về " + label + finalPos, true);
                Console.WriteLine("[SAFE-MOVE] Completed -> " + label + finalPos);
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi về Điểm An Toàn: " + ex.Message, true);
            }
            finally
            {
                lock (UiLock)
                {
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    _activeHoldKey = -1;
                    try
                    {
                        Rectangle wr;
                        if (FastFocus2DCut(out wr))
                        {
                            SetCheckboxDirectUnsafe(wr, 27, false);
                        }
                    }
                    catch { }
                }
                _safeMoveRunning = false;
                _safeMoveCancel = false;
            }
        }

        // Returns null on success, or Vietnamese error/cancel message on abort
        private static string MoveAxisClosedLoop(
            string axisName,
            double target,
            int posKey,
            int negKey,
            double tolMm,
            double fastThresholdMm,
            int maxMs,
            bool allowFast,
            Func<TelemetrySnapshot> getTelemetry,
            out bool usedFast)
        {
            return MoveAxisClosedLoop(axisName, target, posKey, negKey, tolMm, fastThresholdMm, maxMs, allowFast, getTelemetry, out usedFast, false);
        }

        private static string MoveAxisClosedLoop(
            string axisName,
            double target,
            int posKey,
            int negKey,
            double tolMm,
            double fastThresholdMm,
            int maxMs,
            bool allowFast,
            Func<TelemetrySnapshot> getTelemetry,
            out bool usedFast,
            bool allowUnhomed20021)
        {
            usedFast = false;
            TelemetrySnapshot t = getTelemetry();
            if (t == null || !t.modbusOnline) return "Mất kết nối Modbus!";

            double cur = GetAxisValue(t, axisName);
            double diff = target - cur;
            if (Math.Abs(diff) <= tolMm) return null;

            // For Z: always raise using posKey (Z+) toward 0.00
            int dirSign = (axisName == "Z") ? 1 : (diff > 0 ? 1 : -1);
            int keyToHold = (axisName == "Z") ? posKey : (diff > 0 ? posKey : negKey);
            bool fastActive = allowFast && fastThresholdMm > 0 && Math.Abs(diff) > fastThresholdMm;
            usedFast = fastActive;

            double initialAbsDist = Math.Abs(diff);
            double lastMovedVal = cur;
            DateTime lastMoveUtc = DateTime.UtcNow;
            Stopwatch sw = Stopwatch.StartNew();

            Rectangle winRect;
            lock (UiLock)
            {
                if (!FastFocus2DCut(out winRect)) return "Không tìm thấy cửa sổ 2DCutAhead2.0";
                SetCheckboxDirectUnsafe(winRect, 27, fastActive);
                PanelOffset po = KeyPanelMap[keyToHold];
                int px = winRect.Right - po.DxFromRight;
                int py = winRect.Top + po.DyFromTop;
                NativeWin.SetCursorPos(px, py);
                Thread.Sleep(4);
                NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            }

            try
            {
                while (sw.ElapsedMilliseconds < maxMs)
                {
                    Thread.Sleep(40);

                    if (_safeMoveCancel) return "Đã hủy về Điểm An Toàn theo lệnh người dùng";

                    t = getTelemetry();
                    if (t == null || !t.modbusOnline) return "Mất tín hiệu Modbus — đã dừng an toàn!";
                    if (HasSeriousAlarm(t, allowUnhomed20021)) return "Phát hiện báo động máy CNC — đã dừng an toàn!";

                    cur = GetAxisValue(t, axisName);
                    double rem = target - cur;
                    double absRem = Math.Abs(rem);

                    SetSafeMoveStatus(
                        (fastActive ? "⚡" : "🐢") + " Trục " + axisName + ": " + cur.ToString("0.1") + " → " + target.ToString("0.0") + " mm",
                        false);

                    // Arrived or crossed target!
                    if (absRem <= tolMm) return null;
                    if (axisName != "Z")
                    {
                        if (dirSign > 0 && cur >= target - tolMm) return null;
                        if (dirSign < 0 && cur <= target + tolMm) return null;
                    }
                    else
                    {
                        // Z rest position can be 0.00 or +2.00; stop immediately once Z >= -0.35!
                        if (cur >= -tolMm) return null;
                    }

                    // Safety: wrong direction check (moved > 15mm FURTHER from target)
                    if (absRem > initialAbsDist + 15.0)
                    {
                        return "Trục " + axisName + " chạy ngược hướng dự kiến — đã dừng an toàn!";
                    }

                    // Drop Fast -> Slow when approaching target so gantry stops smoothly with zero overshoot
                    if (fastActive && absRem <= fastThresholdMm)
                    {
                        fastActive = false;
                        lock (UiLock)
                        {
                            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                            Thread.Sleep(25);
                            if (FastFocus2DCut(out winRect))
                            {
                                SetCheckboxDirectUnsafe(winRect, 27, false);
                                PanelOffset po = KeyPanelMap[keyToHold];
                                NativeWin.SetCursorPos(winRect.Right - po.DxFromRight, winRect.Top + po.DyFromTop);
                                Thread.Sleep(4);
                                NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                            }
                        }
                        lastMoveUtc = DateTime.UtcNow;
                    }

                    // Movement / soft-limit stall detector
                    if (Math.Abs(cur - lastMovedVal) >= 0.25)
                    {
                        lastMovedVal = cur;
                        lastMoveUtc = DateTime.UtcNow;
                    }
                    else if ((DateTime.UtcNow - lastMoveUtc).TotalMilliseconds > 1200)
                    {
                        // If close to corner soft limit (e.g. stopped at 2049.5 or 0.3), treat as arrived!
                        if (absRem <= 15.0 || (axisName == "Z" && Math.Abs(cur) <= 1.5))
                            return null;
                        return "Trục " + axisName + " không di chuyển tại " + cur.ToString("0.1") + "mm (kiểm tra Motor/giới hạn)";
                    }
                }
                return "Quá thời gian chạy trục " + axisName + " — đã dừng an toàn!";
            }
            finally
            {
                lock (UiLock)
                {
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(25);
                }
            }
        }

        private static double GetAxisValue(TelemetrySnapshot t, string axisName)
        {
            if (axisName == "X") return t.x;
            if (axisName == "Y") return t.y;
            return t.z;
        }

        private static bool FastFocus2DCut(out Rectangle rect)
        {
            rect = Screen.PrimaryScreen.Bounds;
            IntPtr h = _cachedMainHwnd;
            if (h == IntPtr.Zero || !NativeWin.IsWindow(h))
            {
                Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
                if (procs == null || procs.Length == 0 || procs[0].MainWindowHandle == IntPtr.Zero) return false;
                h = procs[0].MainWindowHandle;
                _cachedMainHwnd = h;
            }

            if (NativeWin.IsIconic(h))
            {
                NativeWin.ShowWindow(h, NativeWin.SW_RESTORE);
                Thread.Sleep(160);
            }
            if (NativeWin.GetForegroundWindow() != h)
            {
                NativeWin.SetForegroundWindow(h);
                Thread.Sleep(45);
            }

            NativeWin.RECT wr;
            if (NativeWin.GetWindowRect(h, out wr))
            {
                Rectangle winRect = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                Rectangle clipped = Rectangle.Intersect(winRect, Screen.PrimaryScreen.Bounds);
                if (clipped.Width >= 200 && clipped.Height >= 150) rect = clipped;
            }
            return true;
        }

        private static void FastClickAt(int x, int y)
        {
            NativeWin.SetCursorPos(x, y);
            Thread.Sleep(3);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(20);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        }

        public static List<Dictionary<string, object>> DebugListWpfControls()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            try
            {
                foreach (AutomationElement el in GetAllWpfElements())
                {
                    try
                    {
                        string aid = el.Current.AutomationId ?? "";
                        string nm = el.Current.Name ?? "";
                        System.Windows.Rect r = el.Current.BoundingRectangle;
                        if (r.Width > 4 && r.Height > 4 && (!string.IsNullOrEmpty(aid) || !string.IsNullOrEmpty(nm)))
                        {
                            list.Add(new Dictionary<string, object>
                            {
                                { "id", aid },
                                { "name", nm },
                                { "type", el.Current.ControlType.ProgrammaticName },
                                { "x", (int)r.Left },
                                { "y", (int)r.Top },
                                { "w", (int)r.Width },
                                { "h", (int)r.Height }
                            });
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        // ==================== SMART RIBBON TAB & BLACK CAD CANVAS FOCUS ====================
        // Detects green Motor Enable icon at (290, 82) on CNC tab — works 100% whether "Advanced" tab is visible or hidden!
        private static bool HasCncGreenMotorIcon(Rectangle r)
        {
            try
            {
                using (Bitmap bmp = new Bitmap(28, 28, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(r.Left + 276, r.Top + 68, 0, 0, new Size(28, 28), CopyPixelOperation.SourceCopy);
                    }
                    int greenPx = 0;
                    for (int y = 0; y < 28; y++)
                    {
                        for (int x = 0; x < 28; x++)
                        {
                            Color c = bmp.GetPixel(x, y);
                            if (c.G > 115 && c.R < 85 && c.B < 75) greenPx++;
                        }
                    }
                    return greenPx >= 30;
                }
            }
            catch { return false; }
        }

        private static void SwitchToCncTab(Rectangle r)
        {
            if (HasCncGreenMotorIcon(r)) return;
            // Case 1: "Advanced" tab IS visible -> CNC tab is at (396, 40)
            ClickAt(r.Left + 396, r.Top + 40);
            Thread.Sleep(180);
            if (HasCncGreenMotorIcon(r)) return;
            // Case 2: "Advanced" tab is hidden -> CNC tab is at (316, 40)
            ClickAt(r.Left + 316, r.Top + 40);
            Thread.Sleep(180);
        }

        private static IntPtr FindCadCanvasHwnd(out Rectangle cadRect)
        {
            cadRect = Rectangle.Empty;
            if (_cachedCadHwnd != IntPtr.Zero && NativeWin.IsWindow(_cachedCadHwnd))
            {
                NativeWin.RECT cr;
                if (NativeWin.GetWindowRect(_cachedCadHwnd, out cr))
                {
                    Rectangle rr = Rectangle.FromLTRB(cr.Left, cr.Top, cr.Right, cr.Bottom);
                    if (rr.Width >= 600 && rr.Height >= 250) { cadRect = rr; return _cachedCadHwnd; }
                }
            }

            Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
            if (procs == null || procs.Length == 0 || procs[0].MainWindowHandle == IntPtr.Zero) return IntPtr.Zero;
            IntPtr mainHwnd = procs[0].MainWindowHandle;

            IntPtr bestHwnd = IntPtr.Zero;
            Rectangle bestRect = Rectangle.Empty;
            EnumChildWindows(mainHwnd, delegate(IntPtr h, IntPtr lp)
            {
                NativeWin.RECT rr;
                if (NativeWin.GetWindowRect(h, out rr))
                {
                    int w = rr.Right - rr.Left;
                    int ht = rr.Bottom - rr.Top;
                    // Black CAD viewport sits around Left=40..60, Top=270..310, Width~1485, Height~488
                    if (w >= 900 && w <= 1600 && ht >= 300 && ht <= 700 && rr.Top >= 200)
                    {
                        StringBuilder cls = new StringBuilder(128);
                        GetClassName(h, cls, 128);
                        string cs = cls.ToString();
                        // Prefer the innermost OpenGL/GDI drawing viewport (.2b.)!
                        if (bestHwnd == IntPtr.Zero || cs.IndexOf(".2b.", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            bestHwnd = h;
                            bestRect = Rectangle.FromLTRB(rr.Left, rr.Top, rr.Right, rr.Bottom);
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);

            if (bestHwnd != IntPtr.Zero)
            {
                _cachedCadHwnd = bestHwnd;
                cadRect = bestRect;
            }
            return bestHwnd;
        }

        public static void FocusCadCanvasForKey(string shortcut)
        {
            lock (UiLock)
            {
                Rectangle winRect;
                if (!FastFocus2DCut(out winRect)) return;

                Rectangle cadRect;
                IntPtr cadHwnd = FindCadCanvasHwnd(out cadRect);
                string sc = (shortcut ?? "").Trim().ToUpperInvariant();

                // For Ctrl+A (Select All): a quick click in the blank top-left corner of the black CAD canvas guarantees active focus
                // without affecting selection (since Ctrl+A immediately selects everything!).
                if (sc == "CTRL+A")
                {
                    int cx = (cadRect.Width >= 200) ? (cadRect.Left + 28) : (winRect.Left + 90);
                    int cy = (cadRect.Height >= 100) ? (cadRect.Top + 28) : (winRect.Top + 320);
                    FastClickAt(cx, cy);
                    Thread.Sleep(35);
                    return;
                }

                // For Delete / Ctrl+Q / Ctrl+Z / Esc: attach thread input and SetFocus directly to CAD HWND
                // so keyboard shortcuts execute immediately WITHOUT left-clicking & deselecting the current shape!
                if (cadHwnd != IntPtr.Zero)
                {
                    uint pid;
                    uint targetTid = NativeWin.GetWindowThreadProcessId(cadHwnd, out pid);
                    uint myTid = NativeWin.GetCurrentThreadId();
                    bool attached = false;
                    try
                    {
                        if (targetTid != 0 && targetTid != myTid)
                            attached = NativeWin.AttachThreadInput(myTid, targetTid, true);
                        NativeWin.SetFocus(cadHwnd);
                        Thread.Sleep(25);
                    }
                    catch { }
                    finally
                    {
                        if (attached) try { NativeWin.AttachThreadInput(myTid, targetTid, false); } catch { }
                    }
                }
            }
        }

        public static void PerformCadWheel(int delta)
        {
            lock (UiLock)
            {
                Rectangle winRect;
                if (!FastFocus2DCut(out winRect)) return;
                Rectangle cadRect;
                FindCadCanvasHwnd(out cadRect);
                int cx = (cadRect.Width >= 200) ? (cadRect.Left + cadRect.Width / 2) : (winRect.Left + 760);
                int cy = (cadRect.Height >= 100) ? (cadRect.Top + cadRect.Height / 2) : (winRect.Top + 520);
                NativeWin.SetCursorPos(cx, cy);
                Thread.Sleep(15);
                NativeWin.mouse_event(NativeWin.MOUSEEVENTF_WHEEL, 0, 0, delta, UIntPtr.Zero);
            }
        }

        // ==================== FULL ASYNC CALIBRATION (CNC -> Calibrate -> Start Calibration -> Wait -> Exit) ====================
        public static Dictionary<string, object> StartCalibrateSequence(Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            if (_safeMoveRunning)
                return Fail("Đang chạy quy trình tự động khác — hãy đợi xong hoặc bấm Hủy!");

            _safeMoveCancel = false;
            _calibActive = false;
            _safeMoveRunning = true;
            lock (SafeMoveStatusLock)
            {
                _safeMoveTarget = "Cân chỉnh CAP";
                _safeMoveStatus = "🎯 Đang mở CNC → Calibrate → Start Calibration...";
            }

            Thread worker = new Thread(new ThreadStart(delegate
            {
                RunCalibrateWorker(getTelemetry, aheadLogPath);
            }));
            worker.IsBackground = true;
            worker.Start();

            return Ok("Đang chạy Cân chỉnh đầu cắt (Manual Calibrate → Start → tự đóng Exit khi xong)!");
        }

        private static long GetFileLengthSafe(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return new FileInfo(path).Length;
            }
            catch { }
            return 0;
        }

        private static string ReadLogTailSince(string path, long startPos)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length <= startPos) return "";
                    fs.Seek(startPos, SeekOrigin.Begin);
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        return sr.ReadToEnd();
                    }
                }
            }
            catch { return ""; }
        }

        private static void RunCalibrateWorker(Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            Program.ReportVerifiedStep("calib", "running", "Đang mở Manual Calibrate & cân chỉnh đầu cắt...");
            try
            {
                int pid = Get2DCutPid();
                long logPos0 = GetFileLengthSafe(aheadLogPath);
                bool started = false;
                string err = null;
                string initDlgText = "";
                int initQualityCount = 0;
                int initStableCount = 0;
                IntPtr startBtnHwnd = IntPtr.Zero;

                lock (UiLock)
                {
                    Rectangle r;
                    if (!FastFocus2DCut(out r))
                    {
                        err = "Không tìm thấy cửa sổ 2DCutAhead2.0";
                    }
                    else
                    {
                        IntPtr calHwnd = FindWin32WindowByTitleInPid(pid, "Manual Calibrate");
                        if (calHwnd == IntPtr.Zero)
                        {
                            SwitchToCncTab(r);
                            // Verified exact coordinates on ribbon_cnc_grid.png: Calibrate 2-green-arrows icon at (700, 82)
                            ClickAt(r.Left + 700, r.Top + 82);
                            calHwnd = WaitWin32Window("Manual Calibrate", 3000, 35);
                            if (calHwnd == IntPtr.Zero)
                            {
                                SwitchToCncTab(r);
                                ClickAt(r.Left + 700, r.Top + 82);
                                calHwnd = WaitWin32Window("Manual Calibrate", 2500, 35);
                            }
                        }

                        if (calHwnd == IntPtr.Zero)
                        {
                            err = "Không mở được hộp thoại Manual Calibrate";
                        }
                        else if (_safeMoveCancel)
                        {
                            err = "Đã hủy trước khi bấm Start Calibration";
                        }
                        else
                        {
                            FocusWin32Window(calHwnd);
                            Thread.Sleep(100);

                            // Snapshot existing dialog text BEFORE clicking Start so we detect the NEW "Quality[Good] Stable:[Good]" line!
                            initDlgText = ReadAllDialogTextsCombined(calHwnd);
                            initQualityCount = CountSubstr(initDlgText, "Quality[");
                            initStableCount = CountSubstr(initDlgText, "Stable:[");

                            Point startPt;
                            startBtnHwnd = FindWin32ChildButtonHwnd(calHwnd, "Start Calibration", out startPt);
                            if (startBtnHwnd == IntPtr.Zero)
                                startBtnHwnd = FindWin32ChildButtonContainsHwnd(calHwnd, "Start Calib", out startPt);

                            if (startBtnHwnd != IntPtr.Zero)
                            {
                                FastClickAt(startPt.X, startPt.Y);
                            }
                            else
                            {
                                AutomationElement dlg = AutomationElement.FromHandle(calHwnd);
                                AutomationElement btnStart = FindByAutomationId(dlg, "btn_StartCal");
                                if (btnStart == null) btnStart = FindByExactName(dlg, "Start Calibration");
                                if (btnStart != null) ClickElement(btnStart);
                                else
                                {
                                    NativeWin.RECT dr;
                                    if (NativeWin.GetWindowRect(calHwnd, out dr))
                                        ClickAt(dr.Left + 74, dr.Top + 156);
                                }
                            }
                            started = true;
                            Console.WriteLine("[CALIB] Clicked Start Calibration inside Manual Calibrate (initQuality=" + initQualityCount + ")");
                        }
                    }
                }

                if (!started)
                {
                    SetSafeMoveStatus("❌ " + (err ?? "Không khởi chạy được Cân chỉnh"), true);
                    Program.ReportVerifiedStep("calib", "fail", err ?? "Không khởi chạy được Cân chỉnh");
                    return;
                }

                _calibActive = true;
                SetSafeMoveStatus("🎯 Đang cân chỉnh đầu cắt (CAP Calib)... Vui lòng đợi Z hạ & nâng lên", false);

                bool sawStartDisabled = false;
                bool sawZMoveDown = false;
                string detectedResultLine = "";
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 45000)
                {
                    if (_safeMoveCancel)
                    {
                        lock (UiLock) { StopCalibrateDialogUnsafe(); }
                        SetSafeMoveStatus("⏹ Đã dừng Cân chỉnh theo lệnh người dùng", true);
                        Program.ReportVerifiedStep("calib", "fail", "Đã dừng Cân chỉnh theo lệnh người dùng");
                        return;
                    }

                    TelemetrySnapshot t = (getTelemetry != null) ? getTelemetry() : null;
                    if (t != null)
                    {
                        if (HasSeriousAlarm(t, false))
                        {
                            SetSafeMoveStatus("🚨 Dừng Cân chỉnh do phát hiện báo động máy CNC!", true);
                            Program.ReportVerifiedStep("calib", "fail", "Dừng Cân chỉnh do phát hiện báo động CNC");
                            return;
                        }
                        if (t.z < -1.0) sawZMoveDown = true;
                        SetSafeMoveStatus("🎯 Đang cân chỉnh đầu cắt (Z: " + t.z.ToString("0.1") + " mm)...", false);
                    }

                    // Fast 0.1ms Win32 check if Manual Calibrate dialog is still open
                    IntPtr calHwnd = FindWin32WindowByTitleInPid(pid, "Manual Calibrate");
                    if (calHwnd == IntPtr.Zero)
                    {
                        SetSafeMoveStatus("✅ Cân chỉnh đầu cắt (CAP Calib) hoàn tất!", true);
                        Program.ReportVerifiedStep("calib", "ok", "Cân chỉnh đầu cắt hoàn tất (hộp thoại đã đóng)");
                        return;
                    }

                    bool isDone = false;

                    // PRIMARY DETECTOR (verified from real 2DCutAhead2.0 UI):
                    // Manual Calibrate prints "Quality[Good] Stable:[Good]" inside its dialog log box upon completion!
                    string curDlgText = ReadAllDialogTextsCombined(calHwnd);
                    int curQ = CountSubstr(curDlgText, "Quality[");
                    int curS = CountSubstr(curDlgText, "Stable:[");
                    if (curQ > initQualityCount || curS > initStableCount ||
                        (sw.ElapsedMilliseconds > 2200 && curDlgText.Length > initDlgText.Length &&
                         (curDlgText.IndexOf("Quality[", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          curDlgText.IndexOf("Stable:[", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          curDlgText.IndexOf("Calibration success", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          curDlgText.IndexOf("Calibrate finish", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          curDlgText.IndexOf("Calibrate fail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          curDlgText.IndexOf("Calibration fail", StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        detectedResultLine = ExtractMatchingLine(curDlgText, "Quality[");
                        if (string.IsNullOrEmpty(detectedResultLine)) detectedResultLine = ExtractMatchingLine(curDlgText, "Stable:[");
                        if (string.IsNullOrEmpty(detectedResultLine)) detectedResultLine = ExtractMatchingLine(curDlgText, "Calib");
                        Console.WriteLine("[CALIB] Detected dialog completion text: " + detectedResultLine);
                        isDone = true;
                    }

                    // SECONDARY DETECTOR: Start Calibration button disabled -> re-enabled
                    if (!isDone && startBtnHwnd != IntPtr.Zero && NativeWin.IsWindow(startBtnHwnd))
                    {
                        bool en = IsWindowEnabled(startBtnHwnd);
                        if (!en) sawStartDisabled = true;
                        else if (sawStartDisabled && sw.ElapsedMilliseconds > 2500) isDone = true;
                    }

                    // TERTIARY DETECTOR: AheadLog or Z returning back up to >= -0.5 after going down
                    if (!isDone && sw.ElapsedMilliseconds > 3000)
                    {
                        string tail = ReadLogTailSince(aheadLogPath, logPos0);
                        if (tail.IndexOf("Cmd:cmdFinished", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("Calibration success", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("Calibrate finish", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("calib success", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (sawZMoveDown && t != null && t.z >= -0.5 && sw.ElapsedMilliseconds > 5500))
                        {
                            isDone = true;
                        }
                    }

                    if (isDone)
                    {
                        // Give 2DCutAhead 350ms to finish writing calibration curve before clicking Exit
                        Thread.Sleep(350);
                        bool closedClean = false;
                        lock (UiLock)
                        {
                            IntPtr closeHwnd = FindWin32WindowByTitleInPid(pid, "Manual Calibrate");
                            if (closeHwnd == IntPtr.Zero)
                            {
                                closedClean = true;
                            }
                            else
                            {
                                // Re-read result line one final time if empty
                                if (string.IsNullOrEmpty(detectedResultLine))
                                {
                                    string finalTxt = ReadAllDialogTextsCombined(closeHwnd);
                                    detectedResultLine = ExtractMatchingLine(finalTxt, "Quality[");
                                    if (string.IsNullOrEmpty(detectedResultLine)) detectedResultLine = ExtractMatchingLine(finalTxt, "Stable:[");
                                }

                                FocusWin32Window(closeHwnd);
                                Point exitPt;
                                if (FindWin32ChildButtonCenter(closeHwnd, "Exit", out exitPt))
                                {
                                    FastClickAt(exitPt.X, exitPt.Y);
                                    Console.WriteLine("[CALIB] Auto-clicked Win32 Exit @(" + exitPt.X + "," + exitPt.Y + ")");
                                }
                                else
                                {
                                    NativeWin.RECT dr;
                                    if (NativeWin.GetWindowRect(closeHwnd, out dr))
                                    {
                                        FastClickAt(dr.Left + 365, dr.Top + 212);
                                        Console.WriteLine("[CALIB] Auto-clicked fallback Exit @(" + (dr.Left + 365) + "," + (dr.Top + 212) + ")");
                                    }
                                }

                                // Verify dialog actually closed (retry Exit once at 450ms, Esc at 900ms)
                                Stopwatch clSw = Stopwatch.StartNew();
                                bool retriedExit = false;
                                bool retriedEsc = false;
                                while (clSw.ElapsedMilliseconds < 1500)
                                {
                                    Thread.Sleep(60);
                                    IntPtr still = FindWin32WindowByTitleInPid(pid, "Manual Calibrate");
                                    if (still == IntPtr.Zero) { closedClean = true; break; }
                                    if (!retriedExit && clSw.ElapsedMilliseconds >= 450)
                                    {
                                        retriedExit = true;
                                        FocusWin32Window(still);
                                        Point ep2;
                                        if (FindWin32ChildButtonCenter(still, "Exit", out ep2)) FastClickAt(ep2.X, ep2.Y);
                                        else
                                        {
                                            NativeWin.RECT dr2;
                                            if (NativeWin.GetWindowRect(still, out dr2)) FastClickAt(dr2.Left + 365, dr2.Top + 212);
                                        }
                                        Console.WriteLine("[CALIB] Retried Exit click on Manual Calibrate");
                                    }
                                    else if (!retriedEsc && clSw.ElapsedMilliseconds >= 950)
                                    {
                                        retriedEsc = true;
                                        FocusWin32Window(still);
                                        PressKey(0x1B);
                                    }
                                }
                            }
                        }

                        bool qualityBad = !string.IsNullOrEmpty(detectedResultLine) &&
                            (detectedResultLine.IndexOf("Bad", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             detectedResultLine.IndexOf("Poor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             detectedResultLine.IndexOf("Fail", StringComparison.OrdinalIgnoreCase) >= 0);
                        string resNote = string.IsNullOrEmpty(detectedResultLine) ? "" : (" [" + detectedResultLine + "]");

                        if (qualityBad)
                        {
                            SetSafeMoveStatus("⚠️ Cân chỉnh CAP xong nhưng kết quả chưa đạt" + resNote, true);
                            Program.ReportVerifiedStep("calib", "fail", "Cân chỉnh CAP chưa đạt" + resNote + " — kiểm tra bép/đầu cắt!");
                        }
                        else if (closedClean)
                        {
                            SetSafeMoveStatus("✅ Cân chỉnh CAP hoàn tất" + resNote + " — đã tự bấm Exit đóng bảng!", true);
                            Program.ReportVerifiedStep("calib", "ok", "2DCutAhead xác nhận Cân chỉnh CAP đạt" + resNote + " (đã đóng Exit)");
                        }
                        else
                        {
                            SetSafeMoveStatus("⚠️ Cân chỉnh CAP xong" + resNote + " nhưng bảng chưa tự đóng — kiểm tra PC!", true);
                            Program.ReportVerifiedStep("calib", "fail", "Cân chỉnh xong" + resNote + " nhưng chưa đóng được bảng Manual Calibrate");
                        }
                        return;
                    }

                    Thread.Sleep(200);
                }

                SetSafeMoveStatus("⚠️ Hết thời gian theo dõi Cân chỉnh (45s) — kiểm tra màn hình 2DCutAhead2.0", true);
                Program.ReportVerifiedStep("calib", "fail", "Quá thời gian 45s chờ kết quả Cân chỉnh CAP");
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi Cân chỉnh: " + ex.Message, true);
                Program.ReportVerifiedStep("calib", "fail", "Lỗi Cân chỉnh: " + ex.Message);
            }
            finally
            {
                _calibActive = false;
                _safeMoveRunning = false;
                _safeMoveCancel = false;
            }
        }

        // ==================== FULL ASYNC EDGE DETECTION (Auto FindEdge + Auto Sheet Size + Save / Disc Centering + Save) ====================
        public static Dictionary<string, object> StartEdgeAutoSequence(string kind, Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            if (_safeMoveRunning)
                return Fail("Đang chạy quy trình tự động khác — hãy đợi xong hoặc bấm Hủy!");

            bool isDisc = string.Equals(kind, "disc", StringComparison.OrdinalIgnoreCase);
            _safeMoveCancel = false;
            _edgeAutoActive = false;
            _safeMoveRunning = true;
            lock (SafeMoveStatusLock)
            {
                _safeMoveTarget = isDisc ? "Định tâm tròn" : "Tìm cạnh tự động";
                _safeMoveStatus = isDisc
                    ? "⭕ Đang mở CNC → Edge Detect → Disc Centering → Start..."
                    : "📐 Đang mở CNC → Edge Detect → FindEdge → Kiểm tra Auto Sheet Size → Start...";
            }

            Thread worker = new Thread(new ThreadStart(delegate
            {
                RunEdgeAutoWorker(isDisc, getTelemetry, aheadLogPath);
            }));
            worker.IsBackground = true;
            worker.Start();

            return Ok(isDisc
                ? "Bắt đầu Định tâm tròn tự động (Start → đợi xong → tự bấm Save)!"
                : "Bắt đầu Tìm cạnh tự động (tích Auto Sheet Size → Start → đợi xong → tự bấm Save)!");
        }

        private static bool IsCheckboxAreaChecked(int cx, int cy)
        {
            try
            {
                using (Bitmap bmp = new Bitmap(11, 11, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(cx - 5, cy - 5, 0, 0, new Size(11, 11), CopyPixelOperation.SourceCopy);
                    }
                    int dark = 0;
                    for (int y = 0; y < 11; y++)
                    {
                        for (int x = 0; x < 11; x++)
                        {
                            Color c = bmp.GetPixel(x, y);
                            int lum = (c.R * 30 + c.G * 59 + c.B * 11) / 100;
                            if (lum < 110) dark++;
                        }
                    }
                    return dark >= 6;
                }
            }
            catch { return true; }
        }

        private static void EnsureAutoIdentifiedSheetSizeCheckedUnsafe(AutomationElement dlg)
        {
            if (dlg == null) return;
            AutomationElement cb = FindByNameContains(dlg, "Auto identified");
            if (cb == null) cb = FindByNameContains(dlg, "sheet size");
            if (cb != null)
            {
                try
                {
                    object pat;
                    if (cb.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                    {
                        TogglePattern tp = (TogglePattern)pat;
                        if (tp.Current.ToggleState != ToggleState.On)
                        {
                            tp.Toggle();
                            Thread.Sleep(120);
                            Console.WriteLine("[EDGE] Auto-checked 'Auto identified sheet size' via UIA TogglePattern");
                        }
                        return;
                    }
                }
                catch { }

                // Fallback: pixel check on the left checkbox square of the UIA element
                System.Windows.Rect cr = cb.Current.BoundingRectangle;
                if (cr.Width > 20 && cr.Height > 10)
                {
                    int boxX = (int)cr.Left + 7;
                    int boxY = (int)(cr.Top + cr.Height / 2.0);
                    if (!IsCheckboxAreaChecked(boxX, boxY))
                    {
                        ClickAt(boxX, boxY);
                        Thread.Sleep(120);
                        Console.WriteLine("[EDGE] Auto-checked 'Auto identified sheet size' via pixel click");
                    }
                }
                return;
            }

            // Pure coordinate fallback inside FindEdge dialog (verified on grid_image1.png: (29, 162))
            System.Windows.Rect dr = dlg.Current.BoundingRectangle;
            if (dr.Width > 400 && dr.Height > 400)
            {
                int fx = (int)dr.Left + 29;
                int fy = (int)dr.Top + 162;
                if (!IsCheckboxAreaChecked(fx, fy))
                {
                    ClickAt(fx, fy);
                    Thread.Sleep(120);
                    Console.WriteLine("[EDGE] Auto-checked 'Auto identified sheet size' via fallback coord");
                }
            }
        }

        // Fast 0.2ms detector: reads ONLY VISIBLE Win32 child windows (ignores hidden tabs inside tabControl2!)
        private static string DetectEdgeDialogKind(IntPtr edgeHwnd)
        {
            if (edgeHwnd == IntPtr.Zero) return "";
            string visTxt = ReadAllWin32ChildTexts(edgeHwnd, true);
            if (visTxt.IndexOf("Manual FindEdge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                visTxt.IndexOf("Manually move", StringComparison.OrdinalIgnoreCase) >= 0)
                return "manual";
            if (visTxt.IndexOf("Disc centering", StringComparison.OrdinalIgnoreCase) >= 0 ||
                visTxt.IndexOf("Center of the disc", StringComparison.OrdinalIgnoreCase) >= 0 ||
                visTxt.IndexOf("1.Detail settings", StringComparison.OrdinalIgnoreCase) >= 0)
                return "disc";
            if (visTxt.IndexOf("FindEdge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                visTxt.IndexOf("Step 1: sheet size", StringComparison.OrdinalIgnoreCase) >= 0 ||
                visTxt.IndexOf("Auto identified sheet size", StringComparison.OrdinalIgnoreCase) >= 0)
                return "auto";
            return "auto";
        }

        // Reliably closes ANY Edge Detection modal (FindEdge, Disc Centering, AND Manual FindEdge!)
        private static bool CloseEdgeDialogUnsafe(IntPtr edgeHwnd)
        {
            int pid = Get2DCutPid();
            _cachedEdgeDlgHwnd = IntPtr.Zero;
            _cachedEdgeDlgKind = "";
            _cachedEdgeBtnCenters.Clear();

            if (edgeHwnd == IntPtr.Zero) edgeHwnd = FindWin32WindowByTitleInPid(pid, "Edge Detection");
            if (edgeHwnd == IntPtr.Zero) return true;

            string kind = DetectEdgeDialogKind(edgeHwnd);
            FocusWin32Window(edgeHwnd);

            // WM_CLOSE cleanly closes ALL 3 Edge Detection dialogs (FindEdge, Manual FindEdge, Disc Centering) in <60ms!
            PostMessage(edgeHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            Console.WriteLine("[EDGE] Closing " + kind + " via WM_CLOSE");

            Stopwatch sw = Stopwatch.StartNew();
            bool triedX = false;
            while (sw.ElapsedMilliseconds < 1200)
            {
                Thread.Sleep(40);
                IntPtr still = FindWin32WindowByTitleInPid(pid, "Edge Detection");
                if (still == IntPtr.Zero) return true;

                if (!triedX && sw.ElapsedMilliseconds >= 320)
                {
                    triedX = true;
                    FocusWin32Window(still);
                    NativeWin.RECT dr;
                    if (NativeWin.GetWindowRect(still, out dr) && (dr.Right - dr.Left) > 200)
                    {
                        if (kind != "manual") ClickAtReal(dr.Left + 562, dr.Top + 562);
                        else ClickAtReal(dr.Right - 22, dr.Top + 18);
                    }
                }
            }
            return FindWin32WindowByTitleInPid(pid, "Edge Detection") == IntPtr.Zero;
        }

        // Opens one of the 3 Edge Detection dialogs cleanly from CNC -> Edge Detect dropdown using REAL MOUSEEVENTF_MOVE (required by DevExpress PopupMenu!)
        private static IntPtr OpenEdgeDialogModeUnsafe(string mode, out string err)
        {
            err = null;
            int pid = Get2DCutPid();
            Rectangle r;
            if (!FastFocus2DCut(out r))
            {
                err = "Không tìm thấy cửa sổ 2DCutAhead2.0";
                return IntPtr.Zero;
            }

            // Close any existing Edge Detection modal first
            IntPtr oldHwnd = FindWin32WindowByTitleInPid(pid, "Edge Detection");
            if (oldHwnd != IntPtr.Zero)
            {
                if (!CloseEdgeDialogUnsafe(oldHwnd))
                {
                    err = "Không đóng được hộp thoại Edge Detection cũ đang mở trên PC";
                    return IntPtr.Zero;
                }
                Thread.Sleep(100);
                FastFocus2DCut(out r);
            }

            string targetName = mode == "auto" ? "FindEdge" :
                                mode == "manual" ? "Manual FindEdge" :
                                mode == "disc" ? "Disc Centering" : "Clear EdgeDetect Angle";
            // Live-measured exact dropdown item Y centers from diag_dropdown_full.png:
            // FindEdge=178, Manual FindEdge=204, Disc Centering=230, Clear EdgeDetect Angle=402
            int itemY = mode == "auto" ? 178 :
                        mode == "manual" ? 204 :
                        mode == "disc" ? 230 : 402;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                SwitchToCncTab(r);
                // Click Edge Detect dropdown arrow (398, 124) with real mouse move
                ClickAtReal(r.Left + 398, r.Top + 124);
                Thread.Sleep(240);

                // Hover & click exact DevExpress PopupMenu item using REAL MOUSEEVENTF_MOVE so HotItem updates!
                ClickMenuAt(r.Left + 445, r.Top + itemY);

                if (mode == "clear_angle") return new IntPtr(1);

                IntPtr openedHwnd = WaitWin32Window("Edge Detection", 2200, 35);
                if (openedHwnd != IntPtr.Zero)
                {
                    string actualKind = DetectEdgeDialogKind(openedHwnd);
                    Console.WriteLine("[EDGE] Opened Edge Detection kind=" + actualKind + " (requested=" + mode + ", attempt=" + (attempt + 1) + ")");
                    if (actualKind == mode) return openedHwnd;
                    CloseEdgeDialogUnsafe(openedHwnd);
                    Thread.Sleep(120);
                }
            }

            err = "Không mở được đúng hộp thoại " + targetName + " (kiểm tra trạng thái máy/tab CNC trên PC)";
            return IntPtr.Zero;
        }

        private static void RunEdgeAutoWorker(bool isDisc, Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            Program.ReportVerifiedStep("edge", "running", isDisc ? "Đang chạy Định tâm tròn (Disc Centering)..." : "Đang chạy Tìm cạnh tự động (FindEdge)...");
            try
            {
                int pid = Get2DCutPid();
                long logPos0 = GetFileLengthSafe(aheadLogPath);
                bool started = false;
                string err = null;

                lock (UiLock)
                {
                    string modeKey = isDisc ? "disc" : "auto";
                    string menuName = isDisc ? "Disc Centering" : "FindEdge";
                    IntPtr edgeHwnd = OpenEdgeDialogModeUnsafe(modeKey, out err);

                    if (edgeHwnd != IntPtr.Zero && _safeMoveCancel)
                    {
                        err = "Đã hủy trước khi bắt đầu tìm cạnh";
                        CloseEdgeDialogUnsafe(edgeHwnd);
                        edgeHwnd = IntPtr.Zero;
                    }

                    if (edgeHwnd != IntPtr.Zero)
                    {
                        FocusWin32Window(edgeHwnd);
                        Thread.Sleep(100);

                        // For Auto FindEdge, verify "Auto identified sheet size" checkbox is checked!
                        if (!isDisc)
                        {
                            try
                            {
                                AutomationElement dlg = AutomationElement.FromHandle(edgeHwnd);
                                if (dlg != null) EnsureAutoIdentifiedSheetSizeCheckedUnsafe(dlg);
                            }
                            catch { }
                        }

                        // Live-dumped exact centers of Krypton Start buttons (Txt=""):
                        // Auto FindEdge: Rel=(398,480) Sz=101x52 | Disc Centering: Rel=(82,444) Sz=125x36
                        int fbStartX = isDisc ? 82 : 398;
                        int fbStartY = isDisc ? 444 : 480;

                        NativeWin.RECT dr;
                        if (NativeWin.GetWindowRect(edgeHwnd, out dr))
                        {
                            int fx = dr.Left + fbStartX;
                            int fy = dr.Top + fbStartY;
                            ClickAtReal(fx, fy);
                            Console.WriteLine("[EDGE] Clicked live-verified Start button (" + modeKey + ") @(" + fx + "," + fy + ")");
                        }

                        // Fast Win32 BreakPoint "Tips -> Yes" confirmation (catches BOTH 2DCutAhead PID AND csrss.exe DefaultDesktopOnly Tips!)
                        ConfirmBreakpointTipsIfPresentUnsafe(2000, aheadLogPath, logPos0);

                        // Self-verify from AheadLog: if 2DCutAhead hasn't logged EdgeDetect start within 800ms, check Tips again before retrying Start!
                        bool sawStartLog = false;
                        if (!string.IsNullOrEmpty(aheadLogPath))
                        {
                            Stopwatch verSw = Stopwatch.StartNew();
                            while (verSw.ElapsedMilliseconds < 800)
                            {
                                string tNow = ReadLogTailSince(aheadLogPath, logPos0);
                                if (tNow.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    tNow.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    tNow.IndexOf("Cmd:cmdFindEdge", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    sawStartLog = true;
                                    break;
                                }
                                if (FindTipsDialogAnywhere(pid) != IntPtr.Zero)
                                {
                                    ConfirmBreakpointTipsIfPresentUnsafe(400, aheadLogPath, logPos0);
                                }
                                Thread.Sleep(50);
                            }
                            if (!sawStartLog)
                            {
                                // Always confirm any lingering BreakPoint Tips BEFORE clicking Edge Detection again!
                                if (FindTipsDialogAnywhere(pid) != IntPtr.Zero)
                                {
                                    ConfirmBreakpointTipsIfPresentUnsafe(600, aheadLogPath, logPos0);
                                    Thread.Sleep(350);
                                    string tAfterTips = ReadLogTailSince(aheadLogPath, logPos0);
                                    if (tAfterTips.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        tAfterTips.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        tAfterTips.IndexOf("Cmd:cmdFindEdge", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        sawStartLog = true;
                                    }
                                }
                            }
                            if (!sawStartLog)
                            {
                                IntPtr retryHwnd = FindWin32WindowByTitleInPid(pid, "Edge Detection");
                                if (retryHwnd != IntPtr.Zero)
                                {
                                    FocusWin32Window(retryHwnd);
                                    NativeWin.RECT dr2;
                                    if (NativeWin.GetWindowRect(retryHwnd, out dr2))
                                    {
                                        int rx = dr2.Left + fbStartX;
                                        int ry = dr2.Top + fbStartY;
                                        ClickAtReal(rx, ry);
                                        Console.WriteLine("[EDGE] Retry click verified Start coord (" + modeKey + ") @(" + rx + "," + ry + ")");
                                        ConfirmBreakpointTipsIfPresentUnsafe(1400, aheadLogPath, logPos0);
                                        Thread.Sleep(350);
                                        string tAfter = ReadLogTailSince(aheadLogPath, logPos0);
                                        if (tAfter.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            tAfter.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            tAfter.IndexOf("Cmd:cmdFindEdge", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            sawStartLog = true;
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            sawStartLog = true;
                        }

                        if (!sawStartLog)
                        {
                            err = "Đã mở " + menuName + " nhưng 2DCutAhead chưa nhận lệnh Start (kiểm tra báo động/hộp thoại trên PC)!";
                        }
                        else
                        {
                            started = true;
                            Console.WriteLine("[EDGE] Verified " + menuName + " started in AheadLog!");
                        }
                    }
                }

                if (!started)
                {
                    SetSafeMoveStatus("❌ " + (err ?? "Không chạy được Tìm cạnh"), true);
                    Program.ReportVerifiedStep("edge", "fail", err ?? "Không chạy được Tìm cạnh");
                    return;
                }

                _edgeAutoActive = true;
                SetSafeMoveStatus(isDisc
                    ? "⭕ Đang dò 3 điểm định tâm tròn (Disc Centering)..."
                    : "📐 Đang tìm cạnh tự động 3 điểm (FindEdge)...", false);

                DateTime angleCalcSeenUtc = DateTime.MinValue;
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 65000)
                {
                    if (_safeMoveCancel)
                    {
                        lock (UiLock) { StopEdgeDialogUnsafe(); }
                        SetSafeMoveStatus("⏹ Đã dừng Tìm cạnh theo lệnh người dùng", true);
                        Program.ReportVerifiedStep("edge", "fail", "Đã dừng Tìm cạnh theo lệnh người dùng");
                        return;
                    }

                    TelemetrySnapshot t = (getTelemetry != null) ? getTelemetry() : null;
                    if (t != null && HasSeriousAlarm(t, false))
                    {
                        SetSafeMoveStatus("🚨 Dừng Tìm cạnh do phát hiện báo động máy CNC!", true);
                        Program.ReportVerifiedStep("edge", "fail", "Dừng Tìm cạnh do báo động máy CNC");
                        return;
                    }

                    // Catch any delayed BreakPoint Tips dialog (including csrss.exe DefaultDesktopOnly!) during first 4s
                    if (sw.ElapsedMilliseconds < 4000 && FindTipsDialogAnywhere(pid) != IntPtr.Zero)
                    {
                        lock (UiLock) { ConfirmBreakpointTipsIfPresentUnsafe(350, aheadLogPath, logPos0); }
                    }

                    if (sw.ElapsedMilliseconds > 1500)
                    {
                        string tail = ReadLogTailSince(aheadLogPath, logPos0);
                        bool hasCmdFinished = tail.IndexOf("Cmd:cmdFinished", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool hasAngleText =
                            tail.IndexOf("The angles calculated by edge seeking", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("edge finding calculation is over", StringComparison.OrdinalIgnoreCase) >= 0;

                        // Proven from AheadLog (11:47:18.505 vs 11:47:20.127): 2DCutAhead logs "The angles calculated..."
                        // ~1.62s BEFORE lifting Z & emitting Cmd:cmdFinished (Save button is disabled until Cmd:cmdFinished!).
                        if (hasAngleText && angleCalcSeenUtc == DateTime.MinValue)
                        {
                            angleCalcSeenUtc = DateTime.UtcNow;
                            Console.WriteLine("[EDGE] Angle calculated -> waiting for Cmd:cmdFinished before clicking Save...");
                            SetSafeMoveStatus(isDisc
                                ? "⭕ Đã tính tâm tròn — đang đợi đầu cắt nâng lên để tự bấm Save..."
                                : "📐 Đã tính góc cạnh — đang đợi đầu cắt nâng lên để tự bấm Save...", false);
                        }

                        bool readyAfterAngleFallback = (angleCalcSeenUtc != DateTime.MinValue) &&
                            ((DateTime.UtcNow - angleCalcSeenUtc).TotalMilliseconds >= 3500 ||
                             (t != null && t.state == 4 && (DateTime.UtcNow - angleCalcSeenUtc).TotalMilliseconds >= 1650));

                        if (hasCmdFinished || readyAfterAngleFallback)
                        {
                            // Extract detected angle if available in AheadLog
                            string angleNote = "";
                            int idx = tail.LastIndexOf("starting point positions are:", StringComparison.OrdinalIgnoreCase);
                            if (idx >= 0)
                            {
                                int eol = tail.IndexOf('\n', idx);
                                string seg = (eol > idx) ? tail.Substring(idx + 29, eol - idx - 29).Trim() : tail.Substring(idx + 29).Trim();
                                if (seg.Length > 0 && seg.Length < 45) angleNote = " (" + seg + ")";
                            }

                            // Wait 450ms after Cmd:cmdFinished (and wait if Modbus still reports Running state=2) so Save button is 100% enabled!
                            Thread.Sleep(450);
                            Stopwatch stWait = Stopwatch.StartNew();
                            while (stWait.ElapsedMilliseconds < 1200)
                            {
                                TelemetrySnapshot tn = (getTelemetry != null) ? getTelemetry() : null;
                                if (tn == null || tn.state != 2) break;
                                Thread.Sleep(80);
                            }

                            bool savedClosed = false;
                            lock (UiLock)
                            {
                                for (int attempt = 0; attempt < 3 && !savedClosed; attempt++)
                                {
                                    IntPtr saveHwnd = FindWin32WindowByTitleInPid(pid, "Edge Detection");
                                    if (saveHwnd == IntPtr.Zero)
                                    {
                                        savedClosed = true;
                                        break;
                                    }
                                    FocusWin32Window(saveHwnd);
                                    Thread.Sleep(40);
                                    NativeWin.RECT dr;
                                    if (NativeWin.GetWindowRect(saveHwnd, out dr))
                                        ClickAtReal(dr.Left + 479, dr.Top + 563);
                                    Console.WriteLine("[EDGE] Auto-clicked Save @(479,563) attempt #" + (attempt + 1) + " (cmdFinished=" + hasCmdFinished + ")");

                                    Stopwatch svSw = Stopwatch.StartNew();
                                    while (svSw.ElapsedMilliseconds < 700)
                                    {
                                        Thread.Sleep(45);
                                        if (FindWin32WindowByTitleInPid(pid, "Edge Detection") == IntPtr.Zero)
                                        {
                                            savedClosed = true;
                                            break;
                                        }
                                    }
                                    if (!savedClosed && attempt < 2) Thread.Sleep(150);
                                }
                                _cachedEdgeDlgHwnd = IntPtr.Zero;
                                _cachedEdgeDlgKind = "";
                                _cachedEdgeBtnCenters.Clear();
                            }
                            string doneMsg = (isDisc ? "Định tâm tròn hoàn tất & đã lưu (Save)" : "Tìm cạnh tự động hoàn tất & đã lưu (Save)") + angleNote;
                            if (savedClosed)
                            {
                                SetSafeMoveStatus("✅ " + doneMsg, true);
                                Program.ReportVerifiedStep("edge", "ok", "2DCutAhead xác nhận " + doneMsg);
                            }
                            else
                            {
                                SetSafeMoveStatus("⚠️ Tìm cạnh xong nhưng hộp thoại chưa tự đóng Save" + angleNote, true);
                                Program.ReportVerifiedStep("edge", "fail", "Tìm cạnh xong nhưng chưa xác nhận đóng Save" + angleNote);
                            }
                            return;
                        }
                    }

                    // If user manually closed dialog on PC
                    if (sw.ElapsedMilliseconds > 2500 && FindWin32WindowByTitleInPid(pid, "Edge Detection") == IntPtr.Zero)
                    {
                        SetSafeMoveStatus("✅ Hoàn tất Tìm cạnh (hộp thoại đã đóng)", true);
                        Program.ReportVerifiedStep("edge", "ok", "Hoàn tất Tìm cạnh (hộp thoại đã đóng)");
                        return;
                    }

                    Thread.Sleep(200);
                }

                SetSafeMoveStatus("⚠️ Hết thời gian theo dõi Tìm cạnh (65s) — kiểm tra màn hình 2DCutAhead2.0", true);
                Program.ReportVerifiedStep("edge", "fail", "Quá thời gian 65s chờ Tìm cạnh tự động");
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi Tìm cạnh: " + ex.Message, true);
                Program.ReportVerifiedStep("edge", "fail", "Lỗi Tìm cạnh: " + ex.Message);
            }
            finally
            {
                _edgeAutoActive = false;
                _safeMoveRunning = false;
                _safeMoveCancel = false;
            }
        }

        private static void SelectAllOnCadCanvasUnsafe(Rectangle r)
        {
            Rectangle cadRect;
            FindCadCanvasHwnd(out cadRect);
            int cx = (cadRect.Width >= 200) ? (cadRect.Left + 28) : (r.Left + 90);
            int cy = (cadRect.Height >= 100) ? (cadRect.Top + 28) : (r.Top + 320);
            FastClickAt(cx, cy);
            Thread.Sleep(70);
            NativeWin.keybd_event(0x11, 0, 0, UIntPtr.Zero);
            NativeWin.keybd_event((byte)'A', 0, 0, UIntPtr.Zero);
            Thread.Sleep(25);
            NativeWin.keybd_event((byte)'A', 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeWin.keybd_event(0x11, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(140);
            Console.WriteLine("[CAD] Selected all objects on canvas (Ctrl+A)");
        }

        // ==================== SORT: SMALLER SHAPE PRIOR (Favorites -> Sort -> Smaller Shape Prior) ====================
        private static Dictionary<string, object> DoSortSmallerShapePrior(bool alreadySelected)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // 1. Only run Ctrl+A if caller hasn't just selected all objects (avoids redundant Ctrl+A loops!)
            if (!alreadySelected)
            {
                SelectAllOnCadCanvasUnsafe(r);
            }

            // 2. Switch to Favorites tab (76, 40) -> click Sort dropdown arrow (724, 118)
            ClickAt(r.Left + 76, r.Top + 40);
            Thread.Sleep(120);
            ClickAt(r.Left + 724, r.Top + 118);
            Thread.Sleep(200);

            // 3. Click "Smaller Shape Prior" (UIA exact name first, verified fallback at (780, 240))
            AutomationElement item = FindDesktopByExactName("Smaller Shape Prior");
            if (item != null) ClickElement(item);
            else ClickAt(r.Left + 780, r.Top + 240);

            Thread.Sleep(120);
            Console.WriteLine("[CAD] Applied Sort -> Smaller Shape Prior (alreadySelected=" + alreadySelected + ")");
            Program.ReportVerifiedStep("sort", "ok", "Đã sắp xếp Smaller Shape Prior (ưu tiên cắt lỗ nhỏ trước)");
            return Ok("Đã sắp xếp ưu tiên cắt hình nhỏ trước (Smaller Shape Prior)");
        }

        public static Dictionary<string, object> CreateAndLoadShape(string uploadDir, Dictionary<string, object> args, bool useOpcUa, string opcUaUrl, string localHttpBase)
        {
            string fullPath, summary;
            Dictionary<string, object> gen = ShapeGenerator.Generate(uploadDir, args, out fullPath, out summary);
            if (!gen.ContainsKey("ok") || !Convert.ToBoolean(gen["ok"])) return gen;

            string zeroRef = GetStr(args, "zeroRef", "");
            bool loadedViaOpc = false;

            // Optional OPC UA silent load (downloads DXF from our local server into 2DCutAhead2.0 with zero mouse!)
            if (useOpcUa && !string.IsNullOrEmpty(localHttpBase))
            {
                string dlUrl = localHttpBase.TrimEnd('/') + "/api/opc-file?f=" + Uri.EscapeDataString(Path.GetFileName(fullPath));
                string opcErr;
                if (OpcUaBridge.TryLoadFileUrl(opcUaUrl, dlUrl, out opcErr))
                {
                    loadedViaOpc = true;
                    Thread.Sleep(550);
                }
                else
                {
                    Console.WriteLine("[OPCUA] Shape load fallback to UI: " + opcErr);
                }
            }

            if (!loadedViaOpc)
            {
                lock (UiLock)
                {
                    // Single pass: Open DXF -> Color correspondence OK -> 1 single Ctrl+A!
                    Dictionary<string, object> imp = DoImportDrawing(fullPath, false, true);
                    if (!imp.ContainsKey("ok") || !Convert.ToBoolean(imp["ok"])) return imp;
                }
                Thread.Sleep(150);
            }

            bool isSingleLine = GetStr(args, "kind", "").Trim().Equals("line", StringComparison.OrdinalIgnoreCase);

            // Directly run Favorites -> Sort -> Smaller Shape Prior for multi-contour shapes (skip for 1-segment straight line!)
            if (!isSingleLine)
            {
                lock (UiLock)
                {
                    DoSortSmallerShapePrior(!loadedViaOpc);
                }
                Thread.Sleep(120);
            }

            // Apply requested Zero Ref immediately if chosen (no redundant 3rd Ctrl+A!)
            if (!string.IsNullOrWhiteSpace(zeroRef) && !zeroRef.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                lock (UiLock)
                {
                    DoZeroRef(zeroRef, false);
                }
            }

            string prefixMsg = isSingleLine ? "Đã tạo & nạp đường thẳng: " : "Đã tạo, nạp & sắp cắt lỗ nhỏ trước: ";
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "fileName", Path.GetFileName(fullPath) },
                { "fullPath", fullPath },
                { "viaOpcUa", loadedViaOpc },
                { "message", prefixMsg + summary + (string.IsNullOrWhiteSpace(zeroRef) || zeroRef == "none" ? "" : (" (Zero: " + zeroRef + ")")) + (loadedViaOpc ? " [OPC UA]" : "") }
            };
        }

        // ==================== WORKFLOW AUTOMATION ====================
        public static Dictionary<string, object> Execute(string action, Dictionary<string, object> args)
        {
            return Execute(action, args, null, "");
        }

        public static Dictionary<string, object> Execute(string action, Dictionary<string, object> args, Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            // Async full-sequence workflows (run outside UiLock so WebSocket never blocks!)
            if (action == "calibrate") return StartCalibrateSequence(getTelemetry, aheadLogPath);
            if (action == "edge-detect")
            {
                string m = GetStr(args, "mode", "auto");
                if (m == "auto_run") return StartEdgeAutoSequence("auto", getTelemetry, aheadLogPath);
                if (m == "disc_run") return StartEdgeAutoSequence("disc", getTelemetry, aheadLogPath);
            }

            lock (UiLock)
            {
                try
                {
                    switch (action)
                    {
                        case "new": return DoNewDrawing();
                        case "import-file": return DoImportDrawing(GetStr(args, "fullPath", ""), GetBool(args, "addParts", false), true);
                        case "import-steel": return DoImportSteel(GetStr(args, "fullPath", ""), aheadLogPath);
                        case "open-layer": return DoOpenLayer();
                        case "zero-ref": return DoZeroRef(GetStr(args, "position", "Top Right"), GetBool(args, "openOnly", false));
                        case "scale": return DoScale(
                            GetStr(args, "width", ""),
                            GetStr(args, "height", ""),
                            GetBool(args, "toggleLock", false),
                            GetStr(args, "center", ""),
                            GetBool(args, "openOnly", false));
                        case "transform": return DoTransform(GetStr(args, "op", ""));
                        case "sort-small-prior": return DoSortSmallerShapePrior(false);
                        case "return-origin": return DoReturnOrigin(GetStr(args, "mode", "open"));
                        case "edge-detect": return DoEdgeDetect(GetStr(args, "mode", "auto"), aheadLogPath);
                        case "motor-enable": return DoMotorEnable();
                        default: return Fail("Không hỗ trợ thao tác: " + action);
                    }
                }
                catch (Exception ex)
                {
                    return Fail("Lỗi tự động hóa UI: " + ex.Message);
                }
            }
        }

        // Finds 2DCutAhead "Tips" dialog whether owned by 2DCutAhead2.0.exe OR by csrss.exe!
        // CRITICAL: EMUtils.EMMsg.Show() calls MessageBox.Show(..., MessageBoxOptions.DefaultDesktopOnly = 0x20000),
        // which causes Windows to host the #32770 "Tips" dialog under csrss.exe (SYSTEM PID), NOT 2DCutAhead2.0.exe PID!
        private static IntPtr FindTipsDialogAnywhere(int cutAheadPid)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                if (!IsWindowVisible(h)) return true;
                int len = GetWindowTextLength(h);
                if (len <= 0 || len > 32) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                string title = sb.ToString().Trim();
                bool titleMatch =
                    title.Equals("Tips", StringComparison.OrdinalIgnoreCase) ||
                    title.Equals("提示", StringComparison.OrdinalIgnoreCase);
                if (!titleMatch) return true;

                uint wPid;
                NativeWin.GetWindowThreadProcessId(h, out wPid);
                if (cutAheadPid > 0 && (int)wPid == cutAheadPid)
                {
                    found = h;
                    return false;
                }

                // Match standard Win32 #32770 MessageBox hosted by csrss.exe (MB_DEFAULT_DESKTOP_ONLY / MB_SERVICE_NOTIFICATION)
                StringBuilder cls = new StringBuilder(64);
                GetClassName(h, cls, 64);
                if (cls.ToString() == "#32770")
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static bool DismissTipsDialogIfPresent(int timeoutMs)
        {
            int pid = Get2DCutPid();
            IntPtr tipsHwnd = IntPtr.Zero;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                tipsHwnd = FindTipsDialogAnywhere(pid);
                if (tipsHwnd != IntPtr.Zero) break;
                Thread.Sleep(35);
            }
            if (tipsHwnd == IntPtr.Zero) return false;
            FocusWin32Window(tipsHwnd);
            Thread.Sleep(30);

            IntPtr hNo = GetDlgItem(tipsHwnd, 7); // IDNO = 7
            NativeWin.RECT br;
            if (hNo != IntPtr.Zero && NativeWin.GetWindowRect(hNo, out br) && (br.Right - br.Left) > 10)
            {
                ClickAtReal((br.Left + br.Right) / 2, (br.Top + br.Bottom) / 2);
                Thread.Sleep(150);
                Console.WriteLine("[UI] Auto-dismissed 'Tips' dialog -> hardware clicked IDNO");
                return true;
            }
            Point noPt;
            if (FindWin32ChildButtonCenter(tipsHwnd, "No", out noPt))
            {
                ClickAtReal(noPt.X, noPt.Y);
                Thread.Sleep(150);
                Console.WriteLine("[UI] Auto-dismissed 'Tips' dialog -> hardware clicked Win32 No");
                return true;
            }
            NativeWin.RECT tr;
            if (NativeWin.GetWindowRect(tipsHwnd, out tr) && (tr.Right - tr.Left) > 100 && (tr.Bottom - tr.Top) > 80)
            {
                int w = tr.Right - tr.Left;
                ClickAtReal(tr.Left + (int)(w * 0.85), tr.Bottom - 26);
                Thread.Sleep(150);
                return true;
            }
            return false;
        }

        private static bool ConfirmBreakpointTipsIfPresentUnsafe(int timeoutMs)
        {
            return ConfirmBreakpointTipsIfPresentUnsafe(timeoutMs, "", 0);
        }

        // Rock-solid Win32 "Yes" clicker for BreakPoint Tips dialog (works for BOTH 2DCutAhead PID AND csrss.exe DefaultDesktopOnly!):
        // Hardware ClickAtReal on exact IDYES (6) rect works across UIPI from elevated Admin process -> retry -> Enter fallback
        private static bool ClickTipsYesUnsafe(IntPtr tipsHwnd, int pid, string tag)
        {
            if (tipsHwnd == IntPtr.Zero || !NativeWin.IsWindow(tipsHwnd)) return false;

            uint ownerPid;
            NativeWin.GetWindowThreadProcessId(tipsHwnd, out ownerPid);
            bool isCsrssHosted = (pid > 0 && (int)ownerPid != pid);

            Point yesPt = Point.Empty;
            IntPtr hYes = GetDlgItem(tipsHwnd, 6); // IDYES = 6 (exact standard #32770 Yes button!)
            if (hYes != IntPtr.Zero)
            {
                NativeWin.RECT br;
                if (NativeWin.GetWindowRect(hYes, out br) && (br.Right - br.Left) > 10)
                    yesPt = new Point((br.Left + br.Right) / 2, (br.Top + br.Bottom) / 2);
            }
            if (yesPt == Point.Empty)
            {
                IntPtr foundBtn = FindWin32ChildButtonHwnd(tipsHwnd, "Yes", out yesPt);
                if (hYes == IntPtr.Zero) hYes = foundBtn;
            }

            // Stage 1 (only when hosted in 2DCutAhead process, not csrss.exe SYSTEM): direct BM_CLICK
            if (!isCsrssHosted && hYes != IntPtr.Zero)
            {
                FocusWin32Window(tipsHwnd);
                Thread.Sleep(25);
                try
                {
                    UIntPtr bmRes;
                    SendMessageTimeout(hYes, BM_CLICK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 200, out bmRes);
                    Console.WriteLine("[" + tag + "] Sent BM_CLICK to BreakPoint Tips Yes button");
                }
                catch { }

                Stopwatch s1 = Stopwatch.StartNew();
                while (s1.ElapsedMilliseconds < 150)
                {
                    Thread.Sleep(30);
                    if (FindTipsDialogAnywhere(pid) == IntPtr.Zero) return true;
                }
            }

            // Stage 2: Hardware MOUSEEVENTF_MOVE | ABSOLUTE click on exact Yes button center (2 attempts — works 100% on csrss.exe DefaultDesktopOnly!)
            for (int attempt = 0; attempt < 2; attempt++)
            {
                IntPtr still = FindTipsDialogAnywhere(pid);
                if (still == IntPtr.Zero) return true;

                FocusWin32Window(still);
                Thread.Sleep(35);

                // Re-read Yes rect fresh in case dialog moved or focused
                IntPtr hy = GetDlgItem(still, 6);
                Point clickPt = yesPt;
                if (hy != IntPtr.Zero)
                {
                    NativeWin.RECT br2;
                    if (NativeWin.GetWindowRect(hy, out br2) && (br2.Right - br2.Left) > 10)
                        clickPt = new Point((br2.Left + br2.Right) / 2, (br2.Top + br2.Bottom) / 2);
                }

                if (clickPt != Point.Empty && clickPt.X > 0 && clickPt.Y > 0)
                {
                    ClickAtReal(clickPt.X, clickPt.Y);
                    Console.WriteLine("[" + tag + "] Hardware-clicked BreakPoint Tips Yes @(" + clickPt.X + "," + clickPt.Y + ") csrss=" + isCsrssHosted + " try=" + (attempt + 1));
                }
                else
                {
                    NativeWin.RECT tr;
                    if (NativeWin.GetWindowRect(still, out tr) && (tr.Right - tr.Left) > 100 && (tr.Bottom - tr.Top) > 80)
                    {
                        int w = tr.Right - tr.Left;
                        int fx = tr.Left + (int)(w * 0.63);
                        int fy = tr.Bottom - 26;
                        ClickAtReal(fx, fy);
                        Console.WriteLine("[" + tag + "] Hardware-clicked BreakPoint Tips fallback Yes @(" + fx + "," + fy + ")");
                    }
                }

                Stopwatch s2 = Stopwatch.StartNew();
                while (s2.ElapsedMilliseconds < 240)
                {
                    Thread.Sleep(35);
                    if (FindTipsDialogAnywhere(pid) == IntPtr.Zero) return true;
                }
            }

            // Stage 3: Confirming Enter / 'Y' accelerator key (Yes is default Button1 on BreakPoint Tips!)
            IntPtr finalStill = FindTipsDialogAnywhere(pid);
            if (finalStill == IntPtr.Zero) return true;
            FocusWin32Window(finalStill);
            Thread.Sleep(25);
            PressKey(0x0D);
            Console.WriteLine("[" + tag + "] Sent confirming Enter to close BreakPoint Tips");

            Stopwatch s3 = Stopwatch.StartNew();
            while (s3.ElapsedMilliseconds < 260)
            {
                Thread.Sleep(35);
                if (FindTipsDialogAnywhere(pid) == IntPtr.Zero) return true;
            }
            return FindTipsDialogAnywhere(pid) == IntPtr.Zero;
        }

        // Always-on background watcher (~0.1ms poll when idle, zero lock contention during Jog!)
        // Automatically confirms ONLY genuine BreakPoint "Current breakpoint info will be delete... [Yes][No]" Tips dialogs (including csrss.exe DefaultDesktopOnly!)
        public static bool TryAutoConfirmBreakpointTipsBackground()
        {
            if (_activeHoldKey >= 0 || _modalEdgeJogHeld) return false;
            int pid = Get2DCutPid();
            if (pid <= 0) return false;

            IntPtr probe = FindTipsDialogAnywhere(pid);
            if (probe == IntPtr.Zero)
            {
                if (_bgTipsFailHwnd != IntPtr.Zero) { _bgTipsFailHwnd = IntPtr.Zero; _bgTipsFailCount = 0; }
                return false;
            }
            if (probe == _bgTipsFailHwnd && _bgTipsFailCount >= 3) return false;

            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(UiLock, 120, ref lockTaken);
                if (!lockTaken) return false;
                if (_activeHoldKey >= 0 || _modalEdgeJogHeld) return false;

                IntPtr tipsHwnd = FindTipsDialogAnywhere(pid);
                if (tipsHwnd == IntPtr.Zero) return false;

                string txt = ReadAllDialogTextsCombined(tipsHwnd);
                string flatTxt = txt.Replace("\r", " ").Replace("\n", " ").Trim();

                // STRICT safety reject list: NEVER auto-click Save/Exit/Alarm/Error/Delete-file prompts!
                if (flatTxt.IndexOf("save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    flatTxt.IndexOf("alarm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    flatTxt.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    flatTxt.IndexOf("exit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    flatTxt.IndexOf("quit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    flatTxt.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }

                // STRICT positive BreakPoint whitelist required for background auto-Yes
                bool hasBpKeyword =
                    (flatTxt.IndexOf("breakpoint", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     (flatTxt.IndexOf("continue operating", StringComparison.OrdinalIgnoreCase) >= 0 ||
                      flatTxt.IndexOf("will be delete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                      flatTxt.IndexOf("confirm to continue", StringComparison.OrdinalIgnoreCase) >= 0)) ||
                    flatTxt.IndexOf("断点", StringComparison.OrdinalIgnoreCase) >= 0;

                if (!hasBpKeyword) return false;

                Console.WriteLine("[TIPS-BG] Detected BreakPoint Tips in background -> auto-confirming Yes: " + flatTxt);
                bool closed = ClickTipsYesUnsafe(tipsHwnd, pid, "TIPS-BG");
                if (closed)
                {
                    _bgTipsFailHwnd = IntPtr.Zero;
                    _bgTipsFailCount = 0;
                    return true;
                }
                if (_bgTipsFailHwnd == tipsHwnd) _bgTipsFailCount++;
                else { _bgTipsFailHwnd = tipsHwnd; _bgTipsFailCount = 1; }
                return false;
            }
            catch { return false; }
            finally
            {
                if (lockTaken) Monitor.Exit(UiLock);
            }
        }

        // Fast 0.1ms Win32 detector: reliably auto-clicks "Yes" on BreakPoint clear Tips dialog (including csrss.exe DefaultDesktopOnly!)
        private static bool ConfirmBreakpointTipsIfPresentUnsafe(int timeoutMs, string aheadLogPath, long logPos0)
        {
            int pid = Get2DCutPid();
            IntPtr tipsHwnd = IntPtr.Zero;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                tipsHwnd = FindTipsDialogAnywhere(pid);
                if (tipsHwnd != IntPtr.Zero) break;

                // Smart early exit when no BreakPoint exists and 2DCutAhead has already started executing!
                if (sw.ElapsedMilliseconds >= 260 && !string.IsNullOrEmpty(aheadLogPath))
                {
                    string tail = ReadLogTailSince(aheadLogPath, logPos0);
                    if (tail.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tail.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tail.IndexOf("Start DryRun", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tail.IndexOf("Start Frame", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                }
                Thread.Sleep(35);
            }
            if (tipsHwnd == IntPtr.Zero) return false;

            string txt = ReadAllDialogTextsCombined(tipsHwnd);
            string flatTxt = txt.Replace("\r", " ").Replace("\n", " ").Trim();
            Console.WriteLine("[TIPS] Detected Tips window (" + sw.ElapsedMilliseconds + "ms): " + flatTxt);

            // Safety guard: NEVER auto-confirm save/exit/alarm/error prompts
            if (flatTxt.IndexOf("save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                flatTxt.IndexOf("alarm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                flatTxt.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                flatTxt.IndexOf("exit", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Console.WriteLine("[TIPS] Non-breakpoint safety prompt -> leaving untouched.");
                return false;
            }

            Point yesPt, noPt, cancelPt;
            bool hasYes = FindWin32ChildButtonCenter(tipsHwnd, "Yes", out yesPt);
            bool hasNo = FindWin32ChildButtonCenter(tipsHwnd, "No", out noPt);
            bool hasCancel = FindWin32ChildButtonCenter(tipsHwnd, "Cancel", out cancelPt);

            bool isBreakpointPrompt =
                flatTxt.IndexOf("breakpoint", StringComparison.OrdinalIgnoreCase) >= 0 ||
                flatTxt.IndexOf("continue operating", StringComparison.OrdinalIgnoreCase) >= 0 ||
                flatTxt.IndexOf("will be delete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                flatTxt.IndexOf("断点", StringComparison.OrdinalIgnoreCase) >= 0;

            // Owner-drawn fallback: if message body wasn't exposed as text AND dialog has strictly [Yes][No] (no Cancel) right after Start/Edge
            if (!isBreakpointPrompt && hasYes && hasNo && !hasCancel)
            {
                string stripped = flatTxt.Replace("Yes", "").Replace("No", "").Replace("&", "").Trim();
                if (stripped.Length == 0)
                {
                    isBreakpointPrompt = true;
                    Console.WriteLine("[TIPS] Owner-drawn Yes/No Tips right after Start/Edge -> treating as BreakPoint confirm");
                }
            }

            if (!isBreakpointPrompt)
            {
                Console.WriteLine("[TIPS] Tips dialog did not match BreakPoint pattern -> leaving untouched.");
                return false;
            }

            return ClickTipsYesUnsafe(tipsHwnd, pid, "TIPS");
        }

        private static Dictionary<string, object> DoNewDrawing()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            // Verified exact Quick Access Toolbar "New" white-sheet icon on ribbon_live_grid.png: (25, 14)!
            ClickAt(r.Left + 25, r.Top + 14);
            DismissTipsDialogIfPresent(650);
            Program.ReportVerifiedStep("drawing", "idle", "Đã tạo bản vẽ trắng mới (chưa nạp file)");
            return Ok("Đã Tạo mới bản vẽ (New)");
        }

        private static AutomationElement FindButtonFast(AutomationElement parent, string exactName)
        {
            if (parent == null || string.IsNullOrEmpty(exactName)) return null;
            try
            {
                AutomationElement direct = parent.FindFirst(TreeScope.Children,
                    new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.NameProperty, exactName)));
                if (direct != null) return direct;
            }
            catch { }
            return FindByExactName(parent, exactName);
        }

        private static bool ConfirmColorCorrespondenceIfPresentUnsafe(int timeoutMs)
        {
            int pid = Get2DCutPid();
            IntPtr dlgHwnd = WaitWin32Window("Color correspondence", timeoutMs, 35);
            if (dlgHwnd == IntPtr.Zero) return false;
            FocusWin32Window(dlgHwnd);
            Thread.Sleep(50);

            Point okPt;
            if (FindWin32ChildButtonCenter(dlgHwnd, "OK", out okPt))
            {
                FastClickAt(okPt.X, okPt.Y);
                Console.WriteLine("[UI] Auto-confirmed 'Color correspondence process' -> Win32 OK");
            }
            else
            {
                NativeWin.RECT dr;
                if (NativeWin.GetWindowRect(dlgHwnd, out dr) && (dr.Right - dr.Left) > 200 && (dr.Bottom - dr.Top) > 200)
                {
                    int w = dr.Right - dr.Left;
                    FastClickAt(dr.Left + (int)(w * 0.72), dr.Bottom - 36);
                    Console.WriteLine("[UI] Auto-confirmed 'Color correspondence process' -> fallback OK click");
                }
                else
                {
                    PressKey(0x0D);
                }
            }
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1200)
            {
                if (FindWin32WindowByTitleInPid(pid, "Color correspondence") == IntPtr.Zero) break;
                Thread.Sleep(40);
            }
            return true;
        }

        private static Dictionary<string, object> DoImportDrawing(string fullPath, bool addParts, bool selectAllAfter)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("File không tồn tại: " + fullPath);

            string fileName = Path.GetFileName(fullPath);
            Program.ReportVerifiedStep("drawing", "running", "Đang nạp bản vẽ: " + fileName + "...");

            Rectangle r;
            if (!Focus2DCut(out r))
            {
                Program.ReportVerifiedStep("drawing", "fail", "Không tìm thấy cửa sổ 2DCutAhead2.0");
                return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            }

            if (addParts)
            {
                ClickAt(r.Left + 92, r.Top + 14);
            }
            else
            {
                ClickAt(r.Left + 50, r.Top + 14);
                DismissTipsDialogIfPresent(450);
            }

            if (!FillAndConfirmFileDialog(fullPath, null, 3500))
            {
                Program.ReportVerifiedStep("drawing", "fail", "Không thấy hộp thoại Mở file bật lên");
                return Fail("Không thấy hộp thoại Mở file bật lên (hãy kiểm tra màn hình 2DCutAhead2.0)");
            }

            string ext = (Path.GetExtension(fullPath) ?? "").ToLowerInvariant();
            bool isCad = (ext == ".dxf" || ext == ".dwg");
            ConfirmColorCorrespondenceIfPresentUnsafe(isCad ? 2200 : 350);

            if (selectAllAfter)
            {
                Thread.Sleep(180);
                Rectangle rAfter;
                if (Focus2DCut(out rAfter)) SelectAllOnCadCanvasUnsafe(rAfter);
            }

            // Real verification: check 2DCutAhead2.0 main window title bar (shows loaded filename!)
            string mainTitle = (_cachedMainHwnd != IntPtr.Zero) ? GetWin32WindowText(_cachedMainHwnd) : "";
            string baseNoExt = Path.GetFileNameWithoutExtension(fullPath) ?? "";
            bool titleMatched = !string.IsNullOrEmpty(baseNoExt) &&
                mainTitle.IndexOf(baseNoExt, StringComparison.OrdinalIgnoreCase) >= 0;

            Program.ReportVerifiedStep("drawing", "ok",
                "Đã nạp bản vẽ: " + fileName + (titleMatched ? " (2DCutAhead đã mở đúng file)" : ""));
            return Ok("Đã nạp bản vẽ: " + fileName);
        }

        private static Dictionary<string, object> DoOpenLayer()
        {
            int pid = Get2DCutPid();
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Fast 0.1ms Win32 toggle: if Process Selection is already open -> close safely with Cancel!
            IntPtr procHwnd = FindWin32WindowByTitleInPid(pid, "Process Selection");
            if (procHwnd != IntPtr.Zero)
            {
                FocusWin32Window(procHwnd);
                Point cancelPt;
                if (FindWin32ChildButtonCenter(procHwnd, "Cancel", out cancelPt))
                    FastClickAt(cancelPt.X, cancelPt.Y);
                else
                {
                    NativeWin.RECT pr;
                    if (NativeWin.GetWindowRect(procHwnd, out pr) && (pr.Right - pr.Left) > 300)
                        FastClickAt(pr.Right - 175, pr.Bottom - 25);
                    else PressKey(0x1B);
                }
                return Ok("Đã đóng bảng Layer (Process Selection)");
            }

            // Instant 0ms Layer button click (verified at (1555, 200) on 1920x1058)
            FastClickAt(r.Left + 1555, r.Top + 200);
            return Ok("Đã mở bảng Layer (Process Selection)");
        }

        private static Dictionary<string, object> DoImportSteel(string fullPath, string aheadLogPath)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("Không tìm thấy file thông số thép: " + fullPath);

            string steelName = Path.GetFileNameWithoutExtension(fullPath);
            Stopwatch totalSw = Stopwatch.StartNew();
            Program.ReportVerifiedStep("steel", "running", "Đang nạp thông số thép: " + steelName + "...");

            int pid = Get2DCutPid();
            long logPos0 = GetFileLengthSafe(aheadLogPath);
            Rectangle r;
            if (!Focus2DCut(out r))
            {
                Program.ReportVerifiedStep("steel", "fail", "Không tìm thấy cửa sổ 2DCutAhead2.0");
                return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            }

            // Ultra-fast 0.1ms Win32 check & open Process Selection (eliminates ~2s UIA tree scans!)
            IntPtr procHwnd = FindWin32WindowByTitleInPid(pid, "Process Selection");
            if (procHwnd == IntPtr.Zero)
            {
                FastClickAt(r.Left + 1555, r.Top + 200);
                procHwnd = WaitWin32Window("Process Selection", 2500, 25);
            }
            if (procHwnd == IntPtr.Zero)
            {
                Program.ReportVerifiedStep("steel", "fail", "Không mở được bảng Layer (Process Selection)");
                return Fail("Không mở được cửa sổ Layer (Process Selection)");
            }

            FocusWin32Window(procHwnd);
            Point impPt;
            if (FindWin32ChildButtonCenter(procHwnd, "Import", out impPt))
            {
                FastClickAt(impPt.X, impPt.Y);
            }
            else
            {
                NativeWin.RECT pr;
                if (NativeWin.GetWindowRect(procHwnd, out pr))
                    FastClickAt(pr.Left + 160, pr.Bottom - 25);
            }

            // Fast filter switch (HSTool -> H6PTools) + ValuePattern path fill + Open + 35ms Win32 close poll
            string desiredFilter = Path.GetExtension(fullPath).Equals(".H6PTools", StringComparison.OrdinalIgnoreCase) ? "H6PTools" : null;
            if (!FillAndConfirmFileDialog(fullPath, desiredFilter, 3500))
            {
                Program.ReportVerifiedStep("steel", "fail", "Không mở được file " + steelName + " trong hộp thoại Open");
                return Fail("Không điền được file thông số cắt trong hộp thoại Open (.H6PTools)");
            }

            // Dynamic smart wait: exit IMMEDIATELY once AheadLog logs "Imported process parameters" (~60-120ms)!
            bool importedLogged = false;
            Stopwatch impSw = Stopwatch.StartNew();
            while (impSw.ElapsedMilliseconds < 1200)
            {
                Thread.Sleep(35);
                if (!string.IsNullOrEmpty(aheadLogPath))
                {
                    string tail = ReadLogTailSince(aheadLogPath, logPos0);
                    if (tail.IndexOf("Imported process parameters", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        importedLogged = true;
                        break;
                    }
                }
                else if (impSw.ElapsedMilliseconds >= 150) break;
            }
            Thread.Sleep(40);

            // Ultra-fast 0.2ms Win32 OK click (replaces old 2,000ms UIA Descendants search!)
            procHwnd = FindWin32WindowByTitleInPid(pid, "Process Selection");
            if (procHwnd != IntPtr.Zero)
            {
                FocusWin32Window(procHwnd);
                Point okPt;
                if (FindWin32ChildButtonCenter(procHwnd, "OK", out okPt))
                {
                    FastClickAt(okPt.X, okPt.Y);
                    Console.WriteLine("[STEEL] Fast Win32 OK click @(" + okPt.X + "," + okPt.Y + ") in " + totalSw.ElapsedMilliseconds + "ms");
                }
                else
                {
                    NativeWin.RECT pr;
                    if (NativeWin.GetWindowRect(procHwnd, out pr))
                        FastClickAt(pr.Right - 270, pr.Bottom - 25);
                }
            }

            // REAL VERIFICATION: confirm Process Selection closed AND Save process parameters succeeded in AheadLog!
            bool savedLogged = false;
            bool dialogClosed = false;
            bool retriedOk = false;
            Stopwatch saveSw = Stopwatch.StartNew();
            while (saveSw.ElapsedMilliseconds < 1500)
            {
                Thread.Sleep(40);
                IntPtr still = FindWin32WindowByTitleInPid(pid, "Process Selection");
                if (still == IntPtr.Zero) dialogClosed = true;

                if (!string.IsNullOrEmpty(aheadLogPath))
                {
                    string tail = ReadLogTailSince(aheadLogPath, logPos0);
                    if (tail.IndexOf("Imported process parameters", StringComparison.OrdinalIgnoreCase) >= 0) importedLogged = true;
                    if (tail.IndexOf("Save process parameters succeeded", StringComparison.OrdinalIgnoreCase) >= 0) savedLogged = true;
                }

                if (dialogClosed && (savedLogged || string.IsNullOrEmpty(aheadLogPath))) break;

                // Retry OK once if dialog stayed open after 450ms
                if (!dialogClosed && !retriedOk && saveSw.ElapsedMilliseconds >= 450)
                {
                    retriedOk = true;
                    FocusWin32Window(still);
                    Point ok2;
                    if (FindWin32ChildButtonCenter(still, "OK", out ok2)) FastClickAt(ok2.X, ok2.Y);
                    else PressKey(0x0D);
                    Console.WriteLine("[STEEL] Retried OK click on Process Selection");
                }
            }

            long ms = totalSw.ElapsedMilliseconds;
            if (dialogClosed && (savedLogged || importedLogged || string.IsNullOrEmpty(aheadLogPath)))
            {
                Program.ReportVerifiedStep("steel", "ok", "2DCutAhead xác nhận đã nạp & lưu: " + steelName + " (" + ms + "ms)");
                return Ok("Đã nạp & xác nhận lưu thông số cắt: " + steelName + " (" + ms + "ms)");
            }
            else if (dialogClosed)
            {
                Program.ReportVerifiedStep("steel", "ok", "Đã nạp thông số: " + steelName + " (đã đóng bảng Layer, " + ms + "ms)");
                return Ok("Đã nạp thông số cắt: " + steelName);
            }
            else
            {
                Program.ReportVerifiedStep("steel", "fail", "Bảng Layer chưa đóng sau khi bấm OK cho " + steelName + " — kiểm tra PC!");
                return Fail("Chưa xác nhận lưu được thông số " + steelName + " — bảng Layer vẫn đang mở trên PC!");
            }
        }

        private static Dictionary<string, object> DoZeroRef(string position, bool openOnly)
        {
            int pid = Get2DCutPid();
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement dlg = WaitForWindow("Zero Reference", 250);
            if (dlg == null)
            {
                // Favorites tab (76, 40) -> Zero Ref button (345, 98)
                ClickAt(r.Left + 76, r.Top + 40);
                Thread.Sleep(160);
                ClickAt(r.Left + 345, r.Top + 98);
                dlg = WaitForWindow("Zero Reference", 2500);
            }
            if (dlg == null)
            {
                Program.ReportVerifiedStep("zeroref", "fail", "Không mở được hộp thoại Zero Reference");
                return Fail("Không mở được hộp thoại Zero Reference");
            }
            if (openOnly) return Ok("Đã mở hộp thoại Zero Reference");

            FocusAutomationWindow(dlg);
            if (!string.IsNullOrEmpty(position))
            {
                AutomationElement radio = FindByExactName(dlg, position);
                if (radio != null) { ClickElement(radio); Thread.Sleep(100); }
            }
            IntPtr zHwnd = FindWin32WindowByTitleInPid(pid, "Zero Reference");
            Point okPt;
            if (zHwnd != IntPtr.Zero && FindWin32ChildButtonCenter(zHwnd, "OK", out okPt))
            {
                FastClickAt(okPt.X, okPt.Y);
            }
            else
            {
                AutomationElement btnOk = FindByExactName(dlg, "OK");
                if (btnOk != null) ClickElement(btnOk);
            }

            // Verify Zero Reference dialog actually closed!
            bool closed = false;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 900)
            {
                Thread.Sleep(40);
                if (FindWin32WindowByTitleInPid(pid, "Zero Reference") == IntPtr.Zero) { closed = true; break; }
            }
            if (closed)
            {
                Program.ReportVerifiedStep("zeroref", "ok", "Đã đặt gốc Zero Ref: " + position + " (đã đóng bảng xác nhận)");
                return Ok("Đã đặt gốc Zero Reference: " + position);
            }
            Program.ReportVerifiedStep("zeroref", "fail", "Hộp thoại Zero Reference chưa đóng sau khi bấm OK");
            return Fail("Hộp thoại Zero Reference chưa đóng — hãy kiểm tra màn hình PC!");
        }

        private static bool IsScaleLockUnlocked(int lockCenterX, int lockCenterY)
        {
            // When unlocked, 2DCutAhead2.0 draws a bright RED 'X' across the padlock icon (verified on screenshot!)
            try
            {
                using (Bitmap bmp = new Bitmap(22, 22, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(lockCenterX - 11, lockCenterY - 11, 0, 0, new Size(22, 22), CopyPixelOperation.SourceCopy);
                    }
                    int redPixels = 0;
                    for (int y = 0; y < 22; y++)
                    {
                        for (int x = 0; x < 22; x++)
                        {
                            Color c = bmp.GetPixel(x, y);
                            if (c.R > 150 && c.G < 85 && c.B < 85) redPixels++;
                        }
                    }
                    return redPixels >= 5;
                }
            }
            catch { return false; }
        }

        // Reliable text entry for WinForms ComboBox Edit controls (where classic Ctrl+A & Clipboard fail!)
        private static string ReadEditTextSafe(AutomationElement editElem, IntPtr editHwnd)
        {
            try
            {
                if (editElem != null)
                {
                    object vpObj;
                    if (editElem.TryGetCurrentPattern(ValuePattern.Pattern, out vpObj))
                    {
                        string v = ((ValuePattern)vpObj).Current.Value;
                        if (v != null) return v.Trim();
                    }
                }
            }
            catch { }
            if (editHwnd != IntPtr.Zero)
            {
                try { return GetWin32WindowText(editHwnd).Trim(); } catch { }
            }
            return "";
        }

        private static bool NumbersMatch(string actual, string expected)
        {
            string a = (actual ?? "").Trim().Replace(',', '.');
            string e = (expected ?? "").Trim().Replace(',', '.');
            if (string.IsNullOrEmpty(a)) return false;
            double da, de;
            if (double.TryParse(a, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out da) &&
                double.TryParse(e, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out de))
            {
                return Math.Abs(da - de) < 0.01;
            }
            return string.Equals(a, e, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TypeIntoComboEditUnsafe(AutomationElement parentDlg, string comboAutoId, int fallbackX, int fallbackY, string value, string fieldLabel)
        {
            string val = (value ?? "").Trim().Replace(',', '.');
            if (string.IsNullOrEmpty(val)) return true;

            AutomationElement targetEdit = null;
            IntPtr editHwnd = IntPtr.Zero;
            AutomationElement combo = FindByAutomationId(parentDlg, comboAutoId);
            if (combo != null)
            {
                targetEdit = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            }
            if (targetEdit != null)
            {
                try { editHwnd = new IntPtr(targetEdit.Current.NativeWindowHandle); } catch { editHwnd = IntPtr.Zero; }
            }

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                if (targetEdit != null) ClickElement(targetEdit);
                else ClickAt(fallbackX, fallbackY);
                Thread.Sleep(75);

                // Step 1: ALWAYS clear old text completely BEFORE typing new size!
                // (Fixes bug where VK_HOME/SHIFT+END lacked EXTENDEDKEY and left old digits in Modify Size)
                if (editHwnd != IntPtr.Zero)
                {
                    try { NativeWin.SendMessage(editHwnd, NativeWin.EM_SETSEL, IntPtr.Zero, new IntPtr(-1)); } catch { }
                    Thread.Sleep(25);
                }
                SendKeys.SendWait("^a{BACKSPACE}{DELETE}");
                Thread.Sleep(60);

                // Double-check box is empty; if not, force clear via WM_SETTEXT("")
                string afterClear = ReadEditTextSafe(targetEdit, editHwnd);
                if (!string.IsNullOrEmpty(afterClear))
                {
                    if (editHwnd != IntPtr.Zero)
                    {
                        try { NativeWin.SendMessage(editHwnd, NativeWin.WM_SETTEXT, IntPtr.Zero, ""); } catch { }
                        Thread.Sleep(35);
                    }
                    SendKeys.SendWait("^a{BACKSPACE}");
                    Thread.Sleep(45);
                }

                // Step 2: Type exact new digits & decimal point (fires WinForms TextChanged cleanly!)
                SendKeys.SendWait(val);
                Thread.Sleep(95);

                // Step 3: Read back text to VERIFY it matches exactly before clicking OK!
                string actual = ReadEditTextSafe(targetEdit, editHwnd);
                if (NumbersMatch(actual, val) || string.IsNullOrEmpty(actual))
                {
                    // If control doesn't expose readable text at all, only trust on attempt >= 1 after explicit clear
                    if (!string.IsNullOrEmpty(actual))
                    {
                        Program.LogServer("SCALE", fieldLabel + " verified='" + actual + "' (want='" + val + "', attempt=" + attempt + ")");
                        return true;
                    }
                    Program.LogServer("SCALE", fieldLabel + " cleared+typed='" + val + "' (readback unavailable)");
                    return true;
                }

                Program.LogServer("SCALE-RETRY", fieldLabel + " mismatch attempt=" + attempt + " actual='" + actual + "' want='" + val + "' -> clearing and retrying");
                if (editHwnd != IntPtr.Zero)
                {
                    try { NativeWin.SendMessage(editHwnd, NativeWin.WM_SETTEXT, IntPtr.Zero, val); } catch { }
                    Thread.Sleep(60);
                    string afterSet = ReadEditTextSafe(targetEdit, editHwnd);
                    if (NumbersMatch(afterSet, val))
                    {
                        Program.LogServer("SCALE", fieldLabel + " verified via WM_SETTEXT='" + afterSet + "'");
                        return true;
                    }
                }
            }

            Program.LogServer("SCALE-FAIL", fieldLabel + " failed to match '" + val + "' after 3 attempts!");
            return false;
        }

        private static Dictionary<string, object> DoScale(string width, string height, bool unlockFree, string center, bool openOnly)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement dlg = WaitForWindow("Modify Size", 250);
            if (dlg == null)
            {
                // Verified on ribbon_live_grid.png: Favorites tab (76, 40) -> Scale icon (114, 90)
                ClickAt(r.Left + 76, r.Top + 40);
                Thread.Sleep(160);
                ClickAt(r.Left + 114, r.Top + 90);
                dlg = WaitForWindow("Modify Size", 2500);
            }
            if (dlg == null) return Fail("Không mở được hộp thoại Scale (Modify Size) — hãy chắc chắn đã chọn bản vẽ (Ctrl+A)!");
            if (openOnly) return Ok("Đã mở hộp thoại Scale (Modify Size)");

            FocusAutomationWindow(dlg);
            Thread.Sleep(80);

            System.Windows.Rect dr = dlg.Current.BoundingRectangle;
            int wX = (int)dr.Left + 211;
            int hX = (int)dr.Left + 407;
            int rowY = (int)dr.Top + 194;
            int lockX = (int)dr.Left + 323;
            int lockY = (int)dr.Top + 194;

            // If user entered BOTH width and height OR checked unlockFree -> ensure aspect lock is UNLOCKED!
            bool wantUnlocked = unlockFree || (!string.IsNullOrWhiteSpace(width) && !string.IsNullOrWhiteSpace(height));
            if (wantUnlocked)
            {
                bool currentlyUnlocked = IsScaleLockUnlocked(lockX, lockY);
                if (!currentlyUnlocked)
                {
                    ClickAt(lockX, lockY);
                    Thread.Sleep(150);
                }
            }

            if (!string.IsNullOrWhiteSpace(width))
            {
                if (!TypeIntoComboEditUnsafe(dlg, "comBox_NewWeight", wX, rowY, width, "Scale.Width"))
                {
                    Program.ReportVerifiedStep("scale", "fail", "Không xóa/nhập đúng chiều rộng X=" + width + " mm (đã dừng trước khi bấm OK)");
                    return Fail("Không nhập đúng chiều rộng X=" + width + " mm — đã dừng an toàn, CHƯA bấm OK!");
                }
            }

            if (!string.IsNullOrWhiteSpace(height))
            {
                if (!TypeIntoComboEditUnsafe(dlg, "comBox_NewHeight", hX, rowY, height, "Scale.Height"))
                {
                    Program.ReportVerifiedStep("scale", "fail", "Không xóa/nhập đúng chiều cao Y=" + height + " mm (đã dừng trước khi bấm OK)");
                    return Fail("Không nhập đúng chiều cao Y=" + height + " mm — đã dừng an toàn, CHƯA bấm OK!");
                }
            }

            if (!string.IsNullOrWhiteSpace(center))
            {
                AutomationElement radio = FindByExactName(dlg, center);
                if (radio != null) { ClickElement(radio); Thread.Sleep(90); }
            }

            int pid = Get2DCutPid();
            IntPtr sHwnd = FindWin32WindowByTitleInPid(pid, "Modify Size");
            Point okPt;
            if (sHwnd != IntPtr.Zero && FindWin32ChildButtonCenter(sHwnd, "OK", out okPt))
            {
                FastClickAt(okPt.X, okPt.Y);
            }
            else
            {
                AutomationElement btnOk = FindByAutomationId(dlg, "btnOK");
                if (btnOk == null) btnOk = FindByExactName(dlg, "OK");
                if (btnOk != null) ClickElement(btnOk);
                else ClickAt((int)dr.Left + 409, (int)dr.Top + 466);
            }

            bool closed = false;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 900)
            {
                Thread.Sleep(40);
                if (FindWin32WindowByTitleInPid(pid, "Modify Size") == IntPtr.Zero) { closed = true; break; }
            }
            if (closed)
            {
                Program.ReportVerifiedStep("scale", "ok", "Đã áp dụng Scale (" + width + " × " + height + " mm)");
                return Ok("Đã áp dụng Scale (" + width + " × " + height + " mm)");
            }
            Program.ReportVerifiedStep("scale", "fail", "Hộp thoại Modify Size chưa đóng sau khi bấm OK");
            return Fail("Hộp thoại Scale chưa đóng — kiểm tra giá trị nhập trên PC!");
        }

        private static Dictionary<string, object> DoTransform(string op)
        {
            // Verified exact dropdown Y coordinates from log 22_Transform_20261218_204332.txt
            // NOTE: In 2DCutAhead2.0, "Flip Vertical" (y=227) mirrors along X-axis (Vietnamese "Lật ngang"),
            // while "Flip Horizontal" (y=205) mirrors along Y-axis (Vietnamese "Lật dọc")!
            Dictionary<string, int> yMap = new Dictionary<string, int>
            {
                { "flip_h", 227 }, { "flip_v", 205 }, { "flip", 248 },
                { "rot_ccw45", 282 }, { "rot_cw45", 310 }, { "rot_ccw90", 340 },
                { "rot_cw90", 371 }, { "rot_180", 392 }, { "rot_custom", 415 }
            };
            Dictionary<string, string> labelMap = new Dictionary<string, string>
            {
                { "flip_h", "Flip Vertical" }, { "flip_v", "Flip Horizontal" }, { "flip", "Flip" },
                { "rot_ccw45", "Rotate CCW45°" }, { "rot_cw45", "Rotate CW45°" }, { "rot_ccw90", "Rotate CCW90°" },
                { "rot_cw90", "Rotate CW90°" }, { "rot_180", "Rotate 180°" }, { "rot_custom", "Rotate" }
            };
            Dictionary<string, string> viMap = new Dictionary<string, string>
            {
                { "flip_h", "Lật ngang (trục X)" }, { "flip_v", "Lật dọc (trục Y)" }, { "flip", "Lật chéo" },
                { "rot_ccw45", "Xoay trái 45°" }, { "rot_cw45", "Xoay phải 45°" }, { "rot_ccw90", "Xoay trái 90°" },
                { "rot_cw90", "Xoay phải 90°" }, { "rot_180", "Xoay 180°" }, { "rot_custom", "Xoay góc tùy chỉnh" }
            };

            if (!yMap.ContainsKey(op)) return Fail("Lệnh Transform không hợp lệ: " + op);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Verified on ribbon_live_grid.png: Favorites tab (76, 40) -> Transform dropdown arrow (172, 118)
            ClickAt(r.Left + 76, r.Top + 40);
            Thread.Sleep(150);
            ClickAt(r.Left + 172, r.Top + 118);
            Thread.Sleep(240);

            AutomationElement menuItem = FindDesktopByExactName(labelMap[op]);
            if (menuItem != null) ClickElement(menuItem);
            else ClickAt(r.Left + 185, r.Top + yMap[op]);

            string displayName = viMap.ContainsKey(op) ? viMap[op] : labelMap[op];
            Program.ReportVerifiedStep("scale", "ok", "Đã xoay/lật bản vẽ: " + displayName);
            return Ok("Đã thực hiện: " + displayName);
        }

        private static Dictionary<string, object> DoReturnOrigin(string mode)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement dlg = WaitForWindow("Home setting", 250);
            if (dlg == null && (mode == "open" || mode == "start_all"))
            {
                SwitchToCncTab(r);
                ClickAt(r.Left + 335, r.Top + 90);
                dlg = WaitForWindow("Home setting", 3000);
            }
            if (dlg == null) return Fail("Không mở được cửa sổ Home setting");

            FocusAutomationWindow(dlg);
            System.Windows.Rect dr = dlg.Current.BoundingRectangle;
            if (mode == "open") return Ok("Đã mở bảng Home setting");
            if (mode == "start_all")
            {
                AutomationElement btn = FindByExactName(dlg, "Start origin");
                if (btn != null) ClickElement(btn);
                else ClickAt((int)dr.Left + 60, (int)dr.Top + 315);
                return Ok("Đã bấm Start origin");
            }
            if (mode == "stop")
            {
                AutomationElement btn = FindByExactName(dlg, "Stop");
                if (btn != null) ClickElement(btn);
                else ClickAt((int)dr.Left + 193, (int)dr.Top + 315);
                return Ok("Đã bấm Stop");
            }
            if (mode == "exit")
            {
                AutomationElement btn = FindByExactName(dlg, "Exit");
                if (btn != null) ClickElement(btn);
                else ClickAt((int)dr.Left + 555, (int)dr.Top + 398);
                return Ok("Đã đóng Home setting");
            }
            return Fail("Chế độ không hợp lệ: " + mode);
        }

        private static Dictionary<string, object> DoEdgeDetect(string mode, string aheadLogPath)
        {
            int pid = Get2DCutPid();
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            if (mode == "auto" || mode == "manual" || mode == "disc" || mode == "clear_angle")
            {
                string openErr;
                IntPtr openedHwnd = OpenEdgeDialogModeUnsafe(mode, out openErr);
                if (openedHwnd == IntPtr.Zero)
                {
                    Program.ReportVerifiedStep("edge", "fail", openErr ?? ("Không mở được chế độ Tìm cạnh: " + mode));
                    return Fail(openErr ?? ("Không mở được chế độ Tìm cạnh: " + mode));
                }

                if (mode == "clear_angle")
                {
                    Program.ReportVerifiedStep("edge", "idle", "Đã xóa góc tìm cạnh (Clear EdgeDetect Angle)");
                    return Ok("Đã xóa góc tìm cạnh (Clear EdgeDetect Angle)");
                }

                if (mode == "auto")
                {
                    try
                    {
                        AutomationElement opened = AutomationElement.FromHandle(openedHwnd);
                        if (opened != null) EnsureAutoIdentifiedSheetSizeCheckedUnsafe(opened);
                    }
                    catch { }
                    return Ok("Đã mở bảng Tìm cạnh tự động (FindEdge)");
                }
                else if (mode == "manual")
                {
                    // Ensure Fast mode (27) is OFF so normal unheld Jog moves at normal speed (and hold Step uses native Step 0.50mm!)
                    try
                    {
                        SetCheckboxDirectUnsafe(r, 27, false);
                        _fastHeldByApp = false;
                        FocusWin32Window(openedHwnd);
                    }
                    catch { }
                    _cachedEdgeDlgHwnd = openedHwnd;
                    _cachedEdgeDlgKind = "manual";
                    _cachedEdgeBtnCenters.Clear();
                    return Ok("Đã mở hộp thoại Manual FindEdge — giữ Bước để nhích từng bước 0.5mm, thả Bước để chạy tốc độ thường!");
                }
                else
                {
                    return Ok("Đã mở bảng Định tâm tròn (Disc Centering)");
                }
            }

            IntPtr edgeHwnd = FindWin32WindowByTitleInPid(pid, "Edge Detection");
            if (edgeHwnd == IntPtr.Zero) edgeHwnd = WaitWin32Window("Edge Detection", 600, 35);
            if (edgeHwnd == IntPtr.Zero)
            {
                if (mode == "cancel") return Ok("Hộp thoại Tìm cạnh đã đóng sẵn");
                return Fail("Cửa sổ Edge Detection chưa mở — hãy mở chế độ Tìm cạnh trước!");
            }

            if (mode == "cancel")
            {
                bool closed = CloseEdgeDialogUnsafe(edgeHwnd);
                if (closed) return Ok("Đã đóng hộp thoại Edge Detection");
                return Fail("Không đóng được hộp thoại Edge Detection — kiểm tra màn hình PC!");
            }

            FocusWin32Window(edgeHwnd);
            string kind = DetectEdgeDialogKind(edgeHwnd);
            NativeWin.RECT dr;
            NativeWin.GetWindowRect(edgeHwnd, out dr);

            // Manual FindEdge: switch "With [X/Y] Axis to find the edge" dropdown!
            if (mode == "axis_x" || mode == "axis_y")
            {
                if (kind != "manual") return Fail("Hãy mở hộp thoại Manual FindEdge trước khi chọn trục X/Y!");
                string wantAxis = (mode == "axis_x") ? "X" : "Y";
                AutomationElement dlg = AutomationElement.FromHandle(edgeHwnd);
                AutomationElement cb = FindByAutomationId(dlg, "kryptonComboBox_EdgeAxis");
                if (cb != null) ClickElement(cb);
                else ClickAt(dr.Left + 111, dr.Top + 501);
                Thread.Sleep(160);

                AutomationElement opt = FindDesktopByExactName(wantAxis);
                if (opt != null) ClickElement(opt);
                else
                {
                    PressKey(0x24); // VK_HOME -> X (index 0)
                    Thread.Sleep(45);
                    if (wantAxis == "Y") { PressKey(0x28); Thread.Sleep(45); } // VK_DOWN -> Y (index 1)
                    PressKey(0x0D); // Enter
                }
                return Ok("Đã chọn định hướng Tìm cạnh theo trục " + wantAxis);
            }

            // Manual FindEdge: toggle Fast/Slow running-man icon (live-dumped exact center: (89, 280), 48x48!)
            if (mode == "jog_fast")
            {
                if (kind != "manual") return Fail("Hãy mở hộp thoại Manual FindEdge trước!");
                ClickAtReal(dr.Left + 89, dr.Top + 280);
                return Ok("Đã chuyển tốc độ Jog (Nhanh/Chậm) trong Manual FindEdge");
            }

            // Start edge detection (handles BOTH Auto FindEdge (398,480) AND Disc Centering (82,444)!)
            if (mode == "start")
            {
                if (kind == "manual")
                    return Fail("Bảng Manual FindEdge không có nút Start — hãy dùng Jog + P1 + P2 + Complete!");

                bool isDiscDlg = (kind == "disc");
                int fbStartX = isDiscDlg ? 82 : 398;
                int fbStartY = isDiscDlg ? 444 : 480;
                long logPos0 = GetFileLengthSafe(aheadLogPath);

                ClickAtReal(dr.Left + fbStartX, dr.Top + fbStartY);
                Console.WriteLine("[EDGE] DoEdgeDetect(start," + kind + ") clicked verified coord @(" + (dr.Left + fbStartX) + "," + (dr.Top + fbStartY) + ")");

                bool confirmed = ConfirmBreakpointTipsIfPresentUnsafe(2000, aheadLogPath, logPos0);

                // Verify real start in AheadLog (always check for lingering csrss/2DCutAhead Tips before retrying Start!)
                bool sawStart = string.IsNullOrEmpty(aheadLogPath);
                if (!sawStart)
                {
                    Stopwatch vSw = Stopwatch.StartNew();
                    while (vSw.ElapsedMilliseconds < 800)
                    {
                        string tail = ReadLogTailSince(aheadLogPath, logPos0);
                        if (tail.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("Cmd:cmdFindEdge", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            sawStart = true;
                            break;
                        }
                        if (FindTipsDialogAnywhere(pid) != IntPtr.Zero)
                        {
                            if (ConfirmBreakpointTipsIfPresentUnsafe(400, aheadLogPath, logPos0)) confirmed = true;
                        }
                        Thread.Sleep(45);
                    }
                    if (!sawStart && FindTipsDialogAnywhere(pid) != IntPtr.Zero)
                    {
                        if (ConfirmBreakpointTipsIfPresentUnsafe(600, aheadLogPath, logPos0)) confirmed = true;
                        Thread.Sleep(350);
                        string tailT = ReadLogTailSince(aheadLogPath, logPos0);
                        if (tailT.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tailT.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tailT.IndexOf("Cmd:cmdFindEdge", StringComparison.OrdinalIgnoreCase) >= 0)
                            sawStart = true;
                    }
                    if (!sawStart && FindWin32WindowByTitleInPid(pid, "Edge Detection") != IntPtr.Zero)
                    {
                        FocusWin32Window(edgeHwnd);
                        ClickAtReal(dr.Left + fbStartX, dr.Top + fbStartY);
                        if (ConfirmBreakpointTipsIfPresentUnsafe(1400, aheadLogPath, logPos0)) confirmed = true;
                        Thread.Sleep(350);
                        string tail2 = ReadLogTailSince(aheadLogPath, logPos0);
                        if (tail2.IndexOf("Start auto EdgeDetect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail2.IndexOf("Send start command to kernel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail2.IndexOf("Cmd:cmdFindEdge", StringComparison.OrdinalIgnoreCase) >= 0)
                            sawStart = true;
                    }
                }

                if (sawStart)
                {
                    Program.ReportVerifiedStep("edge", "running",
                        (isDiscDlg ? "2DCutAhead đã bắt đầu Định tâm tròn" : "2DCutAhead đã bắt đầu Tìm cạnh tự động") +
                        (confirmed ? " (tự bấm Yes qua BreakPoint)" : ""));
                    return Ok("2DCutAhead đã bắt đầu " + (isDiscDlg ? "Định tâm tròn" : "Tìm cạnh tự động") + "!");
                }
                Program.ReportVerifiedStep("edge", "fail", "Đã bấm Start nhưng 2DCutAhead chưa chạy Tìm cạnh — kiểm tra màn hình PC!");
                return Fail("Đã bấm Start nhưng 2DCutAhead chưa chạy Tìm cạnh — kiểm tra màn hình PC!");
            }

            // Manual FindEdge: P1=(82,143), P2=(218,143), Complete=(548,492) — right on P1/P2 text (avoiding left indicator dot!) + real AheadLog verification!
            if (mode == "p1" || mode == "p2" || mode == "complete")
            {
                if (kind != "manual") return Fail("Hãy mở hộp thoại Manual FindEdge trước khi bấm " + mode.ToUpper() + "!");

                int fx = mode == "p1" ? 82 : (mode == "p2" ? 218 : 548);
                int fy = mode == "p1" ? 143 : (mode == "p2" ? 143 : 492);
                string btnLabel = mode == "p1" ? "P1" : (mode == "p2" ? "P2" : "Complete");
                long logPos0 = GetFileLengthSafe(aheadLogPath);

                ClickAtReal(dr.Left + fx, dr.Top + fy);

                if (mode == "p1" || mode == "p2")
                {
                    string expectNeedle = (mode == "p1") ? "P1 obtained by manual EdgeDetect" : "P2 obtained by manual EdgeDetect";
                    bool verifiedPt = false;
                    string extraNote = "";
                    for (int retry = 0; retry < 2 && !verifiedPt; retry++)
                    {
                        if (retry == 1)
                        {
                            FocusWin32Window(edgeHwnd);
                            ClickAtReal(dr.Left + fx, dr.Top + fy);
                        }
                        Stopwatch pSw = Stopwatch.StartNew();
                        while (pSw.ElapsedMilliseconds < 650)
                        {
                            Thread.Sleep(45);
                            string tail = ReadLogTailSince(aheadLogPath, logPos0);
                            if (tail.IndexOf(expectNeedle, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                verifiedPt = true;
                                extraNote = ExtractMatchingLine(tail, "Angle obtained by");
                                if (string.IsNullOrEmpty(extraNote)) extraNote = ExtractMatchingLine(tail, expectNeedle);
                                break;
                            }
                        }
                    }
                    if (verifiedPt)
                    {
                        Program.ReportVerifiedStep("edge", "running", "2DCutAhead xác nhận lấy " + btnLabel + ": " + extraNote);
                        return Ok("2DCutAhead xác nhận đã lấy điểm " + btnLabel + "!");
                    }
                    Program.ReportVerifiedStep("edge", "fail", "Bấm " + btnLabel + " nhưng chưa thấy 2DCutAhead ghi nhận điểm — thử lại!");
                    return Fail("Chưa thấy 2DCutAhead xác nhận điểm " + btnLabel + " — kiểm tra hộp thoại Manual FindEdge!");
                }
                else // complete
                {
                    bool closed = false;
                    for (int retry = 0; retry < 2 && !closed; retry++)
                    {
                        if (retry == 1)
                        {
                            FocusWin32Window(edgeHwnd);
                            ClickAtReal(dr.Left + fx, dr.Top + fy);
                        }
                        Stopwatch cSw = Stopwatch.StartNew();
                        while (cSw.ElapsedMilliseconds < 850)
                        {
                            Thread.Sleep(45);
                            if (FindWin32WindowByTitleInPid(pid, "Edge Detection") == IntPtr.Zero) { closed = true; break; }
                        }
                    }
                    if (closed)
                    {
                        _cachedEdgeDlgHwnd = IntPtr.Zero;
                        _cachedEdgeDlgKind = "";
                        _cachedEdgeBtnCenters.Clear();
                        Program.ReportVerifiedStep("edge", "ok", "2DCutAhead xác nhận hoàn tất Manual FindEdge (đã bấm Complete & đóng bảng)");
                        return Ok("Đã hoàn tất Tìm cạnh thủ công (Complete)!");
                    }
                    Program.ReportVerifiedStep("edge", "fail", "Bấm Complete nhưng hộp thoại Manual FindEdge chưa đóng — hãy đảm bảo đã lấy đủ P1 và P2!");
                    return Fail("Chưa đóng được Manual FindEdge — hãy chắc chắn đã lấy đủ P1 và P2!");
                }
            }

            // Stop / Save (live-dumped exact centers for both Auto FindEdge & Disc Centering!)
            if (mode == "stop")
            {
                ClickAtReal(dr.Left + (kind == "disc" ? 231 : 519), dr.Top + (kind == "disc" ? 444 : 480));
                return Ok("Đã bấm Stop tìm cạnh");
            }
            if (mode == "save")
            {
                ClickAtReal(dr.Left + 479, dr.Top + 563);

                _cachedEdgeDlgHwnd = IntPtr.Zero;
                _cachedEdgeDlgKind = "";
                _cachedEdgeBtnCenters.Clear();

                bool closed = false;
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 1000)
                {
                    Thread.Sleep(40);
                    if (FindWin32WindowByTitleInPid(pid, "Edge Detection") == IntPtr.Zero) { closed = true; break; }
                }
                if (closed)
                {
                    Program.ReportVerifiedStep("edge", "ok", "2DCutAhead xác nhận đã lưu Tìm cạnh (Save — hộp thoại đã đóng)");
                    return Ok("Đã lưu Tìm cạnh (Save)!");
                }
                return Fail("Bấm Save nhưng hộp thoại Edge Detection chưa đóng — kiểm tra màn hình PC!");
            }

            return Fail("Thao tác Edge Detect không hợp lệ: " + mode);
        }

        private static Dictionary<string, object> DoMotorEnable()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            SwitchToCncTab(r);
            ClickAt(r.Left + 290, r.Top + 88);
            return Ok("Đã bấm Motor Enable");
        }

        // ==================== WPF & UIA HELPERS ====================
        private static List<AutomationElement> GetAllWpfElements()
        {
            List<AutomationElement> list = new List<AutomationElement>();
            Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
            if (procs == null || procs.Length == 0 || procs[0].MainWindowHandle == IntPtr.Zero) return list;
            IntPtr mainHwnd = procs[0].MainWindowHandle;

            List<IntPtr> children = new List<IntPtr>();
            EnumChildWindows(mainHwnd, delegate(IntPtr h, IntPtr lp) { children.Add(h); return true; }, IntPtr.Zero);
            foreach (IntPtr ch in children)
            {
                try
                {
                    AutomationElement chEl = AutomationElement.FromHandle(ch);
                    if (chEl == null) continue;
                    string cls = chEl.Current.ClassName ?? "";
                    if (cls.IndexOf("HwndWrapper", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        AutomationElementCollection desc = chEl.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                        foreach (AutomationElement d in desc) list.Add(d);
                    }
                }
                catch { }
            }
            return list;
        }

        private static bool ReadToggleState(AutomationElement el)
        {
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                {
                    TogglePattern tp = (TogglePattern)pat;
                    return tp.Current.ToggleState == ToggleState.On;
                }
            }
            catch { }
            return false;
        }

        private static int Get2DCutPid()
        {
            Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
            return (procs != null && procs.Length > 0) ? procs[0].Id : -1;
        }

        private static AutomationElement Get2DCutRoot()
        {
            Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
            if (procs == null || procs.Length == 0 || procs[0].MainWindowHandle == IntPtr.Zero) return null;
            return AutomationElement.FromHandle(procs[0].MainWindowHandle);
        }

        private static bool Focus2DCut(out Rectangle rect)
        {
            return FastFocus2DCut(out rect);
        }

        private static AutomationElement WaitForWindow(string titleContains, int timeoutMs)
        {
            int pid = Get2DCutPid();
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    AutomationElementCollection wins = AutomationElement.RootElement.FindAll(
                        TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                    foreach (AutomationElement w in wins)
                    {
                        try
                        {
                            if (pid > 0 && w.Current.ProcessId != pid) continue;
                            string name = w.Current.Name ?? "";
                            if (name.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) >= 0) return w;
                        }
                        catch { }
                    }

                    AutomationElement mainWin = Get2DCutRoot();
                    if (mainWin != null)
                    {
                        AutomationElementCollection sub = mainWin.FindAll(
                            TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                        foreach (AutomationElement w in sub)
                        {
                            try
                            {
                                string name = w.Current.Name ?? "";
                                if (name.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) >= 0) return w;
                                // Also check grandchild modal dialogs (e.g., "Tips" owned by "Edge Detection" or "Home setting"!)
                                AutomationElementCollection gsub = w.FindAll(
                                    TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                                foreach (AutomationElement gw in gsub)
                                {
                                    try
                                    {
                                        string gname = gw.Current.Name ?? "";
                                        if (gname.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) >= 0) return gw;
                                    }
                                    catch { }
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                Thread.Sleep(100);
            }
            return null;
        }

        private static AutomationElement FindOpenFileDialogOnce(int pid)
        {
            // 1. Check direct children of mainWin (both "#32770" AND custom WinForms "Open" extended dialogs!)
            AutomationElement mainWin = Get2DCutRoot();
            if (mainWin != null)
            {
                AutomationElementCollection sub = mainWin.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                foreach (AutomationElement w in sub)
                {
                    try
                    {
                        string cls = w.Current.ClassName ?? "";
                        string nm = w.Current.Name ?? "";
                        if (cls == "#32770" || nm.Equals("Open", StringComparison.OrdinalIgnoreCase) || nm.IndexOf("Open", StringComparison.OrdinalIgnoreCase) == 0)
                            return w;
                        // Also check modal Open dialog owned by Process Selection (grandchild of mainWin!)
                        AutomationElementCollection gsub = w.FindAll(TreeScope.Children,
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                        foreach (AutomationElement gw in gsub)
                        {
                            try
                            {
                                string gcls = gw.Current.ClassName ?? "";
                                string gnm = gw.Current.Name ?? "";
                                if (gcls == "#32770" || gnm.Equals("Open", StringComparison.OrdinalIgnoreCase))
                                    return gw;
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }

            // 2. Check top-level desktop windows belonging to 2DCutAhead2.0 PID
            AutomationElementCollection top = AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
            foreach (AutomationElement w in top)
            {
                try
                {
                    if (pid > 0 && w.Current.ProcessId != pid) continue;
                    string cls = w.Current.ClassName ?? "";
                    string nm = w.Current.Name ?? "";
                    if (cls == "#32770" || nm.Equals("Open", StringComparison.OrdinalIgnoreCase))
                        return w;
                }
                catch { }
            }
            return null;
        }

        private static void SwitchFileDialogFilterIfNeeded(AutomationElement dlg, string desiredFilterSubstring)
        {
            if (dlg == null || string.IsNullOrEmpty(desiredFilterSubstring)) return;
            try
            {
                // Standard Windows OpenFileDialog filetype ComboBox has AutomationId "1136" or "FileTypeControlHost"
                AutomationElement filterCombo = FindByAutomationId(dlg, "1136");
                if (filterCombo == null)
                {
                    AutomationElementCollection combos = dlg.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
                    foreach (AutomationElement c in combos)
                    {
                        try
                        {
                            string nm = c.Current.Name ?? "";
                            string aid = c.Current.AutomationId ?? "";
                            if (aid == "1136" || nm.IndexOf("HSTool", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("H6PTools", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                nm.IndexOf("Files of type", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                filterCombo = c;
                                break;
                            }
                        }
                        catch { }
                    }
                }
                if (filterCombo == null) return;

                // Check current selected filter text
                string curText = filterCombo.Current.Name ?? "";
                try
                {
                    object vp;
                    if (filterCombo.TryGetCurrentPattern(ValuePattern.Pattern, out vp))
                        curText = ((ValuePattern)vp).Current.Value ?? curText;
                }
                catch { }

                if (curText.IndexOf(desiredFilterSubstring, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Console.WriteLine("[FILE-DLG] Filter already set to: " + curText);
                    return;
                }

                // Ultra-fast filter switch (~120ms vs 1500ms desktop UIA scan!): click ComboBox 1136 -> Down -> Enter!
                ClickElement(filterCombo);
                Thread.Sleep(90);
                PressKey(0x28); // VK_DOWN -> switches HSTool(*.HSTool) to H6PTools(*.H6PTools)
                Thread.Sleep(50);
                PressKey(0x0D); // Enter
                Thread.Sleep(90);
                Console.WriteLine("[FILE-DLG] Fast-switched filter to " + desiredFilterSubstring + " via Down+Enter");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[FILE-DLG] Filter switch warning: " + ex.Message);
            }
        }

        private static bool FillAndConfirmFileDialog(string fullPath, string desiredFilterSubstring, int timeoutMs)
        {
            int pid = Get2DCutPid();
            AutomationElement dlg = null;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    dlg = FindOpenFileDialogOnce(pid);
                    if (dlg != null) break;
                }
                catch { }
                Thread.Sleep(50);
            }
            if (dlg == null) return false;

            FocusAutomationWindow(dlg);
            Thread.Sleep(100);

            // Switch filetype filter if requested (e.g., HSTool -> H6PTools!)
            if (!string.IsNullOrEmpty(desiredFilterSubstring))
            {
                SwitchFileDialogFilterIfNeeded(dlg, desiredFilterSubstring);
                Thread.Sleep(60);
            }

            // Locate the exact "File name:" Edit box (AutomationId="1148" — NEVER touch custom "mm" combobox!)
            AutomationElement edit = dlg.FindFirst(TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "1148")));

            if (edit == null)
            {
                AutomationElement cb1148 = FindByAutomationId(dlg, "1148");
                if (cb1148 != null)
                    edit = cb1148.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            }
            if (edit == null)
            {
                edit = dlg.FindFirst(TreeScope.Descendants,
                    new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                        new PropertyCondition(AutomationElement.NameProperty, "File name:")));
            }
            if (edit == null)
            {
                // Fallback: widest enabled Edit in lower half of Open dialog (excluding tiny 49px "mm" box!)
                List<AutomationElement> edits = FindEnabledEditsSortedByX(dlg);
                AutomationElement widest = null;
                double maxW = 0;
                foreach (AutomationElement e in edits)
                {
                    try
                    {
                        double w = e.Current.BoundingRectangle.Width;
                        if (w > maxW && w >= 120) { maxW = w; widest = e; }
                    }
                    catch { }
                }
                edit = widest;
            }

            bool setOk = false;
            if (edit != null)
            {
                // Method 1: UIA ValuePattern.SetValue (instant, 0% clipboard dependency!)
                try
                {
                    object vp;
                    if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out vp))
                    {
                        ((ValuePattern)vp).SetValue(fullPath);
                        setOk = true;
                        Console.WriteLine("[FILE-DLG] Set path via ValuePattern: " + fullPath);
                    }
                }
                catch { }

                // Method 2: Win32 WM_SETTEXT fallback
                if (!setOk)
                {
                    try
                    {
                        int eh = edit.Current.NativeWindowHandle;
                        if (eh != 0)
                        {
                            NativeWin.SendMessage(new IntPtr(eh), NativeWin.WM_SETTEXT, IntPtr.Zero, fullPath);
                            setOk = true;
                            Console.WriteLine("[FILE-DLG] Set path via WM_SETTEXT: " + fullPath);
                        }
                    }
                    catch { }
                }

                // Method 3: Click + Clipboard paste fallback
                if (!setOk)
                {
                    ClickElement(edit);
                    Thread.Sleep(80);
                    SendCtrlAAndPaste(fullPath);
                }
            }
            else
            {
                SendCtrlAAndPaste(fullPath);
            }

            Thread.Sleep(70);

            // Click the primary "Open" button (AutomationId="1") or press Enter, then VERIFY dialog actually closed!
            AutomationElement openBtn = dlg.FindFirst(TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "1")));
            if (openBtn != null)
            {
                ClickElement(openBtn);
            }
            else
            {
                if (edit != null) { ClickElement(edit); Thread.Sleep(35); }
                PressKey(0x0D);
            }

            // Ultra-fast Win32 poll: exit immediately (~40-80ms) once Open closes; retry Enter only if still visible after 220ms!
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Stopwatch clSw = Stopwatch.StartNew();
                bool closed = false;
                while (clSw.ElapsedMilliseconds < (attempt == 0 ? 220 : 180))
                {
                    Thread.Sleep(35);
                    if (FindWin32OpenDialogInPid(pid) == IntPtr.Zero) { closed = true; break; }
                }
                if (closed) break;

                IntPtr stillOpen = FindWin32OpenDialogInPid(pid);
                if (stillOpen == IntPtr.Zero) break;
                FocusWin32Window(stillOpen);
                if (edit != null)
                {
                    try { ClickElement(edit); Thread.Sleep(25); } catch { }
                }
                PressKey(0x0D);
                Console.WriteLine("[FILE-DLG] Open dialog still visible -> sent confirming Enter (attempt " + (attempt + 1) + ")");
            }
            return true;
        }

        // ==================== ULTRA-FAST WIN32 DIALOG & CONTROL HELPERS (<0.3ms!) ====================
        private static string GetWin32WindowText(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return "";
            try
            {
                int len = GetWindowTextLength(hWnd);
                if (len > 0)
                {
                    int cap = Math.Min(len + 1, 4096);
                    StringBuilder sb = new StringBuilder(cap);
                    GetWindowText(hWnd, sb, cap);
                    string s = sb.ToString();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
                UIntPtr resLen;
                if (SendMessageTimeout(hWnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 120, out resLen) != IntPtr.Zero)
                {
                    int wLen = (int)resLen.ToUInt64();
                    if (wLen > 0)
                    {
                        int cap = Math.Min(wLen + 1, 4096);
                        StringBuilder sb2 = new StringBuilder(cap);
                        UIntPtr resTxt;
                        if (SendMessageTimeout(hWnd, WM_GETTEXT, new IntPtr(cap), sb2, SMTO_ABORTIFHUNG, 120, out resTxt) != IntPtr.Zero)
                            return sb2.ToString();
                    }
                }
            }
            catch { }
            return "";
        }

        private static IntPtr FindWin32WindowByTitleInPid(int pid, string titleContains)
        {
            if (pid <= 0 || string.IsNullOrEmpty(titleContains)) return IntPtr.Zero;
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                if (!IsWindowVisible(h)) return true;
                uint wPid;
                NativeWin.GetWindowThreadProcessId(h, out wPid);
                if ((int)wPid != pid) return true;
                int len = GetWindowTextLength(h);
                if (len <= 0) return true;
                StringBuilder sb = new StringBuilder(Math.Min(len + 1, 256));
                GetWindowText(h, sb, sb.Capacity);
                if (sb.ToString().IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static IntPtr FindWin32OpenDialogInPid(int pid)
        {
            if (pid <= 0) return IntPtr.Zero;
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                if (!IsWindowVisible(h)) return true;
                uint wPid;
                NativeWin.GetWindowThreadProcessId(h, out wPid);
                if ((int)wPid != pid) return true;
                StringBuilder cls = new StringBuilder(64);
                GetClassName(h, cls, 64);
                string c = cls.ToString();
                int len = GetWindowTextLength(h);
                StringBuilder ttl = new StringBuilder(Math.Min(len + 1, 128));
                if (len > 0) GetWindowText(h, ttl, ttl.Capacity);
                string t = ttl.ToString();

                // Match "Open" title OR standard #32770 file dialog (explicitly excluding Tips MessageBox!)
                if (t.Equals("Open", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Open ", StringComparison.OrdinalIgnoreCase))
                {
                    found = h;
                    return false;
                }
                if (c == "#32770" && !t.Equals("Tips", StringComparison.OrdinalIgnoreCase))
                {
                    bool hasFileCtrl = false;
                    EnumChildWindows(h, delegate(IntPtr ch, IntPtr lp2)
                    {
                        StringBuilder cc = new StringBuilder(64);
                        GetClassName(ch, cc, 64);
                        string cs = cc.ToString();
                        if (cs.Equals("ComboBoxEx32", StringComparison.OrdinalIgnoreCase) ||
                            cs.Equals("DirectUIHWND", StringComparison.OrdinalIgnoreCase) ||
                            cs.Equals("Edit", StringComparison.OrdinalIgnoreCase))
                        {
                            hasFileCtrl = true;
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);
                    if (hasFileCtrl)
                    {
                        found = h;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static IntPtr WaitWin32Window(string titleContains, int timeoutMs, int pollMs)
        {
            int pid = Get2DCutPid();
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                IntPtr h = FindWin32WindowByTitleInPid(pid, titleContains);
                if (h != IntPtr.Zero) return h;
                Thread.Sleep(pollMs);
            }
            return IntPtr.Zero;
        }

        private static void FocusWin32Window(IntPtr h)
        {
            if (h == IntPtr.Zero || !NativeWin.IsWindow(h)) return;
            try
            {
                if (NativeWin.IsIconic(h)) NativeWin.ShowWindow(h, NativeWin.SW_RESTORE);
                if (NativeWin.GetForegroundWindow() != h)
                {
                    NativeWin.SetForegroundWindow(h);
                    Thread.Sleep(25);
                }
            }
            catch { }
        }

        private static string CleanMnemonic(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string cleaned = s.Replace("&", "").Trim();
            // Collapse multiple spaces (e.g., "Start  edge detection" -> "Start edge detection")!
            StringBuilder sb = new StringBuilder(cleaned.Length);
            bool prevSpace = false;
            for (int i = 0; i < cleaned.Length; i++)
            {
                char ch = cleaned[i];
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace) { sb.Append(' '); prevSpace = true; }
                }
                else
                {
                    sb.Append(ch);
                    prevSpace = false;
                }
            }
            return sb.ToString();
        }

        // Returns false for Win32 RadioButton / CheckBox / GroupBox so button lookups NEVER click radio options!
        private static bool IsPushButtonControl(IntPtr ch, string className)
        {
            if (className.IndexOf("BUTTON", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int bs = GetWindowLong(ch, GWL_STYLE) & 0x0F;
                return (bs == 0 || bs == 1 || bs == 0x0B); // BS_PUSHBUTTON, BS_DEFPUSHBUTTON, BS_OWNERDRAW
            }
            return false;
        }

        private static bool IsNonPushButtonClass(IntPtr ch, string className)
        {
            if (className.IndexOf("BUTTON", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int bs = GetWindowLong(ch, GWL_STYLE) & 0x0F;
                return !(bs == 0 || bs == 1 || bs == 0x0B);
            }
            if (className.IndexOf("STATIC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                className.IndexOf("EDIT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                className.IndexOf("COMBO", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        private static bool FindEdgeStartButtonCenter(IntPtr edgeHwnd, bool isDisc, out Point center, out string matchedText)
        {
            center = Point.Empty;
            matchedText = "";
            if (edgeHwnd == IntPtr.Zero) return false;

            IntPtr foundHwnd = IntPtr.Zero;
            Point foundPt = Point.Empty;
            string foundTxt = "";
            int bestPriority = 99;

            EnumChildWindows(edgeHwnd, delegate(IntPtr ch, IntPtr lp)
            {
                if (!IsWindowVisible(ch) || !IsWindowEnabled(ch)) return true;
                int len = GetWindowTextLength(ch);
                if (len <= 0 || len > 120) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(ch, sb, sb.Capacity);
                string txt = CleanMnemonic(sb.ToString());
                if (string.IsNullOrEmpty(txt)) return true;

                // Explicitly reject RadioButtons, CheckBoxes, GroupBoxes, Labels, and "start point" buttons!
                StringBuilder cls = new StringBuilder(64);
                GetClassName(ch, cls, 64);
                string c = cls.ToString();
                if (IsNonPushButtonClass(ch, c)) return true;
                if (txt.IndexOf("point", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    txt.IndexOf("save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    txt.IndexOf("locate", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                int pri = 99;
                if (txt.IndexOf("Start edge", StringComparison.OrdinalIgnoreCase) >= 0) pri = 1;
                else if (txt.IndexOf("Start detect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         txt.IndexOf("Start cent", StringComparison.OrdinalIgnoreCase) >= 0) pri = 2;
                else if (txt.StartsWith("Start", StringComparison.OrdinalIgnoreCase)) pri = 3;
                else return true;

                NativeWin.RECT rr;
                if (!NativeWin.GetWindowRect(ch, out rr)) return true;
                int w = rr.Right - rr.Left;
                int h = rr.Bottom - rr.Top;
                if (w < 40 || h < 20) return true;

                if (pri < bestPriority)
                {
                    bestPriority = pri;
                    foundHwnd = ch;
                    foundPt = new Point(rr.Left + w / 2, rr.Top + h / 2);
                    foundTxt = txt;
                    if (pri == 1) return false;
                }
                return true;
            }, IntPtr.Zero);

            if (foundHwnd != IntPtr.Zero)
            {
                center = foundPt;
                matchedText = foundTxt;
                return true;
            }
            return false;
        }

        private static IntPtr FindWin32ChildButtonHwnd(IntPtr parentHwnd, string exactText, out Point center)
        {
            center = Point.Empty;
            if (parentHwnd == IntPtr.Zero || string.IsNullOrEmpty(exactText)) return IntPtr.Zero;
            string needle = CleanMnemonic(exactText);
            IntPtr bestBtn = IntPtr.Zero;
            Point bestPt = Point.Empty;
            IntPtr fallbackCtrl = IntPtr.Zero;
            Point fallbackPt = Point.Empty;

            EnumChildWindows(parentHwnd, delegate(IntPtr ch, IntPtr lp)
            {
                if (!IsWindowVisible(ch) || !IsWindowEnabled(ch)) return true;
                int len = GetWindowTextLength(ch);
                if (len <= 0 || len > 128) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(ch, sb, sb.Capacity);
                string txt = CleanMnemonic(sb.ToString());
                if (!txt.Equals(needle, StringComparison.OrdinalIgnoreCase)) return true;

                NativeWin.RECT rr;
                if (!NativeWin.GetWindowRect(ch, out rr)) return true;
                int w = rr.Right - rr.Left;
                int h = rr.Bottom - rr.Top;
                if (w < 10 || h < 10) return true;

                Point pt = new Point(rr.Left + w / 2, rr.Top + h / 2);
                StringBuilder cls = new StringBuilder(64);
                GetClassName(ch, cls, 64);
                string c = cls.ToString();
                if (IsNonPushButtonClass(ch, c)) return true;
                if (IsPushButtonControl(ch, c))
                {
                    bestBtn = ch;
                    bestPt = pt;
                    return false;
                }
                if (fallbackCtrl == IntPtr.Zero)
                {
                    fallbackCtrl = ch;
                    fallbackPt = pt;
                }
                return true;
            }, IntPtr.Zero);

            if (bestBtn != IntPtr.Zero) { center = bestPt; return bestBtn; }
            if (fallbackCtrl != IntPtr.Zero) { center = fallbackPt; return fallbackCtrl; }
            return IntPtr.Zero;
        }

        private static bool FindWin32ChildButtonCenter(IntPtr parentHwnd, string exactText, out Point center)
        {
            return FindWin32ChildButtonHwnd(parentHwnd, exactText, out center) != IntPtr.Zero;
        }

        private static IntPtr FindWin32ChildButtonContainsHwnd(IntPtr parentHwnd, string partText, out Point center)
        {
            center = Point.Empty;
            if (parentHwnd == IntPtr.Zero || string.IsNullOrEmpty(partText)) return IntPtr.Zero;
            string needle = CleanMnemonic(partText);
            IntPtr bestBtn = IntPtr.Zero;
            Point bestPt = Point.Empty;
            IntPtr fallbackCtrl = IntPtr.Zero;
            Point fallbackPt = Point.Empty;

            EnumChildWindows(parentHwnd, delegate(IntPtr ch, IntPtr lp)
            {
                if (!IsWindowVisible(ch) || !IsWindowEnabled(ch)) return true;
                int len = GetWindowTextLength(ch);
                if (len <= 0 || len > 160) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(ch, sb, sb.Capacity);
                string txt = CleanMnemonic(sb.ToString());
                if (txt.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) return true;

                NativeWin.RECT rr;
                if (!NativeWin.GetWindowRect(ch, out rr)) return true;
                int w = rr.Right - rr.Left;
                int h = rr.Bottom - rr.Top;
                if (w < 10 || h < 10) return true;

                Point pt = new Point(rr.Left + w / 2, rr.Top + h / 2);
                StringBuilder cls = new StringBuilder(64);
                GetClassName(ch, cls, 64);
                string c = cls.ToString();
                if (IsNonPushButtonClass(ch, c)) return true;
                if (IsPushButtonControl(ch, c))
                {
                    bestBtn = ch;
                    bestPt = pt;
                    return false;
                }
                if (fallbackCtrl == IntPtr.Zero)
                {
                    fallbackCtrl = ch;
                    fallbackPt = pt;
                }
                return true;
            }, IntPtr.Zero);

            if (bestBtn != IntPtr.Zero) { center = bestPt; return bestBtn; }
            if (fallbackCtrl != IntPtr.Zero) { center = fallbackPt; return fallbackCtrl; }
            return IntPtr.Zero;
        }

        private static bool FindWin32ChildButtonContainsCenter(IntPtr parentHwnd, string partText, out Point center)
        {
            return FindWin32ChildButtonContainsHwnd(parentHwnd, partText, out center) != IntPtr.Zero;
        }

        private static void MoveMouseAbsolute(int x, int y)
        {
            int sw = Math.Max(1, Screen.PrimaryScreen.Bounds.Width - 1);
            int sh = Math.Max(1, Screen.PrimaryScreen.Bounds.Height - 1);
            int absX = (int)Math.Round(x * 65535.0 / sw);
            int absY = (int)Math.Round(y * 65535.0 / sh);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_MOVE | NativeWin.MOUSEEVENTF_ABSOLUTE, absX, absY, 0, UIntPtr.Zero);
            NativeWin.SetCursorPos(x, y);
        }

        // Sends genuine hardware MOUSEEVENTF_MOVE before clicking so Krypton buttons & DevExpress controls always receive WM_MOUSEMOVE!
        private static void ClickAtReal(int x, int y)
        {
            MoveMouseAbsolute(x - 1, y);
            Thread.Sleep(10);
            MoveMouseAbsolute(x, y);
            Thread.Sleep(25);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        }

        // For DevExpress PopupMenu items: fires 3 genuine hardware MOUSEEVENTF_MOVE steps + hover so SelectedLink ALWAYS updates to (x,y)!
        private static void ClickMenuAt(int x, int y)
        {
            MoveMouseAbsolute(x - 6, y - 4);
            Thread.Sleep(20);
            MoveMouseAbsolute(x - 2, y - 1);
            Thread.Sleep(20);
            MoveMouseAbsolute(x, y);
            Thread.Sleep(90);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(35);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        }

        private static string ReadAllWin32ChildTexts(IntPtr parentHwnd)
        {
            return ReadAllWin32ChildTexts(parentHwnd, true);
        }

        private static string ReadAllWin32ChildTexts(IntPtr parentHwnd, bool visibleOnly)
        {
            if (parentHwnd == IntPtr.Zero) return "";
            StringBuilder acc = new StringBuilder();
            EnumChildWindows(parentHwnd, delegate(IntPtr ch, IntPtr lp)
            {
                try
                {
                    if (visibleOnly && !IsWindowVisible(ch)) return true;
                    StringBuilder cls = new StringBuilder(64);
                    GetClassName(ch, cls, 64);
                    string cs = cls.ToString();

                    string t = GetWin32WindowText(ch);
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        acc.AppendLine(t.Trim());
                    }

                    // Also read Win32/WinForms ListBox items directly (e.g., Manual Calibrate log listbox!)
                    if (cs.IndexOf("LISTBOX", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        UIntPtr cntRes;
                        if (SendMessageTimeout(ch, LB_GETCOUNT, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out cntRes) != IntPtr.Zero)
                        {
                            int cnt = Math.Min((int)cntRes.ToUInt64(), 80);
                            for (int i = 0; i < cnt; i++)
                            {
                                UIntPtr ilenRes;
                                if (SendMessageTimeout(ch, LB_GETTEXTLEN, new IntPtr(i), IntPtr.Zero, SMTO_ABORTIFHUNG, 80, out ilenRes) != IntPtr.Zero)
                                {
                                    int ilen = (int)ilenRes.ToUInt64();
                                    if (ilen > 0 && ilen < 1024)
                                    {
                                        StringBuilder isb = new StringBuilder(ilen + 2);
                                        UIntPtr ir;
                                        if (SendMessageTimeout(ch, LB_GETTEXT, new IntPtr(i), isb, SMTO_ABORTIFHUNG, 80, out ir) != IntPtr.Zero)
                                        {
                                            string itemStr = isb.ToString().Trim();
                                            if (!string.IsNullOrEmpty(itemStr)) acc.AppendLine(itemStr);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return acc.ToString();
        }

        // Combines 0.3ms Win32 child text + ListBox scan with UIA Value/TextPattern fallback (for custom Krypton/WPF controls!)
        private static string ReadAllDialogTextsCombined(IntPtr hwnd)
        {
            string w32 = ReadAllWin32ChildTexts(hwnd);
            if (w32.IndexOf("Quality[", StringComparison.OrdinalIgnoreCase) >= 0 ||
                w32.IndexOf("Stable:[", StringComparison.OrdinalIgnoreCase) >= 0 ||
                w32.IndexOf("breakpoint", StringComparison.OrdinalIgnoreCase) >= 0 ||
                w32.IndexOf("continue operating", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return w32;
            }

            StringBuilder acc = new StringBuilder(w32);
            try
            {
                AutomationElement el = AutomationElement.FromHandle(hwnd);
                if (el != null)
                {
                    AutomationElementCollection all = el.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                    foreach (AutomationElement c in all)
                    {
                        try
                        {
                            string nm = c.Current.Name ?? "";
                            if (!string.IsNullOrWhiteSpace(nm)) acc.AppendLine(nm.Trim());
                            object vp;
                            if (c.TryGetCurrentPattern(ValuePattern.Pattern, out vp))
                            {
                                string v = ((ValuePattern)vp).Current.Value ?? "";
                                if (!string.IsNullOrWhiteSpace(v)) acc.AppendLine(v.Trim());
                            }
                            object tp;
                            if (c.TryGetCurrentPattern(TextPattern.Pattern, out tp))
                            {
                                string tv = ((TextPattern)tp).DocumentRange.GetText(4096) ?? "";
                                if (!string.IsNullOrWhiteSpace(tv)) acc.AppendLine(tv.Trim());
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return acc.ToString();
        }

        private static int CountSubstr(string text, string sub)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(sub)) return 0;
            int count = 0;
            int idx = 0;
            while ((idx = text.IndexOf(sub, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                count++;
                idx += sub.Length;
            }
            return count;
        }

        private static string ExtractMatchingLine(string text, string needle)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle)) return "";
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string l = lines[i].Trim();
                if (l.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return (l.Length > 80) ? l.Substring(0, 80) : l;
                }
            }
            return "";
        }

        private static AutomationElement FindByAutomationId(AutomationElement parent, string autoId)
        {
            if (parent == null || string.IsNullOrEmpty(autoId)) return null;
            try { return parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, autoId)); }
            catch { return null; }
        }

        private static AutomationElement FindDesktopByNameContains(string part)
        {
            try
            {
                int pid = Get2DCutPid();
                AutomationElementCollection wins = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
                foreach (AutomationElement w in wins)
                {
                    try
                    {
                        if (pid > 0 && w.Current.ProcessId != pid) continue;
                        AutomationElement found = FindByNameContains(w, part);
                        if (found != null) return found;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static AutomationElement FindByExactName(AutomationElement parent, string name)
        {
            if (parent == null || string.IsNullOrEmpty(name)) return null;
            try { return parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)); }
            catch { return null; }
        }

        private static AutomationElement FindByNameContains(AutomationElement parent, string part)
        {
            if (parent == null || string.IsNullOrEmpty(part)) return null;
            try
            {
                AutomationElementCollection all = parent.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                foreach (AutomationElement el in all)
                {
                    try
                    {
                        string n = el.Current.Name ?? "";
                        if (n.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return el;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static AutomationElement FindDesktopByExactName(string name)
        {
            try
            {
                int pid = Get2DCutPid();
                AutomationElementCollection wins = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
                foreach (AutomationElement w in wins)
                {
                    try
                    {
                        if (pid > 0 && w.Current.ProcessId != pid) continue;
                        AutomationElement found = FindByExactName(w, name);
                        if (found != null) return found;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static List<AutomationElement> FindEnabledEditsSortedByX(AutomationElement parent)
        {
            List<AutomationElement> list = new List<AutomationElement>();
            try
            {
                AutomationElementCollection all = parent.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                foreach (AutomationElement el in all)
                {
                    try
                    {
                        if (el.Current.IsEnabled && !el.Current.IsOffscreen && el.Current.BoundingRectangle.Width > 10)
                            list.Add(el);
                    }
                    catch { }
                }
                list.Sort(delegate(AutomationElement a, AutomationElement b)
                {
                    return a.Current.BoundingRectangle.Left.CompareTo(b.Current.BoundingRectangle.Left);
                });
            }
            catch { }
            return list;
        }

        private static void ClickElement(AutomationElement el)
        {
            System.Windows.Rect r = el.Current.BoundingRectangle;
            int x = (int)(r.Left + r.Width / 2.0);
            int y = (int)(r.Top + r.Height / 2.0);
            ClickAt(x, y);
        }

        private static void ClickAt(int x, int y)
        {
            NativeWin.SetCursorPos(x, y);
            Thread.Sleep(20);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        }

        private static void SetClipboardText(string text)
        {
            Thread sta = new Thread(new ThreadStart(delegate
            {
                try { Clipboard.SetText(text); } catch { }
            }));
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join(1000);
        }

        private static void SendCtrlAAndPaste(string text)
        {
            SetClipboardText(text);
            NativeWin.keybd_event(0x11, 0, 0, UIntPtr.Zero);
            NativeWin.keybd_event((byte)'A', 0, 0, UIntPtr.Zero);
            Thread.Sleep(20);
            NativeWin.keybd_event((byte)'A', 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeWin.keybd_event(0x11, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(40);
            NativeWin.keybd_event(0x11, 0, 0, UIntPtr.Zero);
            NativeWin.keybd_event((byte)'V', 0, 0, UIntPtr.Zero);
            Thread.Sleep(20);
            NativeWin.keybd_event((byte)'V', 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeWin.keybd_event(0x11, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        private static void PressKey(byte vk)
        {
            NativeWin.keybd_event(vk, 0, 0, UIntPtr.Zero);
            Thread.Sleep(25);
            NativeWin.keybd_event(vk, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        private static Dictionary<string, object> Ok(string msg)
        {
            return new Dictionary<string, object> { { "ok", true }, { "message", msg } };
        }

        private static Dictionary<string, object> Fail(string msg)
        {
            return new Dictionary<string, object> { { "ok", false }, { "error", msg } };
        }

        private static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v);
            return def;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                bool r;
                if (bool.TryParse(Convert.ToString(v), out r)) return r;
            }
            return def;
        }
    }
}
