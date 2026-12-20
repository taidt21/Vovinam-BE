# Backend Vovinam

Dự án ASP.NET Core 8 dùng EF Core, SQLite và SignalR. Cổng đăng ký WordPress là hệ thống riêng. Dữ liệu đăng ký được chuyển vào ứng dụng qua tệp Excel.

## Khởi động

Tại thư mục này, dùng .NET SDK 8 để chạy

```shell
dotnet build vovinam-backend.csproj -c Release
dotnet run --project vovinam-backend.csproj --launch-profile http -- --LaunchBrowser=false
```

Mở [Swagger](http://localhost:2004/swagger) trong chế độ Development. Bỏ đối số `--LaunchBrowser=false` để ứng dụng tự mở trình duyệt. Cấu hình LAN trong `appsettings.json` mặc định dùng cổng 2004. Xem [hướng dẫn chung](../README.md) nếu cần chạy giao diện hoặc xuất Windows.

## Cấu trúc và quy ước

Mỗi thư mục trong `Features` tập hợp controller, kiểu dữ liệu trao đổi và xử lý riêng của một nghiệp vụ. Khi thêm API, bắt đầu ở thư mục tương ứng. Các namespace hiện có được giữ để giảm số thay đổi ở mã phụ thuộc.

| Thư mục | Trách nhiệm |
|---|---|
| `Features/Access` | Đăng nhập quản trị, tài khoản thư ký và sân được gán |
| `Features/Tournament` | Thông tin giải, nội dung thi, thông số sân, logo thẻ và đặt lại giải |
| `Features/Registration` | Đoàn, VĐV, cán bộ đoàn, ảnh và tệp đăng ký trong `Import` |
| `Features/Combat` | Trận, sơ đồ, xác thực nhánh, chốt và sửa kết quả |
| `Features/Quyen` | Lượt thi, thứ tự, điểm giám định, khóa và xác nhận hoàn thành |
| `Features/Referees` | Phân công trọng tài và trạng thái chọn thiết bị |
| `Features/Results` | Xử lý hòa, tổng sắp, huy chương và ánh xạ kết quả |
| `Features/Display` | Giờ máy chủ, điều khiển Chrome hoặc Edge trên màn hình phụ Windows |
| `Realtime/Hubs` | Các phương thức của `MatchHub` tại `/hubs/match` |
| `Realtime/State` | Trạng thái sân, đồng hồ, bấm điểm, nhật ký và tóm tắt |
| `Infrastructure` | Đăng ký dịch vụ, JWT, CORS, khởi động, nhật ký, trình duyệt và dịch vụ ảnh |
| `Data`, `Models`, `Migrations` | DbContext, thực thể lưu trữ và lịch sử thay đổi cơ sở dữ liệu |

`Program.cs` đặt thứ tự middleware và khởi động dịch vụ. `MatchesController` được chia thành các tệp partial. Phần `.Draw.cs` dùng `BracketValidator.cs` trước khi thay sơ đồ. Phần `.Results.cs` gọi `MatchResultService` để chốt trận và sửa người đi tiếp. `MatchResultRules` kiểm tra yêu cầu sửa và quan hệ với vòng sau. `QuyenScoreService` xử lý phiếu và khóa điểm. `QuyenScoreRules` kiểm tra đúng lượt và thời gian chấm. Hai service dùng `CommandResult` để trả lỗi nghiệp vụ, lớp HTTP ánh xạ sang mã phản hồi qua `CommandResponse`. `LiveCourtStateStore` vẫn là một singleton. Các tệp partial của nó dùng chung trạng thái và cơ chế đồng bộ.

## Dữ liệu và triển khai

- EF tự áp dụng migration khi khởi động. Khi đổi cấu trúc lưu trữ, tạo migration mới và kiểm tra nâng cấp trên bản sao. Giữ lịch sử migration cũ.
- `vovinam.db` và thư mục `logs` nằm cạnh chương trình đang chạy. Bản Debug thông thường đặt chúng trong `bin/Debug/net8.0`. Ảnh do người dùng tải lên nằm trong `wwwroot/uploads` của ứng dụng đang chạy.
- Giữ kín `AdminAuth` và `Jwt`. Cấu hình triển khai có thể dùng biến môi trường `AdminAuth__Username`, `AdminAuth__Password` và `Jwt__Key`. Một số API đọc và thao tác lựa chọn thiết bị được dùng ở trang trọng tài, màn hình công khai. Chỉ vận hành trên mạng dành cho giải.
- Script `scripts/publish.cjs` cần hai dự án cùng cấp và đã chạy `npm ci` ở frontend. Bản dựng tạm nằm trong `bin/.vovinam-publish-work`. Khi cài vào `bin/publish`, script giữ DB, log và ảnh đã tải lên. Lần đầu script chép cấu hình từ dự án. Khi phát hành lại, các tệp appsettings đã có trong bin/publish được giữ nguyên. Nếu bạn chủ động sửa cấu hình dự án, hãy đối chiếu và cập nhật các giá trị tương ứng ở máy chủ.
- Nếu có thông báo phục hồi thất bại, giữ thư mục tạm và đối chiếu `previous` với `bin/publish` trước khi build lại. Xem [quy trình nâng cấp](../docs/HUONG-DAN.txt).


## Vận hành sân

- Lệnh điều hành SignalR dành cho Admin và BanThuKy kiểm tra sân của tài khoản đã phân công. Trang xem, lựa chọn giám định và luồng gửi phiếu trọng tài tiếp tục hoạt động theo cơ chế cũ.
- Sau khi khởi động lại, sân nạp tối đa 300 dòng nhật ký từ SQLite. Trận mở mới bằng SwitchCourtMatch có thêm mốc `logFromUtc` trong trạng thái trực tiếp để tách các lần đấu lại. Với bản lưu cũ thiếu mốc này, nhật ký được tra theo mã trận. Phiếu bấm chưa đạt đồng thuận trước lúc mất kết nối máy chủ không được chuyển sang phiên chấm mới.
- Nhật ký vận hành chuyển tệp theo ngày khi ghi. Lệnh `--backup` chạy riêng trên máy chủ Windows đã dừng, xem [cách dùng](../docs/HUONG-DAN.txt).
