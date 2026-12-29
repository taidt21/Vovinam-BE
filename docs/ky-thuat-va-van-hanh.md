# Ghi chú kỹ thuật và vận hành

Tài liệu cho người bảo trì mã nguồn và người cài đặt máy chủ. Phần tổng quan nằm ở [README](../README.md).

## Firebird Embedded 5.0.4 trên Windows x64

- Bản phát hành có sẵn bộ Firebird trong thư mục `firebird` cạnh EXE, không cần cài dịch vụ. Lần đầu chạy `build-publish.bat` cần mạng để lấy NuGet và bộ Firebird. Script kiểm tra SHA-256 và giữ gói trong `bin`. Có thể đặt trước [gói chính thức](https://github.com/FirebirdSQL/firebird/releases/download/v5.0.4/Firebird-5.0.4.1812-0-windows-x64.zip) tại `bin/Firebird-5.0.4.1812-0-windows-x64.zip`.
- Trước khi dùng `dotnet run`, chạy `node scripts/firebird-kit.cjs` một lần để giải nén bộ Firebird vào `bin/firebird`. Có thể trỏ biến môi trường `VOVINAM_FB_HOME` đến một bộ Embedded 5.0 x64 khác.
- Dữ liệu đang dùng là `vovinam.fdb`, dấu kích hoạt là `firebird.active`. Nếu chưa có cả hai, máy chủ tạo giải trống. Nếu chỉ còn một trong hai, máy chủ dừng để kiểm tra bản phục hồi.
- Chỉ chạy một máy chủ và để dữ liệu trên ổ đĩa cục bộ có quyền ghi.
- Sao lưu bằng `--backup` sau khi dừng máy chủ. Lệnh dùng `gbak` để sao lưu rồi phục hồi thử, đóng gói `vovinam.fdb`, `firebird.active` và ảnh. Cấu hình và khóa đăng nhập phải giữ riêng. Phục hồi vào một thư mục phát hành **mới** đã dừng, giải nén đúng cấu trúc cạnh EXE, dùng lại cấu hình và kiểm tra trước khi thay bản đang dùng.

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
| `Data`, `Models` | DbContext và thực thể lưu trữ |

`Program.cs` đặt thứ tự middleware và khởi động dịch vụ. `MatchesController` được chia thành các tệp partial. Phần `.Draw.cs` dùng `BracketValidator.cs` trước khi thay sơ đồ. Phần `.Results.cs` gọi `MatchResultService` để chốt trận và sửa người đi tiếp. `MatchResultRules` kiểm tra yêu cầu sửa và quan hệ với vòng sau. `QuyenScoreService` xử lý phiếu và khóa điểm. `QuyenScoreRules` kiểm tra đúng lượt và thời gian chấm. Hai service dùng `CommandResult` để trả lỗi nghiệp vụ, lớp HTTP ánh xạ sang mã phản hồi qua `CommandResponse`. `LiveCourtStateStore` vẫn là một singleton. Các tệp partial của nó dùng chung trạng thái và cơ chế đồng bộ.

## Nội dung thi và tệp Excel từ web

- Bảng `Events` lưu riêng tên bài, hình thức thi, giới tính, nhóm tuổi, hạng cân và số người một đội. `EventNames` ghép tên đầy đủ (`tenDayDu`) và tên ngắn (`tenNgan`), `EventRules` kiểm tra nội dung hợp lệ. Cách ghép tên phải giống `tournament-events.php` trong theme WordPress, vì tệp Excel nhận ra nội dung theo tên này.
- Trang quản trị web xuất một tệp có bốn sheet: `Nội dung`, `Đơn vị`, `VĐV` và `Trưởng đoàn - HLV`. Máy chủ tìm sheet và cột theo tên. Muốn đổi tên cột thì sửa cả `tournament-export.php` trong theme và `ExcelRegistrationImportService`. Thiếu sheet nào thì phần đó giữ nguyên. Riêng tệp chỉ có sheet `Nội dung` thì nhập ở trang Thiết lập giải.
- Dữ liệu đã có được nhận ra như sau: nội dung theo nhóm tuổi và tên đầy đủ, đơn vị theo tên, VĐV theo đơn vị, họ tên và năm sinh, cán bộ theo đơn vị, họ tên và vai trò.
- Lần nhập nào cũng chạy thử trước. Xem trước dừng ở bước đó. Khi nhập thật, máy chủ tải ảnh xong mới khóa ghi và lưu tất cả trong một giao dịch. Dòng lỗi bị bỏ qua, các dòng khác vẫn lưu.
- Không chọn "Sửa cả dữ liệu đã có theo file" thì chỉ thêm mục mới và ảnh còn thiếu. Ô trống luôn có nghĩa là giữ nguyên, muốn bỏ thời gian hoặc số người thì ghi 0. Nội dung đã bốc thăm không đổi được danh sách. Mục có trong phần mềm mà thiếu trong tệp chỉ được liệt kê, không bị xóa.
- Tên tệp ảnh tải về bắt đầu bằng mã của địa chỉ gốc, nên lần nhập sau chỉ tải ảnh mới hoặc ảnh đã đổi. Mất mạng thì vẫn nhập được, máy chủ báo các ảnh còn thiếu. Có mạng thì nhập lại chính tệp đó để lấy nốt.

## Dữ liệu và triển khai

- Phiên bản cấu trúc dữ liệu nằm trong bảng `VOVINAM_SCHEMA`, không dùng migration EF. Khi đổi cấu trúc lưu trữ, thêm một bước vào cuối `TournamentDatabase.Upgrades`, và nếu có bảng mới thì thêm vào `TournamentArchive`. Khi khởi động, máy chủ chép dữ liệu Firebird vào `backups` rồi chạy các bước còn thiếu. Nếu quên thêm bước, máy chủ báo tên cột thiếu và không mở. Luôn thử nâng cấp trên bản sao.
- `vovinam.fdb` và thư mục `logs` nằm cạnh chương trình đang chạy. Bản Debug thông thường đặt chúng trong `bin/Debug/net8.0`. Ảnh do người dùng tải lên nằm trong `wwwroot/uploads` của ứng dụng đang chạy.
- Khóa JWT và tài khoản quản trị nằm trong `appsettings.Local.json` cạnh `appsettings.json`. Tệp này không vào git và không đi kèm bản phát hành. Lần chạy đầu, máy chủ tự sinh khóa JWT, và sinh mật khẩu quản trị nếu chưa cấu hình ở nơi nào. Để đổi mật khẩu, sửa `AdminAuth` trong tệp này rồi khởi động lại. Các biến môi trường `AdminAuth__Username`, `AdminAuth__Password` và `Jwt__Key` vẫn được ưu tiên hơn. Không ghi mật khẩu vào `appsettings.json`.
- Token của thư ký mất hiệu lực ngay khi tài khoản bị xóa, đổi mật khẩu hoặc đổi sân. Token quản trị mất hiệu lực khi đổi `AdminAuth`.
- Giám định chỉ cần chọn tên. Máy đầu tiên chọn được cấp mã riêng để gửi phiếu, máy khác không dùng được tên đó cho đến khi Bàn thư ký bấm Reset lựa chọn. Mã băm lưu trong `judge-devices.json` cạnh cơ sở dữ liệu. Nếu mất tệp này, giám định chọn lại tên.
- Một số API đọc vẫn mở cho trang trọng tài và màn hình công khai. Chỉ vận hành trên mạng dành cho giải.
- Script `scripts/publish.cjs` cần hai dự án cùng cấp và đã chạy `npm ci` ở frontend. Bản dựng tạm nằm trong `bin/.vovinam-publish-work`. Khi cài vào `bin/publish`, script giữ DB, log và ảnh đã tải lên. Lần đầu script chép cấu hình từ dự án. Khi phát hành lại, các tệp appsettings đã có trong bin/publish được giữ nguyên. Nếu bạn chủ động sửa cấu hình dự án, hãy đối chiếu và cập nhật các giá trị tương ứng ở máy chủ.
- Nếu có thông báo phục hồi thất bại, giữ thư mục tạm và đối chiếu `previous` với `bin/publish` trước khi build lại. Khi đã chắc `bin/publish` chạy đúng, xóa `bin/.vovinam-publish-work` thì mới build lại được. Nếu bản trước đã cài xong mà chỉ chưa dọn được thư mục tạm, lần build sau tự dọn.

## Vận hành sân

- Lệnh điều hành SignalR dành cho Admin và BanThuKy và các API REST thay đổi dữ liệu của sân đều kiểm tra sân của tài khoản đã phân công. Tài khoản thư ký chưa gán sân không đăng nhập được. Admin thao tác được mọi sân và phải tự chọn sân. Phiếu của giám định phải kèm mã thiết bị đã nhận tên.
- Sau khi khởi động lại, sân nạp tối đa 300 dòng nhật ký từ cơ sở dữ liệu. Trận mở mới bằng SwitchCourtMatch có thêm mốc `logFromUtc` trong trạng thái trực tiếp để tách các lần đấu lại. Với bản lưu cũ thiếu mốc này, nhật ký được tra theo mã trận. Phiếu bấm chưa đạt đồng thuận trước lúc mất kết nối máy chủ không được chuyển sang phiên chấm mới.
- Đủ 3 phiếu cùng màu trong cửa sổ đồng thuận thì ghi điểm ngay, theo mức có nhiều phiếu hơn. Khi cửa sổ (tính từ phiếu đầu) chưa hết, phiếu của giám định còn lại vẫn được cộng vào đòn đó: mức nào nhiều phiếu hơn thì điểm sửa theo mức đó, bằng phiếu thì giữ nguyên. Tạm dừng hoặc hết giờ thì không nhận thêm phiếu nào, điểm giữ theo số phiếu đã có. Riêng đòn làm trận tự kết thúc (cách biệt 10 điểm, điểm vàng) vẫn nhận phiếu còn lại đến hết cửa sổ. Nếu điểm sửa làm mất cách biệt 10 điểm, trận mở lại ở trạng thái tạm dừng. Quy tắc nằm ở `LiveCourtStateStore.Scoring`.
- Tạm dừng trận đối kháng có hiệu lực ngay cả khi cơ sở dữ liệu không ghi được. Lệnh được ghi vào `pending-presses` như phiếu giám định rồi tự lưu sau. Các lệnh khác, kể cả Tiếp tục, phải chờ lưu xong.
- Khi trận tự kết thúc, Bàn thư ký đếm ngược đến khi hết hạn nhận phiếu bổ sung mới cho chốt. Yêu cầu chốt trận trên sân phải gửi `matchRunId` và `expectedUpdatedAt` từ `capNhatLuc` của trạng thái đang hiển thị. Máy chủ kiểm tra lại người thắng, lý do và trạng thái trong khóa sân. Nếu nhận HTTP 409, đối chiếu bảng điểm mới nhất trước khi chốt lại. Cập nhật giao diện cùng phiên bản máy chủ và tải lại các tab thư ký khi triển khai.
- Nhắc nhở và cảnh cáo do `ChangeReminder` tính. Bấm trừ khi đang có 0 nhắc nhở thì hoàn tác cảnh cáo gần nhất của hiệp đó và cộng lại 2 điểm. Nhắc nhở, cảnh cáo và y tế đều ghi vào nhật ký cùng lúc với trạng thái trận.
- Một VĐV không mở được ở hai sân cùng lúc, tính cả đối kháng, quyền cá nhân và đồng đội. Quy tắc nằm ở `AthleteAvailability`.
- Máy chủ giữ đồng hồ. `CombatClock` và `QuyenClock` tính thời gian lúc bắt đầu, tạm dừng và kết thúc, bỏ qua mốc giờ trình duyệt gửi lên. `CourtClockService` tự kết thúc hiệp và xử lý hết 60 giây y tế, kể cả khi trang thư ký đã đóng. Trang thư ký reo chuông theo sự kiện `RoundTimeUp`.
- Máy chủ khởi động lại thì trận hoặc lượt quyền đang chạy chuyển sang tạm dừng, thư ký bấm Tiếp tục. Thời gian máy chủ ngừng không bị trừ vào giờ thi đấu hay giờ y tế. Mốc hoạt động cuối ghi mỗi giây vào `clock-alive.txt` cạnh cơ sở dữ liệu.
- Khi bốc thăm, máy chủ đối chiếu toàn bộ VĐV hoặc đội với danh sách đăng ký. Nếu danh sách đã đổi, tải lại trang và kiểm tra trước khi thử lại. Được bốc thăm lại đối kháng trước khi thi. Số trận giữ nguyên sau khi tải lại cùng sơ đồ và danh sách nội dung.
- Nội dung đã bốc thăm thì khóa thông tin và danh sách đăng ký, kể cả chuyển đoàn của thành viên đội. Muốn đổi đội hình phải Reset bốc thăm trước. Nội dung đang hoặc đã thi không thể xóa, bốc thăm lại hay reset. Lượt quyền đã mở trên sân được bảo vệ ngay từ lúc chờ bắt đầu. Quy tắc nằm ở `EventProgress`.
- Trước khi giảm số sân, phải kết thúc hoặc trả các lượt đang mở ở những sân sắp bỏ. Kiểm tra lại phân công thư ký và giám định sau khi giảm sân.
- Số hiệp từ 1 đến 5, thời gian hiệp và nghỉ từ 10 đến 600 giây. Quy tắc nằm ở `CourtSettingsRules`.
- Chống trùng khóa điểm, phiếu, kết quả và dấu hoàn thành của lượt quyền bằng chỉ mục duy nhất. `ScoreIndexes` tạo khi khởi động. Nếu dữ liệu cũ đã có dòng trùng, máy chủ ghi cảnh báo vào `logs` và vẫn chạy.
- Khóa điểm quyền chỉ tính 5 giám định đang ngồi vị trí 1-5 của sân. Phiếu của người đã được thay bị bỏ khi khóa.
- Nhật ký vận hành chuyển tệp theo ngày khi ghi. Lệnh `--backup` chạy riêng trên máy chủ Windows đã dừng: mở PowerShell tại thư mục chứa EXE và chạy `.\vovinam-backend.exe --backup`. Kết quả nằm trong thư mục `backups`.
- Trang Thiết lập giải có nút tải toàn bộ dữ liệu giải kèm ảnh thành một tệp JSON, dùng được khi máy chủ đang chạy. Tệp chỉ nhập lại được vào phần mềm đang trống. Tài khoản thư ký và cấu hình đăng nhập không nằm trong tệp. Xử lý nằm ở `TournamentArchive`.
- Tệp JSON xuất và nhập giới hạn 8 GiB, mỗi ảnh tối đa 5 MiB. Khi xuất cần đủ chỗ trên ổ tạm cho tệp JSON và trên máy tải về cho bản lưu. Khi nhập cần chỗ cho ảnh giải mã trên ổ tạm và cho ảnh khôi phục trong `wwwroot/uploads`. Các bảng dữ liệu giải vẫn được đọc vào bộ nhớ. Máy chủ báo lỗi khi xuất thiếu ảnh cục bộ. Tệp mới có `soAnh` để kiểm tra khi nhập, tệp cũ thiếu trường này vẫn đọc được.
- Trước khi xóa giải, kiểm tra bản sao lưu trên một bản cài trống. Nếu giải vượt giới hạn JSON, dùng `--backup` sau khi dừng máy chủ. Xóa toàn bộ dữ liệu đưa thông số sân về 2 hiệp, 60 giây mỗi hiệp và 30 giây nghỉ. Tài khoản thư ký vẫn được giữ. Nhập lại tệp JSON sẽ khôi phục thông số sân của giải trong tệp.
