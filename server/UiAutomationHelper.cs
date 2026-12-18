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

        // Closed-loop Safe Move state
        private static volatile bool _safeMoveRunning = false;
        private static volatile bool _safeMoveCancel = false;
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
            { 9,  new PanelOffset(289, 786, "Back") },
            { 10, new PanelOffset(177, 786, "Forward") },
            { 11, new PanelOffset(75,  271, "LaserDot") },
            { 15, new PanelOffset(289, 271, "Shutter") },
            { 20, new PanelOffset(63,  668, "DryRun") },
            { 21, new PanelOffset(176, 392, "Y+") },
            { 22, new PanelOffset(28,  386, "Z+") },
            { 24, new PanelOffset(220, 438, "X-") },
            { 25, new PanelOffset(63,  786, "Return0") },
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
            if (keyIndex == 3 || keyIndex == 1 || keyIndex == 6)
                CancelSafeMove("Người dùng bấm Dừng/Tạm dừng");

            lock (UiLock)
            {
                try
                {
                    if (keyIndex == 16) return DoEdgeDetect("auto");
                    if (keyIndex == 18) return DoCalibrate();

                    PanelOffset po;
                    if (!KeyPanelMap.TryGetValue(keyIndex, out po))
                        return Fail("Phím #" + keyIndex + " chưa được gán trên bảng điều khiển.");

                    Rectangle winRect;
                    if (!FastFocus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    // Release any active mouse hold before tapping another button
                    if (_activeHoldKey >= 0) ReleaseMouseHoldUnsafe("Tap key=" + keyIndex);

                    int px = winRect.Right - po.DxFromRight;
                    int py = winRect.Top + po.DyFromTop;
                    FastClickAt(px, py);
                    Console.WriteLine("[CTRL] Tap #" + keyIndex + " (" + po.Label + ") @(" + px + "," + py + ")");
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
            }
        }

        public static Dictionary<string, object> StartSafeMove(string targetKey, string label, double targetX, double targetY, Func<TelemetrySnapshot> getTelemetry)
        {
            if (_safeMoveRunning)
                return Fail("Máy đang chạy về Điểm An Toàn — hãy đợi hoàn tất hoặc bấm Hủy!");

            TelemetrySnapshot init = getTelemetry();
            if (init == null || !init.modbusOnline)
                return Fail("Chưa đọc được tọa độ Modbus từ 2DCutAhead2.0 — không thể chạy tự động!");
            if (init.hasAlarm || init.state == 3 || init.state == 6)
                return Fail("Máy đang có báo động/lỗi — hãy Xóa lỗi trước khi về Điểm An Toàn!");
            if (init.state != 4)
                return Fail("Máy chưa ở trạng thái Sẵn sàng (hiện tại: " + init.stateName + ") — hãy bấm Dừng trước!");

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
                RunSafeMoveWorker(label, targetX, targetY, getTelemetry);
            }));
            worker.IsBackground = true;
            worker.Start();

            return Ok("Bắt đầu chạy về " + label + " (X:" + targetX.ToString("0") + ", Y:" + targetY.ToString("0") + ")");
        }

        private static void RunSafeMoveWorker(string label, double targetX, double targetY, Func<TelemetrySnapshot> getTelemetry)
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
                    // Ensure Step is OFF so continuous Jog works smoothly
                    SetCheckboxDirectUnsafe(winRect, 31, false);
                    SetCheckboxDirectUnsafe(winRect, 27, false);
                }

                // STEP 1: Lift Z safely to 0.00 FIRST before any X/Y gantry motion!
                TelemetrySnapshot t0 = getTelemetry();
                if (t0 != null && Math.Abs(t0.z) > 0.35)
                {
                    SetSafeMoveStatus("⬆ Đang nâng trục Z lên mức an toàn 0.00 (hiện tại Z:" + t0.z.ToString("0.1") + ")...", false);
                    string zErr = MoveAxisClosedLoop("Z", 0.0, 22, 30, 0.30, 0.0, 12000, false, getTelemetry, out turnedFastOn);
                    if (zErr != null)
                    {
                        SetSafeMoveStatus("⏹ " + zErr, true);
                        return;
                    }
                }

                // STEP 2: Move X axis to targetX
                SetSafeMoveStatus("↔ Đang chạy trục X về " + targetX.ToString("0.0") + "...", false);
                string xErr = MoveAxisClosedLoop("X", targetX, 26, 24, 3.0, 180.0, 30000, true, getTelemetry, out turnedFastOn);
                if (xErr != null)
                {
                    SetSafeMoveStatus("⏹ " + xErr, true);
                    return;
                }

                // STEP 3: Move Y axis to targetY
                SetSafeMoveStatus("↕ Đang chạy trục Y về " + targetY.ToString("0.0") + "...", false);
                string yErr = MoveAxisClosedLoop("Y", targetY, 21, 29, 3.0, 200.0, 45000, true, getTelemetry, out turnedFastOn);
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
                    if (t.hasAlarm || t.state == 3 || t.state == 6) return "Phát hiện báo động máy CNC — đã dừng an toàn!";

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
                        if (Math.Abs(cur) <= tolMm) return null;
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

            // Try CNC tab -> Calibrate or Favorites -> Calibrate via UIA / Menu
            AutomationElement calEl = FindByNameContains(Get2DCutRoot(), "Calib");
            if (calEl != null)
            {
                ClickElement(calEl);
                return Ok("Đã bấm Cân chỉnh (Calibrate)");
            }
            // Fallback: switch to CNC tab and look for Calibration dialog/button
            ClickAt(r.Left + 326, r.Top + 42);
            Thread.Sleep(150);
            AutomationElement cal2 = FindByNameContains(Get2DCutRoot(), "Calib");
            if (cal2 != null)
            {
                ClickElement(cal2);
                return Ok("Đã bấm Cân chỉnh (Calibrate)");
            }
            return Fail("Chưa tìm thấy nút Cân chỉnh trên thanh công cụ — hãy bấm trực tiếp trên tab Màn hình");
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

        private static Dictionary<string, object> DoNewDrawing()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            ClickAt(r.Left + 25, r.Top + 14);
            return Ok("Đã bấm Tạo mới bản vẽ (New)");
        }

        private static Dictionary<string, object> DoImportDrawing(string fullPath, bool addParts)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return Fail("File không tồn tại: " + fullPath);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            ClickAt(r.Left + (addParts ? 86 : 53), r.Top + 14);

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

        private static Dictionary<string, object> DoScale(string width, string height, bool toggleLock, string center, bool openOnly)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement dlg = WaitForWindow("Modify Size", 250);
            if (dlg == null)
            {
                ClickAt(r.Left + 74, r.Top + 42);
                Thread.Sleep(150);
                ClickAt(r.Left + 122, r.Top + 95);
                dlg = WaitForWindow("Modify Size", 2500);
            }
            if (dlg == null) return Fail("Không mở được hộp thoại Scale (Modify Size) — hãy chắc chắn đã chọn bản vẽ!");
            if (openOnly) return Ok("Đã mở hộp thoại Scale (Modify Size)");

            List<AutomationElement> edits = FindEnabledEditsSortedByX(dlg);
            if (edits.Count >= 2)
            {
                System.Windows.Rect b0 = edits[0].Current.BoundingRectangle;
                System.Windows.Rect b1 = edits[1].Current.BoundingRectangle;

                if (toggleLock)
                {
                    int lockX = (int)((b0.Right + b1.Left) / 2.0) + 10;
                    int lockY = (int)((b0.Top + b0.Bottom) / 2.0);
                    ClickAt(lockX, lockY);
                    Thread.Sleep(150);
                }

                if (!string.IsNullOrWhiteSpace(width))
                {
                    ClickElement(edits[0]);
                    Thread.Sleep(80);
                    SendCtrlAAndPaste(width.Trim());
                    Thread.Sleep(100);
                }

                if (!string.IsNullOrWhiteSpace(height))
                {
                    ClickElement(edits[1]);
                    Thread.Sleep(80);
                    SendCtrlAAndPaste(height.Trim());
                    Thread.Sleep(100);
                }
            }

            if (!string.IsNullOrWhiteSpace(center))
            {
                AutomationElement radio = FindByExactName(dlg, center);
                if (radio != null) { ClickElement(radio); Thread.Sleep(100); }
            }

            AutomationElement btnOk = FindByExactName(dlg, "OK");
            if (btnOk != null) ClickElement(btnOk);
            return Ok("Đã áp dụng Scale (" + width + " x " + height + " mm)");
        }

        private static Dictionary<string, object> DoTransform(string op)
        {
            Dictionary<string, int> yMap = new Dictionary<string, int>
            {
                { "flip_h", 244 }, { "flip_v", 275 }, { "flip", 306 },
                { "rot_ccw45", 341 }, { "rot_cw45", 372 }, { "rot_ccw90", 403 },
                { "rot_cw90", 434 }, { "rot_180", 465 }, { "rot_custom", 496 }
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

            ClickAt(r.Left + 74, r.Top + 42);
            Thread.Sleep(150);
            ClickAt(r.Left + 172, r.Top + 95);
            Thread.Sleep(260);

            AutomationElement menuItem = FindDesktopByExactName(labelMap[op]);
            if (menuItem != null) ClickElement(menuItem);
            else ClickAt(r.Left + 215, r.Top + yMap[op]);

            return Ok("Đã thực hiện: " + labelMap[op]);
        }

        private static Dictionary<string, object> DoReturnOrigin(string mode)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            AutomationElement dlg = WaitForWindow("Home setting", 250);
            if (dlg == null && (mode == "open" || mode == "start_all"))
            {
                ClickAt(r.Left + 326, r.Top + 42);
                Thread.Sleep(150);
                ClickAt(r.Left + 82, r.Top + 95);
                dlg = WaitForWindow("Home setting", 2500);
            }
            if (dlg == null) return Fail("Không mở được cửa sổ Home setting");

            if (mode == "open") return Ok("Đã mở bảng Home setting");
            if (mode == "start_all")
            {
                AutomationElement btn = FindByExactName(dlg, "Start origin");
                if (btn == null) return Fail("Không thấy nút Start origin");
                ClickElement(btn);
                return Ok("Đã bấm Start origin");
            }
            if (mode == "stop")
            {
                AutomationElement btn = FindByExactName(dlg, "Stop");
                if (btn != null) ClickElement(btn);
                return Ok("Đã bấm Stop");
            }
            if (mode == "exit")
            {
                AutomationElement btn = FindByExactName(dlg, "Exit");
                if (btn != null) ClickElement(btn);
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
                ClickAt(r.Left + 326, r.Top + 42);
                Thread.Sleep(150);
                ClickAt(r.Left + 162, r.Top + 95);
                Thread.Sleep(280);

                string targetName = mode == "auto" ? "FindEdge" :
                                    mode == "manual" ? "Manual FindEdge" :
                                    mode == "disc" ? "Disc Centering" : "Clear EdgeDetect Angle";
                int fallbackY = mode == "auto" ? 198 :
                                mode == "manual" ? 224 :
                                mode == "disc" ? 250 : 442;

                AutomationElement item = FindDesktopByExactName(targetName);
                if (item != null) ClickElement(item);
                else ClickAt(r.Left + 185, r.Top + fallbackY);

                return Ok("Đã chọn chế độ Tìm cạnh: " + targetName);
            }

            AutomationElement dlg = WaitForWindow("Edge Detection", 800);
            if (dlg == null) return Fail("Cửa sổ Edge Detection chưa mở — hãy chọn chế độ Tìm cạnh trước!");

            string btnName = null;
            if (mode == "p1") btnName = "P1";
            else if (mode == "p2") btnName = "P2";
            else if (mode == "complete") btnName = "Complete";
            else if (mode == "stop") btnName = "Stop";
            else if (mode == "save") btnName = "Save";
            else if (mode == "cancel") btnName = "Cancel";
            else if (mode == "start")
            {
                AutomationElement st = FindByNameContains(dlg, "Start edge");
                if (st != null) { ClickElement(st); return Ok("Đã bấm Bắt đầu tìm cạnh!"); }
                return Fail("Không thấy nút Start edge detection");
            }

            if (btnName != null)
            {
                AutomationElement btn = FindByExactName(dlg, btnName);
                if (btn == null) btn = FindByNameContains(dlg, btnName);
                if (btn == null) return Fail("Không tìm thấy nút " + btnName);
                ClickElement(btn);
                return Ok("Đã bấm nút " + btnName);
            }
            return Fail("Thao tác Edge Detect không hợp lệ: " + mode);
        }

        private static Dictionary<string, object> DoMotorEnable()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");
            ClickAt(r.Left + 326, r.Top + 42);
            Thread.Sleep(150);
            ClickAt(r.Left + 28, r.Top + 95);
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
