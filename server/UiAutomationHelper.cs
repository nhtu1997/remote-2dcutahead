using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace CncRemoteServer
{
    public static class UiBot
    {
        private static readonly object UiLock = new object();

        // Cached main HWND for 0ms lookup (re-resolved automatically if 2DCutAhead2.0 restarts)
        private static IntPtr _cachedMainHwnd = IntPtr.Zero;

        // Active mouse-hold state for Jog / Back / Forward
        private static int _activeHoldKey = -1;
        private static DateTime _lastHoldPingUtc = DateTime.MinValue;

        // Active modifier hold state (Fast=27, Step=31) — press-and-hold like Fn!
        private static bool _fastHeldByApp = false;
        private static bool _stepHeldByApp = false;
        private static DateTime _lastModPingUtc = DateTime.MinValue;

        // Closed-loop Safe Move & Return Origin RO state
        private static volatile bool _safeMoveRunning = false;
        private static volatile bool _safeMoveCancel = false;
        private static volatile bool _homeOriginActive = false;
        private static readonly object SafeMoveStatusLock = new object();
        private static string _safeMoveStatus = "";
        private static string _safeMoveTarget = "";
        private static DateTime _safeMoveDoneUtc = DateTime.MinValue;

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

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
            return TapControlKey(keyIndex, null, false, false, "");
        }

        public static Dictionary<string, object> TapControlKey(int keyIndex, TelemetrySnapshot snap, bool isStoppedEditable, bool useOpcUa, string opcUaUrl)
        {
            if (keyIndex == 3 || keyIndex == 1 || keyIndex == 6)
                CancelSafeMove("Người dùng bấm Dừng/Tạm dừng");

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
                    // 1-tap Edge Seek (like physical remote Fn+EdgeSeek: opens Auto FindEdge & starts immediately!)
                    if (keyIndex == 16) return DoEdgeDetect("auto_run");
                    // 1-tap CAP Calib (verified from log 13_CAP_Calib: CNC tab -> (702,129) runs cmdCalibrate directly!)
                    if (keyIndex == 18) return DoCalibrate();

                    Rectangle winRect;
                    if (!FastFocus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    // Release any active mouse hold before tapping another button
                    if (_activeHoldKey >= 0) ReleaseMouseHoldUnsafe("Tap key=" + keyIndex);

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
            if (pressed && _safeMoveRunning) CancelSafeMove("Chuyển sang Jog tay");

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
                    if (_activeHoldKey >= 0)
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

        public static void PingHold()
        {
            lock (UiLock)
            {
                DateTime now = DateTime.UtcNow;
                if (_activeHoldKey >= 0) _lastHoldPingUtc = now;
                if (_fastHeldByApp || _stepHeldByApp) _lastModPingUtc = now;
            }
        }

        public static void CheckHoldWatchdog()
        {
            lock (UiLock)
            {
                DateTime now = DateTime.UtcNow;
                if (_activeHoldKey >= 0 && (now - _lastHoldPingUtc).TotalMilliseconds > 650)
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
            if (_activeHoldKey >= 0)
            {
                NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                Console.WriteLine("[SAFETY] Mouse LEFTUP released key=" + _activeHoldKey + " (" + reason + ")");
                _activeHoldKey = -1;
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
                if (_homeOriginActive)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            lock (UiLock)
                            {
                                StopHomeOriginDialogUnsafe();
                            }
                        }
                        catch { }
                    });
                }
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
                            // Verified exact coordinates on 1920x1058 screenshot:
                            // CNC tab: (316, 40) | Return Origin orange icon: (335, 90)
                            ClickAt(r.Left + 316, r.Top + 40);
                            Thread.Sleep(220);
                            ClickAt(r.Left + 335, r.Top + 90);
                            dlg = WaitForWindow("Home setting", 3000);
                            if (dlg == null)
                            {
                                // Single retry in case ribbon needed extra wake-up click
                                ClickAt(r.Left + 316, r.Top + 40);
                                Thread.Sleep(250);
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

        private static Dictionary<string, object> DoCalibrate()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Verified from log 13_CAP_Calib_20261218_203215.txt:
            // Switch to CNC tab (310, 40) -> click Auto Calibrate button (702, 129) -> runs Cmd:cmdCalibrate directly!
            ClickAt(r.Left + 310, r.Top + 40);
            Thread.Sleep(180);
            ClickAt(r.Left + 702, r.Top + 129);
            Console.WriteLine("[CTRL] CAP Calib -> CNC tab (310,40) -> AutoCalibrate (702,129)");
            return Ok("Đã kích hoạt Cân chỉnh đầu cắt tự động (CAP Calib)!");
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
                    Thread.Sleep(700);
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
                    Dictionary<string, object> imp = DoImportDrawing(fullPath, false);
                    if (!imp.ContainsKey("ok") || !Convert.ToBoolean(imp["ok"])) return imp;
                }
                Thread.Sleep(550);
            }

            // Apply requested Zero Ref immediately if chosen!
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
                { "message", "Đã tạo & nạp: " + summary + (string.IsNullOrWhiteSpace(zeroRef) ? "" : (" (Zero: " + zeroRef + ")")) + (loadedViaOpc ? " [OPC UA]" : "") }
            };
        }

        // ==================== WORKFLOW AUTOMATION ====================
        public static Dictionary<string, object> Execute(string action, Dictionary<string, object> args)
        {
            lock (UiLock)
            {
                try
                {
                    switch (action)
                    {
                        case "new": return DoNewDrawing();
                        case "import-file": return DoImportDrawing(GetStr(args, "fullPath", ""), GetBool(args, "addParts", false));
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
            AutomationElement btnNo = FindByExactName(tips, "No");
            if (btnNo != null)
            {
                ClickElement(btnNo);
                Thread.Sleep(200);
                Console.WriteLine("[UI] Auto-dismissed 'Tips' dialog -> clicked No");
                return true;
            }
            // Fallback coordinate from log 28_Hotkeys_All: No button at (994, 606) inside Tips Rect=(800,476)
            System.Windows.Rect tr = tips.Current.BoundingRectangle;
            if (tr.Width > 100 && tr.Height > 80)
            {
                ClickAt((int)tr.Left + 194, (int)tr.Top + 130);
                Thread.Sleep(200);
                return true;
            }
            return false;
        }

        private static Dictionary<string, object> DoNewDrawing()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            // Verified from log 27_New_Drawing_20261218_204512.txt: New button is at (25, 34)
            ClickAt(r.Left + 25, r.Top + 34);
            DismissTipsDialogIfPresent(550);
            return Ok("Đã Tạo mới bản vẽ (New)");
        }

        private static Dictionary<string, object> DoImportDrawing(string fullPath, bool addParts)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("File không tồn tại: " + fullPath);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            if (addParts)
            {
                ClickAt(r.Left + 86, r.Top + 34);
            }
            else
            {
                // Verified from log 28_Hotkeys_All: Ctrl+O opens Open dialog cleanly (after optional Tips->No)
                NativeWin.keybd_event(0x11, 0, 0, UIntPtr.Zero);
                NativeWin.keybd_event((byte)'O', 0, 0, UIntPtr.Zero);
                Thread.Sleep(25);
                NativeWin.keybd_event((byte)'O', 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
                NativeWin.keybd_event(0x11, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
                DismissTipsDialogIfPresent(600);
            }

            if (!FillAndConfirmFileDialog(fullPath, 3500))
                return Fail("Không thấy hộp thoại Mở file bật lên (hãy kiểm tra màn hình 2DCutAhead2.0)");

            return Ok("Đã nạp bản vẽ: " + Path.GetFileName(fullPath));
        }

        private static Dictionary<string, object> DoOpenLayer()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement mainWin = Get2DCutRoot();
            AutomationElement layerBtn = FindByExactName(mainWin, "Layer");
            if (layerBtn != null) ClickElement(layerBtn);
            else ClickAt(r.Left + 1555, r.Top + 200);

            return Ok("Đã mở bảng Layer (Process Selection)");
        }

        private static Dictionary<string, object> DoImportSteel(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("Không tìm thấy file thông số thép: " + fullPath);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement procWin = WaitForWindow("Process Selection", 350);
            if (procWin == null)
            {
                AutomationElement mainWin = Get2DCutRoot();
                AutomationElement layerBtn = FindByExactName(mainWin, "Layer");
                if (layerBtn != null) ClickElement(layerBtn);
                else ClickAt(r.Left + 1555, r.Top + 200);
                procWin = WaitForWindow("Process Selection", 3000);
            }
            if (procWin == null) return Fail("Không mở được cửa sổ Layer (Process Selection)");

            AutomationElement btnImport = FindByExactName(procWin, "Import");
            if (btnImport == null) return Fail("Không tìm thấy nút Import trong cửa sổ Layer");
            ClickElement(btnImport);

            if (!FillAndConfirmFileDialog(fullPath, 3500))
                return Fail("Không mở được hộp thoại chọn file .H6PTools");

            Thread.Sleep(650);

            procWin = WaitForWindow("Process Selection", 2000);
            if (procWin != null)
            {
                AutomationElement btnOk = FindByExactName(procWin, "OK");
                if (btnOk != null) ClickElement(btnOk);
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
                ClickAt(r.Left + 74, r.Top + 42);
                Thread.Sleep(150);
                ClickAt(r.Left + 345, r.Top + 102);
                dlg = WaitForWindow("Zero Reference", 2500);
            }
            if (dlg == null) return Fail("Không mở được hộp thoại Zero Reference");
            if (openOnly) return Ok("Đã mở hộp thoại Zero Reference");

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

        private static Dictionary<string, object> DoScale(string width, string height, bool unlockFree, string center, bool openOnly)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement dlg = WaitForWindow("Modify Size", 250);
            if (dlg == null)
            {
                // Verified from log 20_Scale: Favorites (81, 54) -> Scale (123, 73)
                ClickAt(r.Left + 81, r.Top + 54);
                Thread.Sleep(130);
                ClickAt(r.Left + 123, r.Top + 73);
                dlg = WaitForWindow("Modify Size", 2500);
            }
            if (dlg == null) return Fail("Không mở được hộp thoại Scale (Modify Size) — hãy chắc chắn đã chọn bản vẽ!");
            if (openOnly) return Ok("Đã mở hộp thoại Scale (Modify Size)");

            System.Windows.Rect dr = dlg.Current.BoundingRectangle;
            // Exact verified positions inside Modify Size Rect=(678,274,564x502) from logs 20_Scale:
            // Width edit: (889, 468) -> (+211, +194); Lock icon: (1001, 468) -> (+323, +194); Height edit: (1085, 468) -> (+407, +194)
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
                ClickAt(wX, rowY);
                Thread.Sleep(70);
                SendCtrlAAndPaste(width.Trim());
                Thread.Sleep(90);
            }

            if (!string.IsNullOrWhiteSpace(height))
            {
                ClickAt(hX, rowY);
                Thread.Sleep(70);
                SendCtrlAAndPaste(height.Trim());
                Thread.Sleep(90);
            }

            if (!string.IsNullOrWhiteSpace(center))
            {
                AutomationElement radio = FindByExactName(dlg, center);
                if (radio != null) { ClickElement(radio); Thread.Sleep(90); }
            }

            AutomationElement btnOk = FindByExactName(dlg, "OK");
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

            ClickAt(r.Left + 81, r.Top + 54);
            Thread.Sleep(130);
            // Verified Transform dropdown button at (184, 123)
            ClickAt(r.Left + 184, r.Top + 123);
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
                // Verified on 1920x1058 screenshot: CNC tab=(316,40), Return Origin orange icon=(335,90)
                ClickAt(r.Left + 316, r.Top + 40);
                Thread.Sleep(200);
                ClickAt(r.Left + 335, r.Top + 90);
                dlg = WaitForWindow("Home setting", 3000);
            }
            if (dlg == null) return Fail("Không mở được cửa sổ Home setting");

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

            if (mode == "auto" || mode == "auto_run" || mode == "manual" || mode == "disc" || mode == "clear_angle")
            {
                // Verified from logs 25_EdgeDetect_UI: Edge Detect dropdown is right on Favorites tab at (405, 132)!
                ClickAt(r.Left + 81, r.Top + 54);
                Thread.Sleep(120);
                ClickAt(r.Left + 405, r.Top + 132);
                Thread.Sleep(240);

                string targetName = (mode == "auto" || mode == "auto_run") ? "FindEdge" :
                                    mode == "manual" ? "Manual FindEdge" :
                                    mode == "disc" ? "Disc Centering" : "Clear EdgeDetect Angle";
                // Verified from log 25_EdgeDetect_UI: Manual=(451,214), Auto=(447,239)
                int fallbackY = mode == "manual" ? 214 :
                                (mode == "auto" || mode == "auto_run") ? 239 :
                                mode == "disc" ? 265 : 442;

                AutomationElement item = FindDesktopByExactName(targetName);
                if (item != null) ClickElement(item);
                else ClickAt(r.Left + 445, r.Top + fallbackY);

                // For 1-tap Fn+EdgeSeek ("auto_run"), automatically click Start edge detection inside the dialog!
                if (mode == "auto_run")
                {
                    AutomationElement autoDlg = WaitForWindow("Edge Detection", 2000);
                    if (autoDlg != null)
                    {
                        Thread.Sleep(120);
                        AutomationElement stBtn = FindByNameContains(autoDlg, "Start edge");
                        if (stBtn == null) stBtn = FindByNameContains(autoDlg, "Start");
                        if (stBtn != null)
                        {
                            ClickElement(stBtn);
                            return Ok("Đã kích hoạt Tìm cạnh tự động 3 điểm!");
                        }
                    }
                    return Ok("Đã mở bảng Tìm cạnh tự động (hãy bấm Start Edge nếu chưa chạy)");
                }

                return Ok("Đã chọn chế độ Tìm cạnh: " + targetName);
            }

            AutomationElement dlg = WaitForWindow("Edge Detection", 800);
            if (dlg == null) return Fail("Cửa sổ Edge Detection chưa mở — hãy chọn chế độ Tìm cạnh trước!");

            System.Windows.Rect dr = dlg.Current.BoundingRectangle;
            string btnName = null;
            int fbDx = -1, fbDy = -1;
            // Fallback offsets verified from log 25_EdgeDetect_UI_20261218_204207.txt (Edge Detection Rect=651,223,618x603)
            if (mode == "p1") { btnName = "P1"; fbDx = 64; fbDy = 130; }
            else if (mode == "p2") { btnName = "P2"; fbDx = 211; fbDy = 146; }
            else if (mode == "complete") { btnName = "Complete"; fbDx = 562; fbDy = 495; }
            else if (mode == "stop") { btnName = "Stop"; }
            else if (mode == "save") { btnName = "Save"; fbDx = 562; fbDy = 495; }
            else if (mode == "cancel") { btnName = "Cancel"; fbDx = 594; fbDy = 16; }
            else if (mode == "start")
            {
                AutomationElement st = FindByNameContains(dlg, "Start edge");
                if (st == null) st = FindByNameContains(dlg, "Start");
                if (st != null) { ClickElement(st); return Ok("Đã bấm Bắt đầu tìm cạnh!"); }
                return Fail("Không thấy nút Start edge detection");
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
            // Verified on 1920x1058 screenshot: CNC tab=(316,40), Motor Enable green icon=(290,88)
            ClickAt(r.Left + 316, r.Top + 40);
            Thread.Sleep(200);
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

        private static bool FillAndConfirmFileDialog(string fullPath, int timeoutMs)
        {
            int pid = Get2DCutPid();
            AutomationElement dlg = null;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    AutomationElement mainWin = Get2DCutRoot();
                    if (mainWin != null)
                    {
                        AutomationElementCollection sub = mainWin.FindAll(
                            TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"));
                        if (sub.Count > 0) { dlg = sub[0]; break; }
                    }
                    AutomationElementCollection top = AutomationElement.RootElement.FindAll(
                        TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"));
                    foreach (AutomationElement w in top)
                    {
                        try
                        {
                            if (pid > 0 && w.Current.ProcessId == pid) { dlg = w; break; }
                        }
                        catch { }
                    }
                    if (dlg != null) break;
                }
                catch { }
                Thread.Sleep(100);
            }
            if (dlg == null) return false;

            Thread.Sleep(180);

            AutomationElement edit = dlg.FindFirst(TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "1148")));

            if (edit == null)
            {
                List<AutomationElement> edits = FindEnabledEditsSortedByX(dlg);
                if (edits.Count > 0) edit = edits.OrderByDescending(e => e.Current.BoundingRectangle.Top).First();
            }

            if (edit != null)
            {
                ClickElement(edit);
                Thread.Sleep(80);
            }

            SendCtrlAAndPaste(fullPath);
            Thread.Sleep(150);
            PressKey(0x0D);
            return true;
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
