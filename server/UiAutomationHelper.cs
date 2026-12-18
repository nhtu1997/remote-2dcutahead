using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace CncRemoteServer
{
    public static class UiBot
    {
        private static readonly object UiLock = new object();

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

        // ==================== CORE WORKFLOWS ====================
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

            // Quick Access toolbar: Open=(53,14), Import Parts=(86,14)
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

            // Open Process Selection (Layer) if not already open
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

            // Re-acquire Process Selection and click OK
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
                // Favorites tab -> Zero Ref button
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
                if (radio != null)
                {
                    ClickElement(radio);
                    Thread.Sleep(120);
                }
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
                // Favorites tab -> Scale button
                ClickAt(r.Left + 74, r.Top + 42);
                Thread.Sleep(150);
                ClickAt(r.Left + 122, r.Top + 95);
                dlg = WaitForWindow("Modify Size", 2500);
            }
            if (dlg == null) return Fail("Không mở được hộp thoại Scale (Modify Size) — hãy chắc chắn đã chọn bản vẽ!");
            if (openOnly) return Ok("Đã mở hộp thoại Scale (Modify Size)");

            // Find enabled Edit boxes (Width on left, Height on right)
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
                if (radio != null)
                {
                    ClickElement(radio);
                    Thread.Sleep(100);
                }
            }

            AutomationElement btnOk = FindByExactName(dlg, "OK");
            if (btnOk != null) ClickElement(btnOk);
            return Ok("Đã áp dụng Scale (" + width + " x " + height + " mm)");
        }

        private static Dictionary<string, object> DoTransform(string op)
        {
            Dictionary<string, int> yMap = new Dictionary<string, int>
            {
                { "flip_h", 244 },
                { "flip_v", 275 },
                { "flip", 306 },
                { "rot_ccw45", 341 },
                { "rot_cw45", 372 },
                { "rot_ccw90", 403 },
                { "rot_cw90", 434 },
                { "rot_180", 465 },
                { "rot_custom", 496 }
            };
            Dictionary<string, string> labelMap = new Dictionary<string, string>
            {
                { "flip_h", "Flip Horizontal" },
                { "flip_v", "Flip Vertical" },
                { "flip", "Flip" },
                { "rot_ccw45", "Rotate CCW45°" },
                { "rot_cw45", "Rotate CW45°" },
                { "rot_ccw90", "Rotate CCW90°" },
                { "rot_cw90", "Rotate CW90°" },
                { "rot_180", "Rotate 180°" },
                { "rot_custom", "Rotate" }
            };

            if (!yMap.ContainsKey(op)) return Fail("Lệnh Transform không hợp lệ: " + op);

            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Favorites tab -> Transform dropdown
            ClickAt(r.Left + 74, r.Top + 42);
            Thread.Sleep(150);
            ClickAt(r.Left + 172, r.Top + 95);
            Thread.Sleep(260);

            // Try UIA menu item by name first, fallback to measured pixel offset from Transform dropdown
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
                // CNC tab -> Return Origin
                ClickAt(r.Left + 326, r.Top + 42);
                Thread.Sleep(150);
                ClickAt(r.Left + 82, r.Top + 95);
                dlg = WaitForWindow("Home setting", 2500);
            }
            if (dlg == null) return Fail("Không mở được cửa sổ Home setting (Return Origin)");

            if (mode == "open") return Ok("Đã mở bảng Về gốc máy (Home setting)");
            if (mode == "start_all")
            {
                AutomationElement btn = FindByExactName(dlg, "Start origin");
                if (btn == null) return Fail("Không thấy nút Start origin");
                ClickElement(btn);
                return Ok("Đã bấm Bắt đầu về gốc máy (Start origin)!");
            }
            if (mode == "stop")
            {
                AutomationElement btn = FindByExactName(dlg, "Stop");
                if (btn != null) ClickElement(btn);
                return Ok("Đã bấm Dừng về gốc (Stop)");
            }
            if (mode == "exit")
            {
                AutomationElement btn = FindByExactName(dlg, "Exit");
                if (btn != null) ClickElement(btn);
                return Ok("Đã đóng cửa sổ Home setting");
            }
            return Fail("Chế độ không hợp lệ: " + mode);
        }

        private static Dictionary<string, object> DoEdgeDetect(string mode)
        {
            Rectangle r;
            if (!Focus2DCut(out r)) return Fail("Không tìm thấy cửa sổ 2DCutAhead2.0");

            // Dropdown switch modes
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

            // Inside active Edge Detection dialog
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
                if (btn == null) return Fail("Không tìm thấy nút " + btnName + " trong cửa sổ Edge Detection");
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

        // ==================== UIA & INPUT HELPERS ====================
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
            if (NativeWin.IsIconic(h)) NativeWin.ShowWindow(h, NativeWin.SW_RESTORE);
            NativeWin.SetForegroundWindow(h);
            Thread.Sleep(150);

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

                    // Also check direct child windows of 2DCutAhead2.0 main window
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

            // Find the File Name Edit control (AutomationId "1148" on standard Windows Open dialog)
            AutomationElement edit = dlg.FindFirst(TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "1148")));

            if (edit == null)
            {
                // Fallback: lowest enabled Edit box inside dialog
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
            PressKey(0x0D); // Enter
            return true;
        }

        private static AutomationElement FindByExactName(AutomationElement parent, string name)
        {
            if (parent == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                return parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
            }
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
            Thread.Sleep(25);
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
            // Ctrl+A
            NativeWin.keybd_event(0x11, 0, 0, UIntPtr.Zero);
            NativeWin.keybd_event((byte)'A', 0, 0, UIntPtr.Zero);
            Thread.Sleep(20);
            NativeWin.keybd_event((byte)'A', 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeWin.keybd_event(0x11, 0, NativeWin.KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(40);
            // Ctrl+V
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
