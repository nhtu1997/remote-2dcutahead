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

        // Cache WPF control center coordinates relative to 2DCutAhead2.0 window rect for instant <5ms Jog response
        private static readonly Dictionary<string, Point> _wpfCache = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        private static Rectangle _cacheWinRect = Rectangle.Empty;
        private static DateTime _cacheTimeUtc = DateTime.MinValue;

        // Active mouse-hold state for Jog / Back / Forward
        private static int _activeHoldKey = -1;
        private static DateTime _lastHoldPingUtc = DateTime.MinValue;

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        // Mapping from remote key index (0..31) -> WPF AutomationId inside elementHost_OperationPanel
        private static readonly Dictionary<int, string> KeyToWpfId = new Dictionary<int, string>
        {
            { 0,  "bt_Start" },
            { 1,  "bt_Pause" },
            { 2,  "bt_Resume" },
            { 3,  "bt_Stop" },
            { 4,  "bt_Blow" },
            { 5,  "bt_Follow" },
            { 7,  "bt_RedLight" },
            { 8,  "bt_Locate" },
            { 9,  "bt_Back" },
            { 10, "bt_Forward" },
            { 11, "bt_Laser" },
            { 15, "bt_OpticalShutter" },
            { 20, "bt_Simulate" },
            { 21, "bt_Up" },
            { 22, "bt_Raise" },
            { 24, "bt_Left" },
            { 25, "bt_ToZero" },
            { 26, "bt_Right" },
            { 27, "checkEdit_IsFast" },
            { 28, "bt_RunBorder" },
            { 29, "bt_Down" },
            { 30, "bt_Decline" },
            { 31, "checkEdit_IsStep" }
        };

        // ==================== DIRECT CONTROL PANEL (REAL WPF CLICKS) ====================
        public static Dictionary<string, object> TapControlKey(int keyIndex)
        {
            lock (UiLock)
            {
                try
                {
                    if (keyIndex == 6) return DoClearAlarm();
                    if (keyIndex == 16) return DoEdgeDetect("auto");
                    if (keyIndex == 18) return DoCalibrate();

                    string wpfId;
                    if (!KeyToWpfId.TryGetValue(keyIndex, out wpfId))
                        return Fail("Phím #" + keyIndex + " chưa được gán trên màn hình điều khiển.");

                    Rectangle winRect;
                    if (!Focus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    Point pt;
                    if (!FindWpfControlPoint(winRect, wpfId, out pt))
                        return Fail("Không tìm thấy nút " + wpfId + " trên bảng điều khiển 2DCutAhead2.0 (hãy chắc chắn phần mềm không bị che/thu nhỏ)");

                    ClickAt(pt.X, pt.Y);
                    Console.WriteLine("[CTRL] Tap key=" + keyIndex + " -> WPF " + wpfId + " @(" + pt.X + "," + pt.Y + ")");
                    return Ok("Đã bấm " + wpfId);
                }
                catch (Exception ex)
                {
                    return Fail("Lỗi bấm phím: " + ex.Message);
                }
            }
        }

        public static Dictionary<string, object> ToggleControlKey(int keyIndex, bool desired)
        {
            lock (UiLock)
            {
                try
                {
                    string wpfId;
                    if (!KeyToWpfId.TryGetValue(keyIndex, out wpfId))
                        return Fail("Không hỗ trợ toggle phím #" + keyIndex);

                    Rectangle winRect;
                    if (!Focus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    AutomationElement el = FindWpfElement(wpfId);
                    if (el == null) return Fail("Không tìm thấy nút " + wpfId);

                    bool currentState = ReadToggleState(el);
                    if (currentState != desired)
                    {
                        ClickElement(el);
                        Thread.Sleep(50);
                        currentState = ReadToggleState(el);
                    }
                    Console.WriteLine("[CTRL] Toggle key=" + keyIndex + " (" + wpfId + ") -> " + currentState);
                    return new Dictionary<string, object> { { "ok", true }, { "pressed", currentState } };
                }
                catch (Exception ex)
                {
                    return Fail("Lỗi chuyển chế độ: " + ex.Message);
                }
            }
        }

        public static Dictionary<string, object> HoldControlKey(int keyIndex, bool pressed)
        {
            lock (UiLock)
            {
                try
                {
                    if (!pressed)
                    {
                        ReleaseMouseHold("User release key=" + keyIndex);
                        return Ok("Đã nhả phím #" + keyIndex);
                    }

                    string wpfId;
                    if (!KeyToWpfId.TryGetValue(keyIndex, out wpfId))
                        return Fail("Không hỗ trợ giữ phím #" + keyIndex);

                    if (_activeHoldKey >= 0 && _activeHoldKey != keyIndex)
                        ReleaseMouseHold("Switch hold key");

                    Rectangle winRect;
                    if (!Focus2DCut(out winRect)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

                    Point pt;
                    if (!FindWpfControlPoint(winRect, wpfId, out pt))
                        return Fail("Không tìm thấy nút Jog " + wpfId + " trên màn hình 2DCutAhead2.0");

                    NativeWin.SetCursorPos(pt.X, pt.Y);
                    Thread.Sleep(15);
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    _activeHoldKey = keyIndex;
                    _lastHoldPingUtc = DateTime.UtcNow;
                    Console.WriteLine("[CTRL] Hold DOWN key=" + keyIndex + " -> WPF " + wpfId + " @(" + pt.X + "," + pt.Y + ")");
                    return Ok("Đang giữ " + wpfId);
                }
                catch (Exception ex)
                {
                    ReleaseMouseHold("Exception");
                    return Fail("Lỗi giữ phím: " + ex.Message);
                }
            }
        }

        public static void PingHold()
        {
            lock (UiLock)
            {
                if (_activeHoldKey >= 0) _lastHoldPingUtc = DateTime.UtcNow;
            }
        }

        public static void CheckHoldWatchdog()
        {
            lock (UiLock)
            {
                if (_activeHoldKey >= 0 && (DateTime.UtcNow - _lastHoldPingUtc).TotalMilliseconds > 750)
                {
                    ReleaseMouseHold("Watchdog timeout (>750ms)");
                }
            }
        }

        public static void ReleaseMouseHold(string reason)
        {
            lock (UiLock)
            {
                if (_activeHoldKey >= 0)
                {
                    NativeWin.mouse_event(NativeWin.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    Console.WriteLine("[SAFETY] Mouse LEFTUP released key=" + _activeHoldKey + " (" + reason + ")");
                    _activeHoldKey = -1;
                }
            }
        }

        public static void ReadFastStepStates(out bool isFast, out bool isStep)
        {
            isFast = false;
            isStep = false;
            try
            {
                AutomationElement elFast = FindWpfElement("checkEdit_IsFast");
                if (elFast != null) isFast = ReadToggleState(elFast);
                AutomationElement elStep = FindWpfElement("checkEdit_IsStep");
                if (elStep != null) isStep = ReadToggleState(elStep);
            }
            catch { }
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

        private static Dictionary<string, object> DoClearAlarm()
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Clicking Stop on OperationPanel triggers AlarmManager.ClearAlarm inside 2DCutAhead2.0 safely
            Point pt;
            if (FindWpfControlPoint(r, "bt_Stop", out pt))
            {
                ClickAt(pt.X, pt.Y);
                return Ok("Đã gửi lệnh Xóa lỗi / Reset (Stop)");
            }
            return Fail("Không tìm thấy nút Xóa lỗi trên 2DCutAhead2.0");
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
        private static bool FindWpfControlPoint(Rectangle winRect, string wpfId, out Point screenPt)
        {
            screenPt = Point.Empty;

            // Use cache if valid and window rect unchanged within last 20s
            if (_cacheWinRect == winRect && (DateTime.UtcNow - _cacheTimeUtc).TotalSeconds < 20)
            {
                Point rel;
                if (_wpfCache.TryGetValue(wpfId, out rel))
                {
                    screenPt = new Point(winRect.Left + rel.X, winRect.Top + rel.Y);
                    return true;
                }
            }

            AutomationElement el = FindWpfElement(wpfId);
            if (el == null) return false;

            System.Windows.Rect br = el.Current.BoundingRectangle;
            if (br.Width < 4 || br.Height < 4) return false;

            int cx = (int)(br.Left + br.Width / 2.0);
            int cy = (int)(br.Top + br.Height / 2.0);
            screenPt = new Point(cx, cy);

            if (_cacheWinRect != winRect)
            {
                _wpfCache.Clear();
                _cacheWinRect = winRect;
            }
            _wpfCache[wpfId] = new Point(cx - winRect.Left, cy - winRect.Top);
            _cacheTimeUtc = DateTime.UtcNow;
            return true;
        }

        private static AutomationElement FindWpfElement(string automationId)
        {
            if (string.IsNullOrEmpty(automationId)) return null;
            try
            {
                Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
                if (procs == null || procs.Length == 0 || procs[0].MainWindowHandle == IntPtr.Zero) return null;
                IntPtr mainHwnd = procs[0].MainWindowHandle;

                // Method 1: Direct UIA AutomationId search on main window
                AutomationElement root = AutomationElement.FromHandle(mainHwnd);
                PropertyCondition cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
                AutomationElement found = root.FindFirst(TreeScope.Descendants, cond);
                if (found != null) return found;

                // Method 2: Enumerate child HWNDs (specifically ElementHost / HwndWrapper for WPF bridge)
                List<IntPtr> children = new List<IntPtr>();
                EnumChildWindows(mainHwnd, delegate(IntPtr h, IntPtr lp) { children.Add(h); return true; }, IntPtr.Zero);
                foreach (IntPtr ch in children)
                {
                    try
                    {
                        AutomationElement chEl = AutomationElement.FromHandle(ch);
                        if (chEl == null) continue;
                        string cls = chEl.Current.ClassName ?? "";
                        string nm = chEl.Current.Name ?? "";
                        if (cls.IndexOf("HwndWrapper", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nm.IndexOf("OperationPanel", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            AutomationElement hit = chEl.FindFirst(TreeScope.Descendants, cond);
                            if (hit != null) return hit;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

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
            rect = Screen.PrimaryScreen.Bounds;
            Process[] procs = Process.GetProcessesByName("2DCutAhead2.0");
            if (procs == null || procs.Length == 0 || procs[0].MainWindowHandle == IntPtr.Zero) return false;
            IntPtr h = procs[0].MainWindowHandle;
            if (NativeWin.IsIconic(h))
            {
                NativeWin.ShowWindow(h, NativeWin.SW_RESTORE);
                Thread.Sleep(200);
            }
            NativeWin.SetForegroundWindow(h);
            Thread.Sleep(60);

            NativeWin.RECT wr;
            if (NativeWin.GetWindowRect(h, out wr))
            {
                Rectangle winRect = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                Rectangle clipped = Rectangle.Intersect(winRect, Screen.PrimaryScreen.Bounds);
                if (clipped.Width >= 200 && clipped.Height >= 150) rect = clipped;
            }
            return true;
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
