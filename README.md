# 2DCutAhead2.0 Remote Control (Android APK + Web + 4G Tailscale)

Hệ thống điều khiển và giám sát máy cắt CNC Laser **Raytools 2DCutAhead2.0** từ xa qua Wi-Fi LAN và Internet 4G.

## Kiến trúc siêu nhẹ cho máy CNC
- **PC Bridge Server** (`server/CncRemoteServer.exe`): 1 file `.exe` C# (.NET Framework 4.8 có sẵn trên Windows), tốn ~20–30 MB RAM, < 1–2% CPU.
  - **Điều khiển an toàn**: Gọi trực tiếp API WirelessApp gốc của Raytools (`127.0.0.1:7788`), giữ nguyên khóa an toàn phần mềm và watchdog tự động nhả phím Jog sau 750ms nếu rớt mạng.
  - **Đọc tọa độ & trạng thái thời gian thực**: Đọc Modbus TCP (`127.0.0.1:502`) + từ điển lỗi `LinuxWarning.xml`.
  - **Xem màn hình & thao tác từ xa**: Stream ảnh nén tối ưu 4G + điều khiển chuột/phím tắt.
  - **Quản lý bản vẽ**: Tải lên trực tiếp vào `E:\ban ve`.
  - **Thông báo lỗi / dừng máy / cắt xong**: Đẩy thông báo nền lên App Android + Telegram Bot dự phòng.
- **App Android (`.apk`) & Web dùng chung 1 giao diện (`www/`)**:
  - Hỗ trợ **Tự động kiểm tra & cập nhật trực tiếp từ GitHub Releases** ngay trong App Android!

## Hướng dẫn nhanh
1. **Khởi động Server trên máy CNC**: Chạy `server\Start_Server.bat` (chấp nhận quyền Administrator để mở tường lửa cổng `8899` và điều khiển chuột vào `2DCutAhead2.0`).
2. **Cài App lên điện thoại Android**: Copy file `releases\2DCutRemote-v1.0.0.apk` sang điện thoại (hoặc tải từ GitHub Release) và cài đặt.
3. **Kết nối 4G từ xa bằng Tailscale**: Cài app **Tailscale** trên điện thoại Android, đăng nhập **cùng tài khoản Tailscale** với máy tính CNC. Trong App chọn **4G Tailscale** (`http://100.121.86.11:8899`) và nhập mã PIN mặc định `130397`.
4. **Cài đặt GitHub để tự cập nhật App sau này**:
   - Lần đầu: chạy `Setup_GitHub.bat` để đăng nhập GitHub và đẩy dự án lên kho GitHub của bạn.
   - Các lần chỉnh sửa sau: chạy `Publish_Update.bat` — script tự động tăng phiên bản, build lại `.apk`, đẩy lên GitHub và tạo Release mới. Trên điện thoại chỉ cần vào **Cài đặt → Kiểm tra & Cập nhật App**.
5. **Cấu hình Telegram Bot dự phòng** *(tùy chọn)*:
   - Trên Telegram nhắn `/newbot` cho `@BotFather` để lấy **Bot Token**, nhắn `@userinfobot` để lấy **Chat ID**.
   - Vào tab **Cài đặt** trong App, bật Telegram, dán Token + Chat ID, bấm **Lưu cài đặt** và **Gửi tin thử Telegram**.
