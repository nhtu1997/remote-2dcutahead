# Hướng dẫn Sao lưu & Khôi phục — 2DCutAhead2.0 Remote (`v1.10.0`)

## 1. Cấu trúc hệ thống hiện tại (`v1.10.0`)
- **PC Bridge Server**: `server/CncRemoteServer.exe` (C# `.NET Framework 4.8`, biên dịch bằng `server/Build_Server.bat`, tự khởi động quyền Administrator qua `server/Start_Server_Auto.bat` & Task Scheduler `2DCutAheadRemoteServer`).
- **Giao diện Web / Android WebView dùng chung**: thư mục `www/` (`index.html`, `style.css`, `app.js`).
- **Ứng dụng Android Native**: thư mục `android/` (biên dịch APK ký sẵn bằng `Build_APK.bat` → xuất ra `releases/2DCutRemote-vX.Y.Z.apk`, cập nhật OTA trực tiếp từ GitHub Releases).
- **Cổng kết nối dịch vụ**:
  - Remote Server HTTP + WebSocket + 60fps MJPEG Stream: cổng **`8899`**
  - 2DCutAhead2.0 Modbus TCP (đọc tọa độ, trạng thái, báo động): cổng **`502`**
  - 2DCutAhead2.0 OPC UA (tùy chọn chạy ngầm): cổng **`4840`**

## 2. Sơ đồ card mạng trên máy tính CNC (Lưu ý quan trọng khi khôi phục)
Mainboard công nghiệp (`ELSKY QM9600-QM9700-6C-I219`) có **2 cổng LAN onboard đều đang dùng IP tĩnh cho thiết bị CNC/Laser** — **KHÔNG đổi sang DHCP**:
- **Cổng LAN 1 (`Realtek PCIe GbE`, `1 Gbps`)**: IP tĩnh **`192.168.3.89/24`** (không Gateway) → Nối tới **Bộ điều khiển CNC Raytools** (`192.168.3.137`) của `2DCutAhead2.0.exe`.
- **Cổng LAN 2 (`Intel I219-V`, `100 Mbps`)**: IP tĩnh **`192.168.0.30/24`** (không Gateway) → Nối tới **Thiết bị/nguồn `G6_Series.exe`** (`192.168.0.178:4196`).
- **Mạng LAN xưởng / Internet**: Dùng qua **USB Wi-Fi** hoặc **USB-to-Ethernet (LAN rời)** nhận DHCP dải `192.168.1.x` (hoặc dùng Switch có nguồn cắm chung với Cổng LAN 2 + thêm IP phụ `192.168.1.x`).

## 3. Vị trí lưu trữ 2 lớp (An toàn tuyệt đối)
1. **Trên GitHub (`nhtu1997/remote-2dcutahead`)**:
   - Toàn bộ mã nguồn (`server/*.cs`, `www/*`, `android/*`, các file `.bat`).
   - Toàn bộ nhật ký cuộc trò chuyện phát triển từ `v1.0` đến `v1.10.0`: [CONVERSATION_ARCHIVE.md](./CONVERSATION_ARCHIVE.md) *(đã tự động ẩn toàn bộ mật khẩu/PIN/IP riêng tư/Wi-Fi SSID vì repo ở chế độ Public phục vụ cập nhật OTA trên điện thoại)*.
   - Toàn bộ file APK các bản phát hành trong mục **GitHub Releases**.
2. **Bản sao lưu đầy đủ cục bộ trên ổ đĩa `F:\Backup 2d CutAhead\`**:
   - Chứa đầy đủ các file **bí mật không đẩy lên GitHub**:
     - `server/config.json` (Mã PIN, cấu hình Telegram, tọa độ Điểm An Toàn & Điểm RO, đường dẫn thư mục).
     - `android/app/cnc-remote.jks` (Keystore ký APK để các bản cập nhật sau cài đè mượt trên Android).
     - `server/CncRemoteServer.exe`, `server/CncRemoteServer.new.exe` & `releases/2DCutRemote-v1.10.0.apk`.
   - Chứa trọn bộ cấu hình gốc của `2DCutAhead2.0` (`System`, `MachineConfigParamters`, `AheadLaserConfigFiles_Work`, `HTools`, `.config`) và toàn bộ bảng **Thông số cắt thép OXY (`.H6PTools`)**.
   - Chứa bản ghi thô đầy đủ không che của toàn bộ cuộc trò chuyện (`Conversation_Full_RAW/transcript_full.jsonl` & `CONVERSATION_FULL_LOCAL.md`).

## 4. Cách khôi phục nhanh khi cài lại Windows / đổi máy tính CNC
1. Chép lại thư mục `Remote_2DCutAhead2.0` từ `F:\Backup 2d CutAhead\Backup_v1.10.0_...\Remote_2DCutAhead2.0` về `D:\Remote 2DCutAhead2.0` (hoặc `git clone https://github.com/nhtu1997/remote-2dcutahead.git` rồi chép `server/config.json` và `android/app/cnc-remote.jks` từ ổ `F:` vào).
2. Cài đặt đúng IP tĩnh cho 2 cổng LAN thiết bị (`192.168.3.89` cho CNC, `192.168.0.30` cho `G6_Series`).
3. Bấm đúp `server\Install_AutoStart.bat` để đăng ký tự chạy cùng Windows ở quyền Administrator + mở cổng tường lửa `8899`.
4. Kiểm tra `2DCutAhead2.0` đã bật **Start Modbus TCP** trong `2DCutAheadConfig → Advanced Option`.
5. Cài đặt Tailscale (nếu dùng 4G từ xa) và cập nhật IP mới trong tab **Cài đặt** trên app điện thoại.
