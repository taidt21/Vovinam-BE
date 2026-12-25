# Backend Vovinam

Dự án ASP.NET Core 8 dùng EF Core, Firebird Embedded 5.0, SQLite và SignalR. Cổng đăng ký WordPress là hệ thống riêng. Dữ liệu đăng ký được chuyển vào ứng dụng qua tệp Excel.

## Khởi động

Tại thư mục này, dùng .NET SDK 8 để chạy

```shell
dotnet build vovinam-backend.csproj -c Release
dotnet run --project vovinam-backend.csproj --launch-profile http -- --LaunchBrowser=false
```

Mở [Swagger](http://localhost:2004/swagger) trong chế độ Development. Bỏ đối số `--LaunchBrowser=false` để ứng dụng tự mở trình duyệt. Cấu hình LAN trong `appsettings.json` mặc định dùng cổng 2004. Để sửa giao diện, chạy thêm `npm run dev` trong `vovinam-frontend` (xem README ở đó). Để tạo bản Windows, chạy `build-publish.bat`, kết quả nằm trong `bin/publish`.

## Chuyển từ V8 sang Firebird Embedded 5.0.4 trên Windows x64

1. Chờ các sân đồng bộ xong, kết thúc các lượt đang thi và dừng máy chủ. Sao lưu thư mục đang vận hành, gồm cả ảnh, cấu hình và các tệp đi kèm SQLite.
2. Chạy `build-publish.bat` trong `vovinam-backend`. Lần đầu cần mạng để lấy NuGet và bộ Firebird Windows x64. Script kiểm tra SHA-256 và giữ gói trong `bin`. Có thể đặt trước [gói chính thức](https://github.com/FirebirdSQL/firebird/releases/download/v5.0.4/Firebird-5.0.4.1812-0-windows-x64.zip) tại `bin/Firebird-5.0.4.1812-0-windows-x64.zip`.
3. Giữ nguyên thư mục `firebird` và tệp `firebird.enabled` cạnh EXE. Bản phát hành mới chưa có dữ liệu sẽ tạo Firebird khi mở lần đầu. Nếu có `vovinam.db`, ứng dụng tiếp tục dùng SQLite đến khi chuyển thành công.
4. Để chuyển giải cũ, mở PowerShell tại thư mục chứa **cả** EXE mới và `vovinam.db` đang sử dụng, thường là `bin/publish`. Kiểm tra đúng thư mục giải. Chạy từng lệnh và chỉ tiếp tục khi lệnh trước thành công.

```powershell
.\vovinam-backend.exe --backup
.\vovinam-backend.exe --use-firebird
.\vovinam-backend.exe
```

Bộ chuyển đọc SQLite ở chế độ chỉ đọc và kiểm tra từng cột của 19 bảng trước khi kích hoạt. Nếu còn tệp phiếu chờ, hãy mở lại máy chủ cũ để lưu hết rồi dừng và thử lại. Không xóa phiếu thủ công. Khi chuyển xong, kiểm tra tên giải, danh sách, điểm và bảng huy chương trước khi thi đấu. Chỉ chạy một máy chủ và để dữ liệu trên ổ đĩa cục bộ có quyền ghi.

- Sau khi chuyển, dữ liệu đang dùng là `vovinam.fdb` và dấu kích hoạt là `firebird.active`. Tệp `vovinam.db` cũ không nhận điểm mới. Nếu mất tệp Firebird, ứng dụng sẽ dừng để tránh dùng nhầm dữ liệu cũ.
- Sao lưu bằng `--backup` sau khi dừng máy chủ. Bản Firebird dùng `gbak` để sao lưu rồi phục hồi thử, đóng gói `vovinam.fdb`, `firebird.active` và ảnh. Cấu hình và khóa đăng nhập phải giữ riêng. Phục hồi vào một thư mục phát hành **mới** đã dừng, giải nén đúng cấu trúc cạnh EXE, dùng lại cấu hình và kiểm tra trước khi thay bản đang dùng.
- Nếu cần quay lại V8, dùng bản sao đầy đủ trước chuyển đổi. Dữ liệu phát sinh sau khi đổi sang Firebird không được đồng bộ ngược vào SQLite.
- `dotnet run` không tự đóng gói thư viện gốc. Có thể trỏ biến môi trường `VOVINAM_FB_HOME` đến bộ Embedded 5.0 x64, chạy lệnh chuyển với DLL trong thư mục đầu ra. Mặc định môi trường phát triển vẫn sử dụng SQLite nếu chưa kích hoạt Firebird.

## Cấu trúc và quy ước

Mỗi thư mục trong `Features` tập hợp controller, kiểu dữ liệu trao đổi và xử lý riêng của một nghiệp vụ. Khi thêm API, bắt đầu ở thư mục tương ứng. Các namespace hiện có được giữ để giảm số thay đổi ở mã phụ thuộc.

| Thư mục | Trách nhiệm |
|---|---|
| `Features/Access` | Đăng nhập quản trị, tài khoản thư ký và sân được gán |
| `Features/Tournament` | Thông tin giải, nội dung thi, thông số sân, logo thẻ và đặt lại giải |
| `Features/Registration` | Đoàn, VĐV, cán bộ đoàn, ảnh và tệp đăng ký trong `Import` |
| `Features/Combat` | Trận, sơ đồ, xác thực nhánh, chốt và sửa kết quả |
| `Features/Quyen` | Lượt thi, thứ tự, điểm giám định, khóa và xác nhận hoàn thành |
| `Features/Referees` | Phân công trọng tài và thiết bị đang giữ tên |
| `Features/Results` | Xử lý hòa, tổng sắp, huy chương và ánh xạ kết quả |
| `Features/Display` | Giờ máy chủ, điều khiển Chrome hoặc Edge trên màn hình phụ Windows |
| `Realtime/Hubs` | Các phương thức của `MatchHub` tại `/hubs/match` |
| `Realtime/State` | Trạng thái sân, đồng hồ, bấm điểm, nhật ký và tóm tắt |
| `Infrastructure` | Đăng ký dịch vụ, JWT, CORS, khởi động, nhật ký, trình duyệt và dịch vụ ảnh |
| `Data`, `Models`, `Migrations` | DbContext, thực thể lưu trữ và lịch sử thay đổi cơ sở dữ liệu |

`Program.cs` đặt thứ tự middleware và khởi động dịch vụ. `MatchesController` được chia thành các tệp partial. Phần `.Draw.cs` dùng `BracketValidator.cs` trước khi thay sơ đồ. Phần `.Results.cs` gọi `MatchResultService` để chốt trận và sửa người đi tiếp. `MatchResultRules` kiểm tra yêu cầu sửa và quan hệ với vòng sau. `QuyenScoreService` xử lý phiếu và khóa điểm. `QuyenScoreRules` kiểm tra đúng lượt và thời gian chấm. Hai service dùng `CommandResult` để trả lỗi nghiệp vụ, lớp HTTP ánh xạ sang mã phản hồi qua `CommandResponse`. `LiveCourtStateStore` vẫn là một singleton. Các tệp partial của nó dùng chung trạng thái và cơ chế đồng bộ.

## Dữ liệu và triển khai

- SQLite dùng migration EF khi khởi động. Firebird có phiên bản riêng trong bảng `VOVINAM_SCHEMA`. Khi đổi cấu trúc lưu trữ, làm ba việc: tạo migration mới cho SQLite, thêm một bước vào cuối `TournamentDatabase.Upgrades` cho Firebird, và nếu có bảng mới thì thêm vào `TournamentImport` cùng `TournamentArchive`. Khi khởi động, máy chủ chép dữ liệu Firebird vào `backups` rồi chạy các bước còn thiếu. Nếu quên thêm bước, máy chủ báo tên cột thiếu và không mở. Luôn thử nâng cấp trên bản sao. Giữ lịch sử migration cũ.
- `vovinam.fdb` hoặc `vovinam.db` và thư mục `logs` nằm cạnh chương trình đang chạy. Bản Debug thông thường đặt chúng trong `bin/Debug/net8.0`. Ảnh do người dùng tải lên nằm trong `wwwroot/uploads` của ứng dụng đang chạy.
- Khóa JWT và tài khoản quản trị nằm trong `appsettings.Local.json` cạnh `appsettings.json`. Tệp này không vào git và không đi kèm bản phát hành. Lần chạy đầu, máy chủ tự sinh khóa JWT, và sinh mật khẩu quản trị nếu chưa cấu hình ở nơi nào. Để đổi mật khẩu, sửa `AdminAuth` trong tệp này rồi khởi động lại. Các biến môi trường `AdminAuth__Username`, `AdminAuth__Password` và `Jwt__Key` vẫn được ưu tiên hơn. Không ghi mật khẩu vào `appsettings.json`.
- Token của thư ký mất hiệu lực ngay khi tài khoản bị xóa, đổi mật khẩu hoặc đổi sân. Token quản trị mất hiệu lực khi đổi `AdminAuth`.
- Giám định chỉ cần chọn tên. Máy đầu tiên chọn được cấp mã riêng để gửi phiếu, máy khác không dùng được tên đó cho đến khi Bàn thư ký bấm Reset lựa chọn. Mã băm lưu trong `judge-devices.json` cạnh cơ sở dữ liệu. Nếu mất tệp này, giám định chọn lại tên.
- Một số API đọc vẫn mở cho trang trọng tài và màn hình công khai. Chỉ vận hành trên mạng dành cho giải.
- Script `scripts/publish.cjs` cần hai dự án cùng cấp và đã chạy `npm ci` ở frontend. Bản dựng tạm nằm trong `bin/.vovinam-publish-work`. Khi cài vào `bin/publish`, script giữ DB, log và ảnh đã tải lên. Lần đầu script chép cấu hình từ dự án. Khi phát hành lại, các tệp appsettings đã có trong bin/publish được giữ nguyên. Nếu bạn chủ động sửa cấu hình dự án, hãy đối chiếu và cập nhật các giá trị tương ứng ở máy chủ.
- Nếu có thông báo phục hồi thất bại, giữ thư mục tạm và đối chiếu `previous` với `bin/publish` trước khi build lại. Khi đã chắc `bin/publish` chạy đúng, xóa `bin/.vovinam-publish-work` thì mới build lại được.


## Vận hành sân

- Lệnh điều hành SignalR dành cho Admin và BanThuKy và các API REST thay đổi dữ liệu của sân đều kiểm tra sân của tài khoản đã phân công. Thư ký chưa gán sân thao tác được trên mọi sân. Phiếu của giám định phải kèm mã thiết bị đã nhận tên.
- Sau khi khởi động lại, sân nạp tối đa 300 dòng nhật ký từ cơ sở dữ liệu. Trận mở mới bằng SwitchCourtMatch có thêm mốc `logFromUtc` trong trạng thái trực tiếp để tách các lần đấu lại. Với bản lưu cũ thiếu mốc này, nhật ký được tra theo mã trận. Phiếu bấm chưa đạt đồng thuận trước lúc mất kết nối máy chủ không được chuyển sang phiên chấm mới.
- Máy chủ giữ đồng hồ. `CombatClock` và `QuyenClock` tính thời gian lúc bắt đầu, tạm dừng và kết thúc, bỏ qua mốc giờ trình duyệt gửi lên. `CourtClockService` tự kết thúc hiệp và xử lý hết 60 giây y tế, kể cả khi trang thư ký đã đóng. Trang thư ký reo chuông theo sự kiện `RoundTimeUp`.
- Máy chủ khởi động lại thì trận hoặc lượt quyền đang chạy chuyển sang tạm dừng, thư ký bấm Tiếp tục. Thời gian máy chủ ngừng không bị trừ vào giờ thi đấu hay giờ y tế. Mốc hoạt động cuối ghi mỗi giây vào `clock-alive.txt` cạnh cơ sở dữ liệu.
- Nội dung đã bốc thăm thì khóa thông tin và danh sách đăng ký, muốn sửa phải Reset bốc thăm. Nội dung đang hoặc đã thi thì không bốc thăm lại và không reset được. Quy tắc nằm ở `EventProgress`.
- Số hiệp từ 1 đến 5, thời gian hiệp và nghỉ từ 10 đến 600 giây. Quy tắc nằm ở `CourtSettingsRules`.
- Chống trùng khóa điểm, phiếu, kết quả và dấu hoàn thành của lượt quyền bằng chỉ mục duy nhất. `ScoreIndexes` tạo khi khởi động cho cả SQLite và Firebird. Nếu dữ liệu cũ đã có dòng trùng, máy chủ ghi cảnh báo vào `logs` và vẫn chạy.
- Khóa điểm quyền chỉ tính 5 giám định đang ngồi vị trí 1-5 của sân. Phiếu của người đã được thay bị bỏ khi khóa.
- Nhật ký vận hành chuyển tệp theo ngày khi ghi. Lệnh `--backup` chạy riêng trên máy chủ Windows đã dừng: mở PowerShell tại thư mục chứa EXE và chạy `.\vovinam-backend.exe --backup`. Kết quả nằm trong thư mục `backups`.
- Trang Thiết lập giải có nút tải toàn bộ dữ liệu giải kèm ảnh thành một tệp JSON, dùng được khi máy chủ đang chạy. Tệp chỉ nhập lại được vào phần mềm đang trống. Tài khoản thư ký và cấu hình đăng nhập không nằm trong tệp. Xử lý nằm ở `TournamentArchive`.
