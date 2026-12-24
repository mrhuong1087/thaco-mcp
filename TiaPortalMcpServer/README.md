# TIA Portal V17 Openness MCP Server

MCP Server điều khiển **Siemens TIA Portal V17** thông qua **TIA Portal Openness API (`Siemens.Engineering.dll` V17)** trên giao thức JSON-RPC 2.0 (`stdio`).

## Kiến trúc & Ràng buộc Kỹ thuật

- **Target Framework:** `.NET Framework 4.8` (`net48`), bắt buộc `x64` (`Prefer32Bit=false`) để tương thích `Siemens.Engineering.dll` V17.
- **Zero-Copy Reference:** `Siemens.Engineering.dll` dùng `<Private>false</Private>` và được nạp động qua `TiaOpennessResolver` (`AppDomain.CurrentDomain.AssemblyResolve`) trước khi bất kỳ kiểu Openness nào được JIT-compile.
- **STA Dispatcher:** Mọi lời gọi Openness chạy trên một thread `ApartmentState.STA` chuyên biệt (`TiaStaDispatcher`) có timeout rõ ràng.
- **An toàn Industrial Safety Gate:**
  - Mọi tool ghi file/thay đổi project/lifecycle đều hỗ trợ `dryRun=true`.
  - Các lệnh có nguy cơ ghi đè/mất dữ liệu bắt buộc `confirm=true`:
    - `tia_save_project`
    - `tia_close_project`
    - `tia_disconnect` (khi đóng instance TIA Portal do MCP tự launch)
    - `tia_import_xml` (khi `overrideExisting=true`)
    - `tia_import_scl_source` (khi `overrideExisting=true`)
- **Backup-First:** Luôn gọi `tia_archive_project` để lưu bản `.zap17` trước khi import/overwrite block.

## Biến môi trường

| Biến | Mặc định | Ý nghĩa |
| :--- | :--- | :--- |
| `TIA_PORTAL_ROOT` | `C:\Program Files\Siemens\Automation` | Thư mục gốc cài đặt Siemens Automation |
| `TIA_PORTAL_VERSION` | `V17` | Phiên bản TIA Portal |
| `TIA_OPENNESS_DIR` | *(tự tính từ Root/Version)* | Đường dẫn trực tiếp tới thư mục `PublicAPI\V17` |
| `TIA_TIMEOUT_MS` | `60000` | Timeout cho mỗi lệnh Openness (ms) |

## Điều kiện tiên quyết Windows (`[VERIFY ON HARDWARE]`)

1. **Nhóm người dùng `Siemens TIA Openness`:** Tài khoản Windows chạy MCP phải thuộc local group `Siemens TIA Openness`. Quản trị viên chạy:
   ```powershell
   net localgroup "Siemens TIA Openness" "$env:USERDOMAIN\$env:USERNAME" /add
   ```
   Sau đó **Sign out & Sign in lại** (hoặc khởi động lại máy) để token nhóm có hiệu lực.
2. **TIA Openness Firewall:** Lần đầu tiên MCP attach/launch TIA Portal V17, hộp thoại bảo mật **Openness Firewall** sẽ xuất hiện — chọn **Yes** (hoặc **Yes to all**) để cấp quyền cho `TiaPortalMcpServer.exe`.

## Danh sách 18 MCP Tools

1. `tia_check_environment` — Kiểm tra DLL V17, x64, nhóm `Siemens TIA Openness`, tiến trình TIA đang chạy.
2. `tia_list_processes` — Liệt kê các tiến trình TIA Portal V17 đang mở.
3. `tia_attach` — Kết nối vào tiến trình TIA Portal V17 đang chạy.
4. `tia_launch` — Mở mới TIA Portal V17 (`WithUserInterface` / `WithoutUserInterface`).
5. `tia_disconnect` — Ngắt kết nối (cần `confirm=true` nếu đóng instance do MCP launch).
6. `tia_status` — Trạng thái phiên làm việc hiện tại.
7. `tia_open_project` — Mở file `.ap17`.
8. `tia_create_project` — Tạo project mới.
9. `tia_archive_project` — Lưu trữ backup `.zap17`.
10. `tia_save_project` — Lưu / SaveAs project (cần `confirm=true`).
11. `tia_close_project` — Đóng project (cần `confirm=true`).
12. `tia_list_devices` — Liệt kê device groups, devices, device items và PLC software containers.
13. `tia_list_blocks` — Liệt kê OB/FB/FC/DB đệ quy kèm number, language, group path, consistency, memory layout.
14. `tia_list_tags_and_types` — Liệt kê tag tables, UDTs và chi tiết tag (khi truyền `tagTableName`).
15. `tia_export_block` — Xuất block / tag table / UDT ra SimaticML XML.
16. `tia_import_xml` — Nhập SimaticML XML (`confirm=true` khi `overrideExisting=true`).
17. `tia_import_scl_source` — Nhập file nguồn ngoài (`.scl`, `.db`, `.udt`, `.awl`) và chạy `GenerateBlocksFromSource`.
18. `tia_compile` — Compile `software`, `hardware`, hoặc `both` và trả danh sách error/warning đã flatten.

## Build & Self-Test

```powershell
dotnet build "D:\VS Code\PLC Program\TiaPortalMcpServer\TiaPortalMcpServer.csproj" -c Release
& "D:\VS Code\PLC Program\TiaPortalMcpServer\bin\Release\net48\TiaPortalMcpServer.exe" --self-test
```

Xác nhận `Siemens.Engineering.dll` **không** được copy vào `bin\Release\net48\`.
