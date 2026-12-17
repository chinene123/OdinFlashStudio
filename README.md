# ⚡ Odin3 Multi-Device Flash Studio

Công cụ nạp ROM Samsung chuẩn Odin (`.tar` / `.tar.md5` / `.img.lz4`) chuyên dụng cho dàn máy nhiều cổng USB Hub, hỗ trợ **chọn đích danh từng thiết bị**, **nút đưa máy về Download Boot thuần lệnh ADB**, **cô lập cổng COM tuyệt đối** và **tự động cập nhật OTA qua GitHub Releases**.

---

## ✨ Tính năng nổi bật

1. **Chọn thiết bị thông minh trên dàn Hub 20+ máy**:
   - Quét cực nhanh cây thiết bị USB PnP qua `CfgMgr32.dll` kết hợp `adb devices -l` (tự động dùng chung `adb.exe` đang chạy để không làm gián đoạn `QtScrcpy`).
   - Phân biệt chính xác cổng **Odin Download Mode thật** (`PID_685D` / `PID_6601` / `PID_68C3`) với cổng **Modem Android thường** (`PID_6860`), khắc phục triệt để lỗi Odin gốc tự gom toàn bộ cổng COM của các máy đang bật bình thường.
   - Ánh xạ vị trí cổng USB vật lý (`Hub X • Port Y`) giúp nhớ chính xác `Serial` & `Model` của máy sau khi chuyển sang Download Mode.

2. **Nút `⬇️ DOWNLOAD BOOT` trực tiếp**:
   - Gửi thuần lệnh `adb -s <serial> reboot download` cho đúng các máy được tích chọn (không cài đặt bất kỳ APK nào lên máy).
   - Tự động theo dõi và bắt đúng cổng `COM` Download Mode khi máy khởi động vào bootloader.

3. **Khóa cô lập cổng COM khi Flash (`Isolated HKCU SERIALCOMM`)**:
   - Đảm bảo Odin3 Engine **chỉ nhìn thấy và nạp duy nhất cổng COM của thiết bị được tích chọn**, bảo vệ 100% các máy khác đang cắm chung trên Hub.
   - Hỗ trợ đầy đủ 5 khe `BL`, `AP`, `CP`, `CSC`, `USERDATA`, file `PIT`, đọc nhanh danh sách phân vùng `.img.lz4` bên trong gói `.tar` và hiển thị tiến trình thời gian thực trên 8 khe `ID:COM`.

4. **Tự động cập nhật OTA qua GitHub (`☁️ OTA`)**:
   - Tự động kiểm tra phiên bản mới trên GitHub Releases khi mở ứng dụng (kèm kênh dự phòng `ota-manifest.json` không bị giới hạn rate-limit API).
   - Tải gói cập nhật trực tiếp từ GitHub CDN, kiểm tra mã băm toàn vẹn **SHA-256**, tự động tráo bản mới và khởi động lại ứng dụng chỉ với 1 cú nhấp chuột.

---

## 🚀 Cách mở và sử dụng

- **Chạy ngay bản Release**: Mở `Release\OdinFlashStudio.exe` hoặc `Chay_OdinFlashStudio.bat` (Yêu cầu Windows 10/11 x64 + .NET 8 Desktop Runtime + Samsung USB Driver).
- **Biên dịch từ mã nguồn**:
  ```powershell
  dotnet publish OdinFlashStudio.csproj -c Release -r win-x64 --self-contained false -o .\Release
  ```

---

## ☁️ Cách phát hành bản cập nhật OTA mới lên GitHub

Mỗi khi bạn chỉnh sửa code xong và muốn đẩy bản cập nhật OTA mới cho tất cả các máy đang dùng app, chỉ cần chạy **1 lệnh duy nhất** trong PowerShell:

```powershell
.\publish_ota.ps1 -Version 1.0.1 -Notes "Mô tả các thay đổi mới"
```

Script sẽ tự động:
1. Nâng số phiên bản trong `OdinFlashStudio.csproj`
2. Build bản `Release`, đóng gói `OdinFlashStudio-win-x64.zip` và tính mã `SHA-256`
3. Cập nhật `ota-manifest.json`, commit & push lên nhánh `main`
4. Tạo **GitHub Release** `v1.0.1` và đính kèm gói `OdinFlashStudio-win-x64.zip` để các máy khách bấm **Cập nhật OTA** nhận ngay lập tức!
