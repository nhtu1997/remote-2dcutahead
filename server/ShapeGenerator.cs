using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CncRemoteServer
{
    public static class ShapeGenerator
    {
        private static string Fmt(double v)
        {
            return v.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static string FmtTag(double v)
        {
            return v.ToString("0.##", CultureInfo.InvariantCulture).Replace('.', '_');
        }

        private static void AppendHeader(StringBuilder sb)
        {
            sb.AppendLine("0"); sb.AppendLine("SECTION");
            sb.AppendLine("2"); sb.AppendLine("HEADER");
            sb.AppendLine("9"); sb.AppendLine("$ACADVER");
            sb.AppendLine("1"); sb.AppendLine("AC1009");
            sb.AppendLine("9"); sb.AppendLine("$INSUNITS");
            sb.AppendLine("70"); sb.AppendLine("4"); // Millimeters
            sb.AppendLine("0"); sb.AppendLine("ENDSEC");
            sb.AppendLine("0"); sb.AppendLine("SECTION");
            sb.AppendLine("2"); sb.AppendLine("ENTITIES");
        }

        private static void AppendFooter(StringBuilder sb)
        {
            sb.AppendLine("0"); sb.AppendLine("ENDSEC");
            sb.AppendLine("0"); sb.AppendLine("EOF");
        }

        private static void AddLine(StringBuilder sb, double x1, double y1, double x2, double y2, string layer)
        {
            sb.AppendLine("0"); sb.AppendLine("LINE");
            sb.AppendLine("8"); sb.AppendLine(layer);
            sb.AppendLine("10"); sb.AppendLine(Fmt(x1));
            sb.AppendLine("20"); sb.AppendLine(Fmt(y1));
            sb.AppendLine("30"); sb.AppendLine("0.0");
            sb.AppendLine("11"); sb.AppendLine(Fmt(x2));
            sb.AppendLine("21"); sb.AppendLine(Fmt(y2));
            sb.AppendLine("31"); sb.AppendLine("0.0");
        }

        private static void AddCircle(StringBuilder sb, double cx, double cy, double radius, string layer)
        {
            sb.AppendLine("0"); sb.AppendLine("CIRCLE");
            sb.AppendLine("8"); sb.AppendLine(layer);
            sb.AppendLine("10"); sb.AppendLine(Fmt(cx));
            sb.AppendLine("20"); sb.AppendLine(Fmt(cy));
            sb.AppendLine("30"); sb.AppendLine("0.0");
            sb.AppendLine("40"); sb.AppendLine(Fmt(radius));
        }

        public static Dictionary<string, object> Generate(string outputRootDir, Dictionary<string, object> args, out string fullPath, out string summary)
        {
            fullPath = "";
            summary = "";
            string kind = GetStr(args, "kind", "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(outputRootDir))
                return Fail("Chưa cấu hình thư mục lưu bản vẽ");

            string shapesDir = Path.Combine(outputRootDir, "_AutoShapes");
            if (!Directory.Exists(shapesDir)) Directory.CreateDirectory(shapesDir);

            StringBuilder sb = new StringBuilder();
            string fileName = "";

            if (kind == "circle")
            {
                double outerD = GetDbl(args, "outerD", 0);
                double innerD = GetDbl(args, "innerD", 0);
                int boltCount = GetInt(args, "boltCount", 0);
                double boltHoleD = GetDbl(args, "boltHoleD", 0);
                double pcd = GetDbl(args, "pcd", 0);

                if (outerD <= 0.5 || outerD > 6000)
                    return Fail("Đường kính ngoài phải > 0.5 mm");
                if (innerD < 0 || innerD >= outerD)
                    return Fail("Đường kính trong phải nhỏ hơn đường kính ngoài (" + Fmt(outerD) + " mm)");

                bool hasBolts = (boltCount > 0 && boltHoleD > 0 && pcd > 0);
                if (boltCount > 0 && (!hasBolts))
                    return Fail("Khi có Số lỗ ốc > 0, hãy nhập đủ Đường kính lỗ ốc và Đường kính tim lỗ (PCD)");
                if (hasBolts)
                {
                    if (boltCount > 200) return Fail("Số lỗ ốc tối đa 200");
                    if ((pcd + boltHoleD) >= outerD)
                        return Fail("Lỗ ốc vượt quá Đường kính ngoài! Kiểm tra lại PCD (" + Fmt(pcd) + ") và ĐK lỗ ốc (" + Fmt(boltHoleD) + ")");
                    if (innerD > 0 && (pcd - boltHoleD) <= innerD)
                        return Fail("Lỗ ốc chạm vào Đường kính trong! Kiểm tra lại PCD và ĐK trong");
                }

                AppendHeader(sb);
                // Smallest shapes first so cutting order naturally prioritizes inner bolt holes -> inner bore -> outer circle!
                // 1. Optional bolt hole circle (1st hole at 12 o'clock = 90 deg, clockwise evenly)
                if (hasBolts)
                {
                    double rPcd = pcd / 2.0;
                    double rBolt = boltHoleD / 2.0;
                    for (int i = 0; i < boltCount; i++)
                    {
                        double deg = 90.0 - (i * 360.0 / boltCount);
                        double rad = deg * Math.PI / 180.0;
                        AddCircle(sb, rPcd * Math.Cos(rad), rPcd * Math.Sin(rad), rBolt, "0");
                    }
                }
                // 2. Optional inner hole
                if (innerD > 0) AddCircle(sb, 0, 0, innerD / 2.0, "0");
                // 3. Outer circle LAST
                AddCircle(sb, 0, 0, outerD / 2.0, "0");
                AppendFooter(sb);

                fileName = "MatBich_D" + FmtTag(outerD);
                if (innerD > 0) fileName += "_d" + FmtTag(innerD);
                if (hasBolts) fileName += "_" + boltCount + "lo" + FmtTag(boltHoleD) + "_PCD" + FmtTag(pcd);
                fileName += ".dxf";

                summary = "Hình tròn Ø" + Fmt(outerD) +
                          (innerD > 0 ? (" / lỗ trong Ø" + Fmt(innerD)) : "") +
                          (hasBolts ? (" / " + boltCount + " lỗ Ø" + Fmt(boltHoleD) + " PCD " + Fmt(pcd)) : "");
            }
            else if (kind == "rect")
            {
                double w = GetDbl(args, "width", 0);
                double h = GetDbl(args, "height", 0);
                double centerHoleD = GetDbl(args, "centerHoleD", 0);
                double centerX = GetDbl(args, "centerX", 0);
                double centerY = GetDbl(args, "centerY", 0);
                double boltHoleD = GetDbl(args, "boltHoleD", 0);
                double marginX = GetDbl(args, "boltMarginX", 0);
                double marginY = GetDbl(args, "boltMarginY", 0);

                if (w <= 0.5 || h <= 0.5 || w > 6200 || h > 6200)
                    return Fail("Chiều rộng và Chiều dài phải > 0.5 mm");

                bool hasCenter = centerHoleD > 0;
                double cx = (centerX > 0) ? centerX : (w / 2.0);
                double cy = (centerY > 0) ? centerY : (h / 2.0);
                if (hasCenter)
                {
                    double rc = centerHoleD / 2.0;
                    if (cx - rc <= 0 || cx + rc >= w || cy - rc <= 0 || cy + rc >= h)
                        return Fail("Lỗ tròn giữa (Ø" + Fmt(centerHoleD) + ") vượt ra ngoài kích thước tấm " + Fmt(w) + "×" + Fmt(h));
                }

                bool hasBolts = (boltHoleD > 0 && marginX > 0);
                if (boltHoleD > 0 && marginX <= 0)
                    return Fail("Hãy nhập Khoảng cách Tim lỗ ốc từ mép (> 0) khi có Đường kính lỗ ốc");
                double mx = marginX;
                double my = (marginY > 0) ? marginY : marginX;
                if (hasBolts)
                {
                    double rb = boltHoleD / 2.0;
                    if (mx - rb <= 0 || my - rb <= 0 || mx * 2 >= w || my * 2 >= h)
                        return Fail("4 lỗ ốc góc (Ø" + Fmt(boltHoleD) + ", mép " + Fmt(mx) + "×" + Fmt(my) + ") vượt giới hạn tấm!");
                }

                AppendHeader(sb);
                // Smallest shapes first: 4 corner bolt holes -> center hole -> outer rectangle LAST!
                if (hasBolts)
                {
                    double rb = boltHoleD / 2.0;
                    AddCircle(sb, mx, my, rb, "0");
                    AddCircle(sb, w - mx, my, rb, "0");
                    AddCircle(sb, w - mx, h - my, rb, "0");
                    AddCircle(sb, mx, h - my, rb, "0");
                }
                if (hasCenter) AddCircle(sb, cx, cy, centerHoleD / 2.0, "0");
                // Outer rectangle (0,0) -> (w,h)
                AddLine(sb, 0, 0, w, 0, "0");
                AddLine(sb, w, 0, w, h, "0");
                AddLine(sb, w, h, 0, h, "0");
                AddLine(sb, 0, h, 0, 0, "0");
                AppendFooter(sb);

                fileName = "BanMa_" + FmtTag(w) + "x" + FmtTag(h);
                if (hasCenter) fileName += "_Lo" + FmtTag(centerHoleD);
                if (hasBolts) fileName += "_4lo" + FmtTag(boltHoleD);
                fileName += ".dxf";

                summary = "Bản mã " + Fmt(w) + "×" + Fmt(h) + " mm" +
                          (hasCenter ? (" / lỗ giữa Ø" + Fmt(centerHoleD)) : "") +
                          (hasBolts ? (" / 4 lỗ ốc Ø" + Fmt(boltHoleD)) : "");
            }
            else if (kind == "triangle")
            {
                double side1 = GetDbl(args, "side1", 0); // vertical Y
                double side2 = GetDbl(args, "side2", 0); // horizontal X
                bool singleOnly = GetBool(args, "singleOnly", false);

                if (side1 <= 0.5 || side2 <= 0.5 || side1 > 6200 || side2 > 6200)
                    return Fail("Cạnh 1 và Cạnh 2 phải > 0.5 mm");

                AppendHeader(sb);
                if (!singleOnly)
                {
                    // Paired gusset (rectangle side2 x side1 + 1 shared diagonal cut line = 2 gussets, zero scrap!)
                    AddLine(sb, 0, 0, side2, 0, "0");
                    AddLine(sb, side2, 0, side2, side1, "0");
                    AddLine(sb, side2, side1, 0, side1, "0");
                    AddLine(sb, 0, side1, 0, 0, "0");
                    AddLine(sb, 0, side1, side2, 0, "0"); // Diagonal split line
                }
                else
                {
                    // Single right triangle
                    AddLine(sb, 0, 0, side2, 0, "0");
                    AddLine(sb, side2, 0, 0, side1, "0");
                    AddLine(sb, 0, side1, 0, 0, "0");
                }
                AppendFooter(sb);

                fileName = "KeTamGiac_" + FmtTag(side1) + "x" + FmtTag(side2) + (singleOnly ? "_Don.dxf" : "_Doi.dxf");
                summary = "Ke tam giác " + Fmt(side1) + "×" + Fmt(side2) + " mm (" + (singleOnly ? "1 chiếc đơn" : "ghép đôi + đường chéo") + ")";
            }
            else if (kind == "line")
            {
                double horz = GetDbl(args, "horizontal", 0); // Ngang (X)
                double vert = GetDbl(args, "vertical", 0);   // Dọc (Y)

                if (horz < 0 || vert < 0)
                    return Fail("Kích thước Ngang và Dọc không được âm");
                if (horz <= 0.5 && vert <= 0.5)
                    return Fail("Hãy nhập kích thước Ngang hoặc Dọc > 0.5 mm");
                if (horz > 6200 || vert > 6200)
                    return Fail("Kích thước đường thẳng vượt giới hạn bàn cắt (tối đa 6200 mm)");

                AppendHeader(sb);
                if (vert <= 0.0001)
                {
                    // Đường Ngang (horizontal along X axis)
                    AddLine(sb, 0, 0, horz, 0, "0");
                    fileName = "DuongNgang_" + FmtTag(horz) + "mm.dxf";
                    summary = "Đường Ngang " + Fmt(horz) + " mm";
                }
                else if (horz <= 0.0001)
                {
                    // Đường Dọc (vertical along Y axis)
                    AddLine(sb, 0, 0, 0, vert, "0");
                    fileName = "DuongDoc_" + FmtTag(vert) + "mm.dxf";
                    summary = "Đường Dọc " + Fmt(vert) + " mm";
                }
                else
                {
                    // Đường Chéo (diagonal from (0,0) to (horz, vert))
                    AddLine(sb, 0, 0, horz, vert, "0");
                    double diag = Math.Round(Math.Sqrt(horz * horz + vert * vert), 2);
                    fileName = "DuongCheo_" + FmtTag(horz) + "x" + FmtTag(vert) + "mm.dxf";
                    summary = "Đường thẳng chéo " + Fmt(horz) + "×" + Fmt(vert) + " mm (dài " + Fmt(diag) + " mm)";
                }
                AppendFooter(sb);
            }
            else
            {
                return Fail("Loại hình không hỗ trợ: " + kind);
            }

            fullPath = Path.Combine(shapesDir, fileName);
            File.WriteAllText(fullPath, sb.ToString(), Encoding.ASCII);
            Console.WriteLine("[SHAPE] Generated DXF: " + fullPath + " (" + summary + ")");
            return new Dictionary<string, object> { { "ok", true }, { "fullPath", fullPath }, { "fileName", fileName }, { "summary", summary } };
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

        private static double GetDbl(Dictionary<string, object> d, string k, double def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                string s = Convert.ToString(v).Trim().Replace(',', '.');
                double r;
                if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out r)) return r;
            }
            return def;
        }

        private static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int r;
                if (int.TryParse(Convert.ToString(v).Trim(), out r)) return r;
            }
            return def;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                bool r;
                if (bool.TryParse(Convert.ToString(v).Trim(), out r)) return r;
            }
            return def;
        }
    }
}
