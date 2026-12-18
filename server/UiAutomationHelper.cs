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

        // Cached main & CAD canvas HWNDs for 0ms lookup (re-resolved automatically if 2DCutAhead2.0 restarts)
        private static IntPtr _cachedMainHwnd = IntPtr.Zero;
        private static IntPtr _cachedCadHwnd = IntPtr.Zero;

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
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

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
                    FastClickAt(px, py);
                    Console.WriteLine("[CTRL] Tap #" + keyIndex + " -> " + po.Label + " @(" + px + "," + py + ")");

                    // If user pressed Start (0), Frame (28), or Dry Run (20) while in BreakPoint mode, 2DCutAhead2.0 may pop up Tips:
                    // "Current breakpoint info will be delete if continue operating. Please confirm to continue. [Yes] [No]"
                    // Auto-click Yes ONLY when dialog specifically mentions breakpoint!
                    if (keyIndex == 0 || keyIndex == 20 || keyIndex == 28)
                    {
                        ConfirmBreakpointTipsIfPresentUnsafe(650);
                    }

                    return Ok("Đã bấm " + po.Label);
                }
                catch (Exception ex)
                {
                    return Fail("Lỗi bấm phím: " + ex.Message);
                }
            }
        }

        // Press-and-hold for Fast (27) and Step (31) — works even mid-Jog!
        public static Dictionary<string, object> SetModifierHold(int keyIndex, bool pressed)
        {
            if (keyIndex != 27 && keyIndex != 31)
                return Fail("Chỉ hỗ trợ nhấn-giữ cho Nhanh (27) và Bước (31)");

            lock (UiLock)
            {
                try
                {
                    Rectangle winRect;
                    if (!FastFocus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    int resumeHoldKey = _activeHoldKey;
                    if (resumeHoldKey >= 0)
                    {
                        NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        Thread.Sleep(4);
                    }

                    bool curState = SetCheckboxDirectUnsafe(winRect, keyIndex, pressed);

                    if (keyIndex == 27) _fastHeldByApp = pressed;
                    if (keyIndex == 31) _stepHeldByApp = pressed;
                    if (_fastHeldByApp || _stepHeldByApp) _lastModPingUtc = DateTime.UtcNow;

                    // Seamlessly resume active Jog hold if user toggled Fast/Step mid-Jog!
                    if (resumeHoldKey >= 0)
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

                    AutomationElement dlg = WaitForWindow("Edge Detection", 300);
                    if (dlg == null) return Fail("Hộp thoại Manual FindEdge chưa mở!");
                    FocusAutomationWindow(dlg);

                    System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                    string uiaName = null;
                    int fbDx = 0, fbDy = 0;
                    string d = (dir ?? "").Trim().ToLowerInvariant();
                    if (d == "yp") { uiaName = "Y+"; fbDx = 115; fbDy = 225; }
                    else if (d == "ym") { uiaName = "Y-"; fbDx = 115; fbDy = 328; }
                    else if (d == "xm") { uiaName = "X-"; fbDx = 60; fbDy = 275; }
                    else if (d == "xp") { uiaName = "X+"; fbDx = 168; fbDy = 275; }
                    else if (d == "zp") { uiaName = "Z+"; fbDx = 218; fbDy = 225; }
                    else if (d == "zm") { uiaName = "Z-"; fbDx = 218; fbDy = 328; }
                    else return Fail("Hướng Jog không hợp lệ: " + dir);

                    if (_activeHoldKey >= 0 || _repeatHoldRunning || _modalEdgeJogHeld)
                        ReleaseMouseHoldUnsafe("Switch modal edge jog");

                    int px = (int)dr.Left + fbDx;
                    int py = (int)dr.Top + fbDy;
                    AutomationElement btn = FindByExactName(dlg, uiaName);
                    if (btn != null)
                    {
                        System.Windows.Rect br = btn.Current.BoundingRectangle;
                        if (br.Width > 5 && br.Height > 5)
                        {
                            px = (int)(br.Left + br.Width / 2.0);
                            py = (int)(br.Top + br.Height / 2.0);
                        }
                    }

                    NativeWin.SetCursorPos(px, py);
                    Thread.Sleep(4);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    _modalEdgeJogHeld = true;
                    _lastHoldPingUtc = DateTime.UtcNow;
                    Console.WriteLine("[EDGE-JOG] Hold DOWN " + uiaName + " @(" + px + "," + py + ")");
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
                if (!_safeMoveRunning && !string.IsNullOrEmpty(st) && (DateTime.UtcNow - _safeMoveDoneUtc).TotalSeconds > 12)
                {
                    st = "";
                }
                return new Dictionary<string, object>
                {
                    { "running", _safeMoveRunning },
                    { "target", _safeMoveTarget },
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
            AutomationElement dlg = WaitForWindow("Edge Detection", 250);
            if (dlg != null)
            {
                FocusAutomationWindow(dlg);
                AutomationElement btn = FindByExactName(dlg, "Stop");
                if (btn != null) ClickElement(btn);
                else
                {
                    System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                    if (dr.Width > 200) ClickAt((int)dr.Left + 492, (int)dr.Top + 485);
                }
                Console.WriteLine("[EDGE] Clicked Stop inside Edge Detection");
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
                        return;
                    }

                    TelemetrySnapshot cur = getTelemetry();
                    if (cur != null && HasSeriousAlarm(cur, true))
                    {
                        SetSafeMoveStatus("🚨 Dừng Return Origin do phát hiện báo động CNC!", true);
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
                        bool dlgStillOpen = WaitForWindow("Home setting", 120) != null;
                        if (!dlgStillOpen && (cur == null || cur.mode != 5))
                        {
                            string pos = cur != null ? (" (X:" + cur.x.ToString("0.1") + ", Y:" + cur.y.ToString("0.1") + ", Z:" + cur.z.ToString("0.1") + ")") : "";
                            SetSafeMoveStatus("✅ Đã về gốc máy (Return Origin) hoàn tất!" + pos + " — Sẵn sàng cắt.", true);
                            Console.WriteLine("[RO] Return Origin completed cleanly" + pos);
                            return;
                        }
                    }
                    Thread.Sleep(250);
                }

                SetSafeMoveStatus("⚠️ Hết thời gian theo dõi Return Origin (5 phút) — hãy kiểm tra màn hình 2DCutAhead2.0", true);
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi Về Gốc RO: " + ex.Message, true);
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
            try
            {
                long logPos0 = GetFileLengthSafe(aheadLogPath);
                bool started = false;
                string err = null;

                lock (UiLock)
                {
                    Rectangle r;
                    if (!FastFocus2DCut(out r))
                    {
                        err = "Không tìm thấy cửa sổ 2DCutAhead2.0";
                    }
                    else
                    {
                        AutomationElement dlg = WaitForWindow("Manual Calibrate", 250);
                        if (dlg == null)
                        {
                            SwitchToCncTab(r);
                            // Verified exact coordinates on ribbon_cnc_grid.png: Calibrate 2-green-arrows icon at (700, 82)
                            ClickAt(r.Left + 700, r.Top + 82);
                            dlg = WaitForWindow("Manual Calibrate", 3000);
                            if (dlg == null)
                            {
                                SwitchToCncTab(r);
                                ClickAt(r.Left + 700, r.Top + 82);
                                dlg = WaitForWindow("Manual Calibrate", 2500);
                            }
                        }

                        if (dlg == null)
                        {
                            err = "Không mở được hộp thoại Manual Calibrate";
                        }
                        else if (_safeMoveCancel)
                        {
                            err = "Đã hủy trước khi bấm Start Calibration";
                        }
                        else
                        {
                            FocusAutomationWindow(dlg);
                            Thread.Sleep(150);
                            AutomationElement btnStart = FindByAutomationId(dlg, "btn_StartCal");
                            if (btnStart == null) btnStart = FindByExactName(dlg, "Start Calibration");
                            if (btnStart != null) ClickElement(btnStart);
                            else
                            {
                                System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                                ClickAt((int)dr.Left + 74, (int)dr.Top + 156);
                            }
                            started = true;
                            Console.WriteLine("[CALIB] Clicked Start Calibration inside Manual Calibrate");
                        }
                    }
                }

                if (!started)
                {
                    SetSafeMoveStatus("❌ " + (err ?? "Không khởi chạy được Cân chỉnh"), true);
                    return;
                }

                _calibActive = true;
                SetSafeMoveStatus("🎯 Đang cân chỉnh đầu cắt (CAP Calib)... Vui lòng đợi Z hạ & nâng lên", false);

                bool sawStartDisabled = false;
                bool sawZMoveDown = false;
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 45000)
                {
                    if (_safeMoveCancel)
                    {
                        lock (UiLock) { StopCalibrateDialogUnsafe(); }
                        SetSafeMoveStatus("⏹ Đã dừng Cân chỉnh theo lệnh người dùng", true);
                        return;
                    }

                    TelemetrySnapshot t = (getTelemetry != null) ? getTelemetry() : null;
                    if (t != null)
                    {
                        if (HasSeriousAlarm(t, false))
                        {
                            SetSafeMoveStatus("🚨 Dừng Cân chỉnh do phát hiện báo động máy CNC!", true);
                            return;
                        }
                        if (t.z < -1.0) sawZMoveDown = true;
                        SetSafeMoveStatus("🎯 Đang cân chỉnh đầu cắt (Z: " + t.z.ToString("0.1") + " mm)...", false);
                    }

                    // Check Manual Calibrate dialog status
                    AutomationElement dlg = WaitForWindow("Manual Calibrate", 120);
                    if (dlg == null)
                    {
                        SetSafeMoveStatus("✅ Cân chỉnh đầu cắt (CAP Calib) hoàn tất!", true);
                        return;
                    }

                    bool isDone = false;
                    try
                    {
                        AutomationElement btnStart = FindByAutomationId(dlg, "btn_StartCal");
                        if (btnStart == null) btnStart = FindByExactName(dlg, "Start Calibration");
                        if (btnStart != null)
                        {
                            bool enabled = btnStart.Current.IsEnabled;
                            if (!enabled) sawStartDisabled = true;
                            else if (sawStartDisabled && sw.ElapsedMilliseconds > 2500) isDone = true;
                        }
                    }
                    catch { }

                    // Also check AheadLog for completion or Z returning back up to >= -0.5 after going down
                    if (!isDone && sw.ElapsedMilliseconds > 3000)
                    {
                        string tail = ReadLogTailSince(aheadLogPath, logPos0);
                        if (tail.IndexOf("Cmd:cmdFinished", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("Calibration success", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("Calibrate finish", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("calib success", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (sawZMoveDown && t != null && t.z >= -0.5 && sw.ElapsedMilliseconds > 5000))
                        {
                            isDone = true;
                        }
                    }

                    if (isDone)
                    {
                        Thread.Sleep(500);
                        lock (UiLock)
                        {
                            AutomationElement closeDlg = WaitForWindow("Manual Calibrate", 400);
                            if (closeDlg != null)
                            {
                                FocusAutomationWindow(closeDlg);
                                AutomationElement exitBtn = FindByExactName(closeDlg, "Exit");
                                if (exitBtn != null) ClickElement(exitBtn);
                                else
                                {
                                    System.Windows.Rect dr = closeDlg.Current.BoundingRectangle;
                                    ClickAt((int)dr.Left + 365, (int)dr.Top + 212);
                                }
                                Console.WriteLine("[CALIB] Auto-clicked Exit to close Manual Calibrate");
                            }
                        }
                        SetSafeMoveStatus("✅ Cân chỉnh đầu cắt (CAP Calib) hoàn tất — đã đóng hộp thoại!", true);
                        return;
                    }

                    Thread.Sleep(250);
                }

                SetSafeMoveStatus("⚠️ Hết thời gian theo dõi Cân chỉnh (45s) — kiểm tra màn hình 2DCutAhead2.0", true);
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi Cân chỉnh: " + ex.Message, true);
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

            // Pure coordinate fallback inside FindEdge dialog (Page 2: top-left under Step 1: sheet size)
            System.Windows.Rect dr = dlg.Current.BoundingRectangle;
            if (dr.Width > 400 && dr.Height > 400)
            {
                int fx = (int)dr.Left + 24;
                int fy = (int)dr.Top + 146;
                if (!IsCheckboxAreaChecked(fx, fy))
                {
                    ClickAt(fx, fy);
                    Thread.Sleep(120);
                    Console.WriteLine("[EDGE] Auto-checked 'Auto identified sheet size' via fallback coord");
                }
            }
        }

        private static void RunEdgeAutoWorker(bool isDisc, Func<TelemetrySnapshot> getTelemetry, string aheadLogPath)
        {
            try
            {
                long logPos0 = GetFileLengthSafe(aheadLogPath);
                bool started = false;
                string err = null;

                lock (UiLock)
                {
                    Rectangle r;
                    if (!FastFocus2DCut(out r))
                    {
                        err = "Không tìm thấy cửa sổ 2DCutAhead2.0";
                    }
                    else
                    {
                        // Close any previously open Edge Detection dialog so we always open the exact requested mode cleanly
                        AutomationElement existing = WaitForWindow("Edge Detection", 150);
                        if (existing != null)
                        {
                            FocusAutomationWindow(existing);
                            AutomationElement cBtn = FindByExactName(existing, "Cancel");
                            if (cBtn != null) ClickElement(cBtn);
                            else PressKey(0x1B);
                            Thread.Sleep(250);
                        }

                        SwitchToCncTab(r);
                        // Verified exact coordinates on ribbon_cnc_grid.png: Edge Detect dropdown arrow at (395, 124)
                        ClickAt(r.Left + 395, r.Top + 124);
                        Thread.Sleep(240);

                        string menuName = isDisc ? "Disc Centering" : "FindEdge";
                        int menuFallbackY = isDisc ? 239 : 180;
                        AutomationElement menuItem = FindDesktopByExactName(menuName);
                        if (menuItem == null && isDisc) menuItem = FindDesktopByExactName("Disc centering");
                        if (menuItem != null) ClickElement(menuItem);
                        else ClickAt(r.Left + 435, r.Top + menuFallbackY);

                        AutomationElement dlg = WaitForWindow("Edge Detection", 3000);
                        if (dlg == null)
                        {
                            err = "Không mở được hộp thoại Edge Detection (" + menuName + ")";
                        }
                        else if (_safeMoveCancel)
                        {
                            err = "Đã hủy trước khi bắt đầu tìm cạnh";
                        }
                        else
                        {
                            FocusAutomationWindow(dlg);
                            Thread.Sleep(160);

                            // Page 2 requirement: for Auto FindEdge, verify "Auto identified sheet size" checkbox is checked!
                            if (!isDisc)
                            {
                                EnsureAutoIdentifiedSheetSizeCheckedUnsafe(dlg);
                            }

                            // Click "Start edge detection"
                            AutomationElement stBtn = FindByNameContains(dlg, "Start edge");
                            if (stBtn == null) stBtn = FindByNameContains(dlg, "Start");
                            if (stBtn != null) ClickElement(stBtn);
                            else
                            {
                                System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                                ClickAt((int)dr.Left + (isDisc ? 98 : 382), (int)dr.Top + (isDisc ? 435 : 485));
                            }
                            // Auto-confirm BreakPoint "Tips -> Yes" if 2DCutAhead asks to delete current breakpoint info!
                            ConfirmBreakpointTipsIfPresentUnsafe(750);
                            started = true;
                            Console.WriteLine("[EDGE] Started " + menuName + " inside Edge Detection dialog");
                        }
                    }
                }

                if (!started)
                {
                    SetSafeMoveStatus("❌ " + (err ?? "Không chạy được Tìm cạnh"), true);
                    return;
                }

                _edgeAutoActive = true;
                SetSafeMoveStatus(isDisc
                    ? "⭕ Đang dò 3 điểm định tâm tròn (Disc Centering)..."
                    : "📐 Đang tìm cạnh tự động 3 điểm (FindEdge)...", false);

                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 65000)
                {
                    if (_safeMoveCancel)
                    {
                        lock (UiLock) { StopEdgeDialogUnsafe(); }
                        SetSafeMoveStatus("⏹ Đã dừng Tìm cạnh theo lệnh người dùng", true);
                        return;
                    }

                    TelemetrySnapshot t = (getTelemetry != null) ? getTelemetry() : null;
                    if (t != null && HasSeriousAlarm(t, false))
                    {
                        SetSafeMoveStatus("🚨 Dừng Tìm cạnh do phát hiện báo động máy CNC!", true);
                        return;
                    }

                    if (sw.ElapsedMilliseconds > 1800)
                    {
                        string tail = ReadLogTailSince(aheadLogPath, logPos0);
                        bool finished =
                            tail.IndexOf("Cmd:cmdFinished", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("edge finding calculation is over", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tail.IndexOf("The angles calculated by edge seeking", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (finished)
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

                            Thread.Sleep(450);
                            lock (UiLock)
                            {
                                AutomationElement dlg = WaitForWindow("Edge Detection", 600);
                                if (dlg != null)
                                {
                                    FocusAutomationWindow(dlg);
                                    AutomationElement saveBtn = FindByExactName(dlg, "Save");
                                    if (saveBtn != null) ClickElement(saveBtn);
                                    else
                                    {
                                        System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                                        ClickAt((int)dr.Left + 462, (int)dr.Top + 566);
                                    }
                                    Console.WriteLine("[EDGE] Auto-clicked Save after edge detection finished!");
                                }
                            }
                            SetSafeMoveStatus(
                                (isDisc ? "✅ Định tâm tròn hoàn tất & đã lưu (Save)!" : "✅ Tìm cạnh tự động hoàn tất & đã lưu (Save)!") + angleNote,
                                true);
                            return;
                        }
                    }

                    // If user manually closed dialog on PC
                    if (sw.ElapsedMilliseconds > 2500 && WaitForWindow("Edge Detection", 100) == null)
                    {
                        SetSafeMoveStatus("✅ Hoàn tất Tìm cạnh (hộp thoại đã đóng)", true);
                        return;
                    }

                    Thread.Sleep(250);
                }

                SetSafeMoveStatus("⚠️ Hết thời gian theo dõi Tìm cạnh (65s) — kiểm tra màn hình 2DCutAhead2.0", true);
            }
            catch (Exception ex)
            {
                SetSafeMoveStatus("❌ Lỗi Tìm cạnh: " + ex.Message, true);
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

            // Directly run Favorites -> Sort -> Smaller Shape Prior (reusing the selection — NO duplicate Ctrl+A!)
            lock (UiLock)
            {
                DoSortSmallerShapePrior(!loadedViaOpc);
            }
            Thread.Sleep(120);

            // Apply requested Zero Ref immediately if chosen (no redundant 3rd Ctrl+A!)
            if (!string.IsNullOrWhiteSpace(zeroRef) && !zeroRef.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                lock (UiLock)
                {
                    DoZeroRef(zeroRef, false);
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "fileName", Path.GetFileName(fullPath) },
                { "fullPath", fullPath },
                { "viaOpcUa", loadedViaOpc },
                { "message", "Đã tạo, nạp & sắp cắt lỗ nhỏ trước: " + summary + (string.IsNullOrWhiteSpace(zeroRef) || zeroRef == "none" ? "" : (" (Zero: " + zeroRef + ")")) + (loadedViaOpc ? " [OPC UA]" : "") }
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
                        case "import-steel": return DoImportSteel(GetStr(args, "fullPath", ""));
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
                        case "edge-detect": return DoEdgeDetect(GetStr(args, "mode", "auto"));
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

        private static bool DismissTipsDialogIfPresent(int timeoutMs)
        {
            AutomationElement tips = WaitForWindow("Tips", timeoutMs);
            if (tips == null) return false;
            FocusAutomationWindow(tips);
            AutomationElement btnNo = FindByExactName(tips, "No");
            if (btnNo != null)
            {
                ClickElement(btnNo);
                Thread.Sleep(200);
                Console.WriteLine("[UI] Auto-dismissed 'Tips' dialog -> clicked No");
                return true;
            }
            System.Windows.Rect tr = tips.Current.BoundingRectangle;
            if (tr.Width > 100 && tr.Height > 80)
            {
                ClickAt((int)tr.Left + 194, (int)tr.Top + 130);
                Thread.Sleep(200);
                return true;
            }
            return false;
        }

        // Auto-clicks "Yes" ONLY on the specific BreakPoint clear confirmation Tips after operator tapped Start!
        private static bool ConfirmBreakpointTipsIfPresentUnsafe(int timeoutMs)
        {
            AutomationElement tips = WaitForWindow("Tips", timeoutMs);
            if (tips == null) return false;

            bool isBreakpointPrompt = false;
            try
            {
                AutomationElementCollection all = tips.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                foreach (AutomationElement el in all)
                {
                    try
                    {
                        string nm = el.Current.Name ?? "";
                        if (nm.IndexOf("breakpoint", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nm.IndexOf("continue operating", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            isBreakpointPrompt = true;
                            break;
                        }
                    }
                    catch { }
                }
            }
            catch { }

            if (!isBreakpointPrompt)
            {
                Console.WriteLine("[UI] Tips dialog appeared after Start, but NOT a breakpoint prompt -> leaving untouched for safety.");
                return false;
            }

            FocusAutomationWindow(tips);
            Thread.Sleep(60);
            AutomationElement btnYes = FindByExactName(tips, "Yes");
            if (btnYes == null) btnYes = FindByAutomationId(tips, "6");
            if (btnYes != null)
            {
                ClickElement(btnYes);
                Console.WriteLine("[UI] Auto-confirmed BreakPoint Tips -> clicked Yes!");
                return true;
            }
            System.Windows.Rect tr = tips.Current.BoundingRectangle;
            if (tr.Width > 100 && tr.Height > 80)
            {
                ClickAt((int)tr.Left + 110, (int)tr.Top + 130);
                Console.WriteLine("[UI] Auto-confirmed BreakPoint Tips -> fallback Yes click");
                return true;
            }
            return false;
        }

        private static Dictionary<string, object> DoNewDrawing()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            // Verified exact Quick Access Toolbar "New" white-sheet icon on ribbon_live_grid.png: (25, 14)!
            // (Old (25, 34) clicked the "File" tab instead!)
            ClickAt(r.Left + 25, r.Top + 14);
            DismissTipsDialogIfPresent(650);
            return Ok("Đã Tạo mới bản vẽ (New)");
        }

        private static AutomationElement FindButtonFast(AutomationElement parent, string exactName)
        {
            if (parent == null || string.IsNullOrEmpty(exactName)) return null;
            try
            {
                // TreeScope.Children is ~50x faster than TreeScope.Descendants on complex WinForms dialogs!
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
            AutomationElement dlg = WaitForWindow("Color correspondence", timeoutMs);
            if (dlg == null) return false;
            FocusAutomationWindow(dlg);
            Thread.Sleep(70);
            AutomationElement btnOk = FindButtonFast(dlg, "OK");
            if (btnOk != null)
            {
                ClickElement(btnOk);
                Console.WriteLine("[UI] Auto-confirmed 'Color correspondence process' -> clicked OK");
            }
            else
            {
                System.Windows.Rect dr = dlg.Current.BoundingRectangle;
                if (dr.Width > 200 && dr.Height > 200)
                {
                    ClickAt((int)(dr.Left + dr.Width * 0.72), (int)(dr.Bottom - 36));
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
                if (WaitForWindow("Color correspondence", 60) == null) break;
                Thread.Sleep(50);
            }
            return true;
        }

        private static Dictionary<string, object> DoImportDrawing(string fullPath, bool addParts, bool selectAllAfter)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("File không tồn tại: " + fullPath);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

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
                return Fail("Không thấy hộp thoại Mở file bật lên (hãy kiểm tra màn hình 2DCutAhead2.0)");

            string ext = (Path.GetExtension(fullPath) ?? "").ToLowerInvariant();
            bool isCad = (ext == ".dxf" || ext == ".dwg");
            ConfirmColorCorrespondenceIfPresentUnsafe(isCad ? 2200 : 350);

            if (selectAllAfter)
            {
                Thread.Sleep(220);
                Rectangle rAfter;
                if (Focus2DCut(out rAfter)) SelectAllOnCadCanvasUnsafe(rAfter);
            }

            return Ok("Đã nạp bản vẽ: " + Path.GetFileName(fullPath));
        }

        private static Dictionary<string, object> DoOpenLayer()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Fast toggle: if Process Selection is already open -> close safely with Cancel!
            AutomationElement procWin = WaitForWindow("Process Selection", 80);
            if (procWin != null)
            {
                FocusAutomationWindow(procWin);
                AutomationElement btnCancel = FindButtonFast(procWin, "Cancel");
                if (btnCancel != null) ClickElement(btnCancel);
                else
                {
                    System.Windows.Rect pr = procWin.Current.BoundingRectangle;
                    if (pr.Width > 300 && pr.Height > 200)
                        ClickAt((int)pr.Right - 175, (int)pr.Bottom - 25);
                    else PressKey(0x1B);
                }
                return Ok("Đã đóng bảng Layer (Process Selection)");
            }

            // Instant 0ms Layer button click (verified at (1555, 200) on 1920x1058)
            FastClickAt(r.Left + 1555, r.Top + 200);
            return Ok("Đã mở bảng Layer (Process Selection)");
        }

        private static Dictionary<string, object> DoImportSteel(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("Không tìm thấy file thông số thép: " + fullPath);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Fast 0ms check & open Layer (eliminates slow mainWin UIA tree walk!)
            AutomationElement procWin = WaitForWindow("Process Selection", 60);
            if (procWin == null)
            {
                FastClickAt(r.Left + 1555, r.Top + 200);
                procWin = WaitForWindow("Process Selection", 2500);
            }
            if (procWin == null) return Fail("Không mở được cửa sổ Layer (Process Selection)");

            FocusAutomationWindow(procWin);
            AutomationElement btnImport = FindButtonFast(procWin, "Import");
            if (btnImport != null) ClickElement(btnImport);
            else
            {
                System.Windows.Rect pr = procWin.Current.BoundingRectangle;
                ClickAt((int)pr.Left + 160, (int)pr.Bottom - 25);
            }

            // Fast filter switch (HSTool -> H6PTools) + ValuePattern path fill + Open
            string desiredFilter = Path.GetExtension(fullPath).Equals(".H6PTools", StringComparison.OrdinalIgnoreCase) ? "H6PTools" : null;
            if (!FillAndConfirmFileDialog(fullPath, desiredFilter, 3500))
                return Fail("Không điền được file thông số cắt trong hộp thoại Open (.H6PTools)");

            Thread.Sleep(220);

            procWin = WaitForWindow("Process Selection", 2000);
            if (procWin != null)
            {
                FocusAutomationWindow(procWin);
                AutomationElement btnOk = FindButtonFast(procWin, "OK");
                if (btnOk != null) ClickElement(btnOk);
                else
                {
                    System.Windows.Rect pr = procWin.Current.BoundingRectangle;
                    ClickAt((int)pr.Right - 270, (int)pr.Bottom - 25);
                }
            }
            return Ok("Đã nạp thông số cắt: " + Path.GetFileNameWithoutExtension(fullPath));
        }

        private static Dictionary<string, object> DoZeroRef(string position, bool openOnly)
        {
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
            if (dlg == null) return Fail("Không mở được hộp thoại Zero Reference");
            if (openOnly) return Ok("Đã mở hộp thoại Zero Reference");

            FocusAutomationWindow(dlg);
            if (!string.IsNullOrEmpty(position))
            {
                AutomationElement radio = FindByExactName(dlg, position);
                if (radio != null) { ClickElement(radio); Thread.Sleep(120); }
            }
            AutomationElement btnOk = FindByExactName(dlg, "OK");
            if (btnOk != null) ClickElement(btnOk);
            return Ok("Đã đặt gốc Zero Reference: " + position);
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
        private static void TypeIntoComboEditUnsafe(AutomationElement parentDlg, string comboAutoId, int fallbackX, int fallbackY, string value)
        {
            string val = (value ?? "").Trim().Replace(',', '.');
            if (string.IsNullOrEmpty(val)) return;

            AutomationElement targetEdit = null;
            AutomationElement combo = FindByAutomationId(parentDlg, comboAutoId);
            if (combo != null)
            {
                targetEdit = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            }

            if (targetEdit != null)
            {
                ClickElement(targetEdit);
                Thread.Sleep(70);
                // Select ALL using Win32 EM_SETSEL(0, -1) directly on the Edit HWND!
                try
                {
                    int h = targetEdit.Current.NativeWindowHandle;
                    if (h != 0) NativeWin.SendMessage(new IntPtr(h), NativeWin.EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
                }
                catch { }
            }
            else
            {
                ClickAt(fallbackX, fallbackY);
                Thread.Sleep(70);
            }

            // Guarantee full selection even if EM_SETSEL was ignored: Home -> Shift+End -> Backspace -> type digits!
            PressKey(0x24); // VK_HOME
            Thread.Sleep(20);
            NativeWin.keybd_event(0x10, 0, 0, UIntPtr.Zero); // SHIFT down
            PressKey(0x23); // VK_END
            NativeWin.keybd_event(0x10, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero); // SHIFT up
            Thread.Sleep(25);
            PressKey(0x08); // BACKSPACE
            Thread.Sleep(30);

            // Type exact digits & decimal point directly via SendKeys (fires WinForms TextChanged cleanly!)
            SendKeys.SendWait(val);
            Thread.Sleep(80);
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
                TypeIntoComboEditUnsafe(dlg, "comBox_NewWeight", wX, rowY, width);
            }

            if (!string.IsNullOrWhiteSpace(height))
            {
                TypeIntoComboEditUnsafe(dlg, "comBox_NewHeight", hX, rowY, height);
            }

            if (!string.IsNullOrWhiteSpace(center))
            {
                AutomationElement radio = FindByExactName(dlg, center);
                if (radio != null) { ClickElement(radio); Thread.Sleep(90); }
            }

            AutomationElement btnOk = FindByAutomationId(dlg, "btnOK");
            if (btnOk == null) btnOk = FindByExactName(dlg, "OK");
            if (btnOk != null) ClickElement(btnOk);
            else ClickAt((int)dr.Left + 409, (int)dr.Top + 466);
            return Ok("Đã áp dụng Scale (" + width + " × " + height + " mm)");
        }

        private static Dictionary<string, object> DoTransform(string op)
        {
            // Verified exact dropdown Y coordinates from log 22_Transform_20261218_204332.txt
            Dictionary<string, int> yMap = new Dictionary<string, int>
            {
                { "flip_h", 205 }, { "flip_v", 227 }, { "flip", 248 },
                { "rot_ccw45", 282 }, { "rot_cw45", 310 }, { "rot_ccw90", 340 },
                { "rot_cw90", 371 }, { "rot_180", 392 }, { "rot_custom", 415 }
            };
            Dictionary<string, string> labelMap = new Dictionary<string, string>
            {
                { "flip_h", "Flip Horizontal" }, { "flip_v", "Flip Vertical" }, { "flip", "Flip" },
                { "rot_ccw45", "Rotate CCW45°" }, { "rot_cw45", "Rotate CW45°" }, { "rot_ccw90", "Rotate CCW90°" },
                { "rot_cw90", "Rotate CW90°" }, { "rot_180", "Rotate 180°" }, { "rot_custom", "Rotate" }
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

            return Ok("Đã thực hiện: " + labelMap[op]);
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

        private static Dictionary<string, object> DoEdgeDetect(string mode)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            if (mode == "auto" || mode == "manual" || mode == "disc" || mode == "clear_angle")
            {
                // Close any currently open Edge Detection dialog first so mode switches cleanly
                AutomationElement oldDlg = WaitForWindow("Edge Detection", 150);
                if (oldDlg != null)
                {
                    FocusAutomationWindow(oldDlg);
                    AutomationElement cBtn = FindByExactName(oldDlg, "Cancel");
                    if (cBtn != null) ClickElement(cBtn);
                    else PressKey(0x1B);
                    Thread.Sleep(220);
                }

                SwitchToCncTab(r);
                // Verified on ribbon_cnc_grid.png: Edge Detect dropdown arrow at (395, 124)
                ClickAt(r.Left + 395, r.Top + 124);
                Thread.Sleep(240);

                string targetName = mode == "auto" ? "FindEdge" :
                                    mode == "manual" ? "Manual FindEdge" :
                                    mode == "disc" ? "Disc Centering" : "Clear EdgeDetect Angle";
                // Verified from log 25_EdgeDetect_UI: Auto=180, Manual=214, Disc=239
                int fallbackY = mode == "auto" ? 180 :
                                mode == "manual" ? 214 :
                                mode == "disc" ? 239 : 268;

                AutomationElement item = FindDesktopByExactName(targetName);
                if (item == null && mode == "disc") item = FindDesktopByExactName("Disc centering");
                if (item != null) ClickElement(item);
                else ClickAt(r.Left + 435, r.Top + fallbackY);

                if (mode == "auto")
                {
                    AutomationElement opened = WaitForWindow("Edge Detection", 2000);
                    if (opened != null) EnsureAutoIdentifiedSheetSizeCheckedUnsafe(opened);
                }
                return Ok("Đã chọn chế độ Tìm cạnh: " + targetName);
            }

            AutomationElement dlg = WaitForWindow("Edge Detection", 800);
            if (dlg == null) return Fail("Cửa sổ Edge Detection chưa mở — hãy chọn chế độ Tìm cạnh trước!");
            FocusAutomationWindow(dlg);

            System.Windows.Rect dr = dlg.Current.BoundingRectangle;

            // Manual FindEdge: switch "With [X/Y] Axis to find the edge" dropdown!
            if (mode == "axis_x" || mode == "axis_y")
            {
                string wantAxis = (mode == "axis_x") ? "X" : "Y";
                AutomationElement cb = FindByAutomationId(dlg, "kryptonComboBox_EdgeAxis");
                if (cb != null) ClickElement(cb);
                else ClickAt((int)dr.Left + 111, (int)dr.Top + 501);
                Thread.Sleep(180);

                AutomationElement opt = FindDesktopByExactName(wantAxis);
                if (opt != null) ClickElement(opt);
                else
                {
                    PressKey(0x24); // VK_HOME -> X (index 0)
                    Thread.Sleep(50);
                    if (wantAxis == "Y") { PressKey(0x28); Thread.Sleep(50); } // VK_DOWN -> Y (index 1)
                    PressKey(0x0D); // Enter
                }
                return Ok("Đã chọn định hướng Tìm cạnh theo trục " + wantAxis);
            }

            // Manual FindEdge: toggle Fast/Slow running-man icon inside modal Jog pad
            if (mode == "jog_fast")
            {
                ClickAt((int)dr.Left + 115, (int)dr.Top + 275);
                return Ok("Đã chuyển đổi tốc độ Jog trong Manual FindEdge");
            }

            string btnName = null;
            int fbDx = -1, fbDy = -1;
            if (mode == "p1") { btnName = "P1"; fbDx = 64; fbDy = 130; }
            else if (mode == "p2") { btnName = "P2"; fbDx = 211; fbDy = 130; }
            else if (mode == "complete") { btnName = "Complete"; fbDx = 536; fbDy = 503; }
            else if (mode == "stop") { btnName = "Stop"; fbDx = 492; fbDy = 485; }
            else if (mode == "save") { btnName = "Save"; fbDx = 462; fbDy = 566; }
            else if (mode == "cancel") { btnName = "Cancel"; fbDx = 550; fbDy = 566; }
            else if (mode == "start")
            {
                AutomationElement st = FindByNameContains(dlg, "Start edge");
                if (st == null) st = FindByNameContains(dlg, "Start");
                if (st != null) ClickElement(st);
                else ClickAt((int)dr.Left + 382, (int)dr.Top + 485);
                ConfirmBreakpointTipsIfPresentUnsafe(750);
                return Ok("Đã bấm Bắt đầu tìm cạnh!");
            }

            if (btnName != null)
            {
                AutomationElement btn = FindByExactName(dlg, btnName);
                if (btn == null) btn = FindByNameContains(dlg, btnName);
                if (btn != null) { ClickElement(btn); return Ok("Đã bấm nút " + btnName); }
                if (fbDx > 0 && fbDy > 0)
                {
                    ClickAt((int)dr.Left + fbDx, (int)dr.Top + fbDy);
                    return Ok("Đã bấm " + btnName);
                }
                return Fail("Không tìm thấy nút " + btnName);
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

            // Fast poll: exit as soon as Open closes (~80-120ms); retry Enter only if still open after 220ms
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Thread.Sleep(120);
                AutomationElement stillOpen = FindOpenFileDialogOnce(pid);
                if (stillOpen == null) break;
                if (attempt == 0) { Thread.Sleep(120); stillOpen = FindOpenFileDialogOnce(pid); if (stillOpen == null) break; }
                FocusAutomationWindow(stillOpen);
                if (edit != null)
                {
                    try { ClickElement(edit); Thread.Sleep(35); } catch { }
                }
                PressKey(0x0D);
                Console.WriteLine("[FILE-DLG] Open dialog still visible -> sent confirming Enter (attempt " + (attempt + 1) + ")");
            }
            return true;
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
