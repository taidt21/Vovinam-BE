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
| `Features/WebResults` | Tự đưa kết quả lên web WordPress và chọn mạng có Internet |
| `Features/Display` | Giờ máy chủ, điều khiển Chrome hoặc Edge trên màn hình phụ Windows |
| `Realtime/Hubs` | Các phương thức của `MatchHub` tại `/hubs/match` |
| `Realtime/State` | Trạng thái sân, đồng hồ, bấm điểm, nhật ký và tóm tắt |
| `Infrastructure` | Đăng ký dịch vụ, JWT, CORS, khởi động, nhật ký, trình duyệt và dịch vụ ảnh |
| `Data`, `Models` | DbContext và thực thể lưu trữ |

`Program.cs` đặt thứ tự middleware và khởi động dịch vụ. `MatchesController` được chia thành các tệp partial. Phần `.Draw.cs` dùng `BracketValidator.cs` trước khi thay sơ đồ. Phần `.Results.cs` gọi `MatchResultService` để chốt trận và sửa người đi tiếp. `MatchResultRules` kiểm tra yêu cầu sửa và quan hệ với vòng sau. `QuyenScoreService` xử lý phiếu và khóa điểm. `QuyenScoreRules` kiểm tra đúng lượt và thời gian chấm. Hai service dùng `CommandResult` để trả lỗi nghiệp vụ, lớp HTTP ánh xạ sang mã phản hồi qua `CommandResponse`. `LiveCourtStateStore` vẫn là một singleton. Các tệp partial của nó dùng chung trạng thái và cơ chế đồng bộ.

## Nội dung thi và tệp Excel từ web

- Bảng `Events` lưu riêng tên bài, hình thức thi, giới tính, nhóm tuổi, hạng cân và số người một đội. Tên quyền giữ đúng như ban tổ chức ghi. Đối kháng thì `EventNames` ghép tên đầy đủ (`tenDayDu`) và tên ngắn (`tenNgan`) từ giới tính, hạng cân. `EventRules` kiểm tra nội dung hợp lệ. Cách ghép tên phải giống `tournament-events.php` trong theme WordPress, vì tệp Excel nhận ra nội dung theo tên này.
- Trang quản trị web xuất một tệp có bốn sheet: `Nội dung`, `Đơn vị`, `VĐV` và `Trưởng đoàn - HLV`. Máy chủ tìm sheet và cột theo tên. Muốn đổi tên cột thì sửa cả `tournament-export.php` trong theme và `ExcelRegistrationImportService`. Chỉ có một chỗ nhập là trang Đoàn & vận động viên, nên không phải tạo nội dung thi trước. Thiếu sheet nào thì phần đó giữ nguyên.
- Dữ liệu đã có được nhận ra như sau: nội dung theo nhóm tuổi, loại, tên bài, hình thức thi, giới tính và hạng cân (tên ghi dài ngắn khác nhau vẫn là một), đơn vị theo tên, VĐV theo đơn vị, họ tên và năm sinh, cán bộ theo đơn vị, họ tên và vai trò.
- Số người mỗi đội là một số cố định. Form chỉ có một ô, hai cột tối thiểu và tối đa trong tệp Excel phải ghi cùng một số.
- Mỗi VĐV chỉ được đăng ký một nội dung đối kháng. Web, form VĐV và nhập Excel đều chặn. Dữ liệu cũ còn hai hạng cân thì máy chủ không cho bốc thăm cho tới khi bỏ bớt.
- Lần nhập nào cũng chạy thử trước. Xem trước dừng ở bước đó. Khi nhập thật, máy chủ tải ảnh xong mới khóa ghi và lưu tất cả trong một giao dịch. Dòng lỗi bị bỏ qua, các dòng khác vẫn lưu.
- Không chọn "Sửa cả dữ liệu đã có theo file" thì chỉ thêm mục mới và ảnh còn thiếu. Ô trống luôn có nghĩa là giữ nguyên, muốn bỏ thời gian hoặc số người thì ghi 0. Nội dung đã bốc thăm không đổi được danh sách. Mục có trong phần mềm mà thiếu trong tệp chỉ được liệt kê, không bị xóa.
- Tên tệp ảnh tải về bắt đầu bằng mã của địa chỉ gốc, nên lần nhập sau chỉ tải ảnh mới hoặc ảnh đã đổi. Mất mạng thì vẫn nhập được, máy chủ báo các ảnh còn thiếu. Có mạng thì nhập lại chính tệp đó để lấy nốt.
- Sheet "Đơn vị" có hai dòng trùng tên thì không nhập gì cả. Web đã chặn trùng tên khi đăng ký, và thêm mã vào tên các đơn vị trùng sẵn khi xuất tệp.

## Kết quả trên web

Phần mềm tự gửi kết quả lên trang Kết quả trực tiếp trên web Vector Sport sau mỗi trận và mỗi lượt quyền. Người vận hành không phải làm gì trong lúc thi.

### Kết nối một lần trước giải

1. Trong trang quản trị web, mở **Đăng ký giải đấu → Kết quả trực tiếp**, bấm **Tạo trang kết quả và mã kết nối** rồi bấm **Chép mã**.
2. Trong phần mềm, mở **Thiết lập giải → Dữ liệu → Kết quả trên web**, dán mã rồi bấm **Bật tự gửi**.
3. Bấm **Mở trang kết quả** để lấy địa chỉ gửi cho các đoàn.

Mã được lưu lại. Giải sau chỉ cần bấm bật. Web đổi tên miền hoặc đổi mã thì chép lại mã mới.

Hosting phải cho phần mềm bên ngoài gửi yêu cầu POST vào web. Một số gói miễn phí chặn việc này, khi đó phần mềm báo có phản hồi nhưng không phải từ chức năng nhận kết quả. Hãy thử nút **Bật tự gửi** trước khi chọn hosting chính thức.

### Internet cho máy chủ

- Nếu mạng của giải có sẵn Internet, hoặc dùng bộ phát Wi-Fi có lắp SIM 4G, thì không cần làm gì thêm.
- Nếu mạng của giải không có Internet, dùng iPhone phát 4G. Nối máy chủ với bộ phát Wi-Fi của giải **bằng dây mạng**, trên iPhone mở **Cài đặt → Di động → Điểm truy cập cá nhân** và bật **Cho phép người khác kết nối**, rồi cắm iPhone vào máy chủ bằng cáp USB và chọn **Tin cậy**. Máy chủ phải cài sẵn ứng dụng Thiết bị Apple hoặc iTunes. Cách khác là cho máy chủ bắt Wi-Fi của iPhone.
- Không nên để máy chủ dùng Wi-Fi cho mạng của giải khi cắm điện thoại. Theo mặc định Windows giữ mọi mạng dây nhưng có thể tự ngắt một mạng Wi-Fi khi đã có mạng khác nối được Internet ([tài liệu của Microsoft](https://learn.microsoft.com/en-us/windows-hardware/drivers/mobilebroadband/understanding-and-configuring-windows-connection-manager)). Khi đó các sân mất kết nối. Nếu buộc phải dùng Wi-Fi, cắm điện thoại trước, sau đó tự tay chọn lại Wi-Fi của giải, vì Windows giữ mạng do người dùng chọn trong phiên làm việc.
- Mỗi lần gửi khoảng 0,2 MB với giải 40 đoàn, 750 VĐV. Một giải 1.000 trận và lượt quyền dùng khoảng 200 MB.

### Cách hoạt động

- `ResultChangeListener` nghe các thông báo SignalR có ảnh hưởng đến kết quả và gọi `WebResultsPublisher`. Sau 2 giây, `WebResultsSnapshot` dựng lại **toàn bộ** kết quả từ một giao dịch snapshot, chỉ gửi khi nội dung khác lần gửi trước. Vì vậy lỡ vài lần gửi hoặc sửa kết quả cũ thì lần gửi sau web vẫn đúng.
- Chưa gửi được thì thử lại sau mỗi 15 giây. Việc chấm điểm không chờ mạng. Quá 2 phút chưa gửi được thì menu của BTC hiện "Chưa gửi lên web".
- `WebResultsClient` thử lần lượt từng card mạng đến khi đúng trang web trả lời. `NetworkRoute` tự hỏi địa chỉ web qua đúng card đó, vì bộ phát Wi-Fi không có Internet thường trả lời thay mọi địa chỉ.
- Gói gửi đi là `{duLieu, chuKy}`. `duLieu` là chuỗi JSON gồm `nguon`, `moiBat`, `soHieu`, `ketQua`. `chuKy` là HMAC-SHA256 của chuỗi đó, khóa nằm sau dấu `#` trong mã kết nối.
- Web chỉ nhận gói có `soHieu` lớn hơn gói đang giữ và từ máy được bật sau cùng. Máy bị thay thế nhận mã lỗi `vs_may_khac` rồi tự tắt. Chép cả thư mục phần mềm sang máy dự phòng thì máy đó không tự gửi, khi cần dùng thật mới bấm bật.
- Mã giải (`Tournament.Id`) đổi khi xóa dữ liệu hoặc nhập giải khác. Lúc đó phần mềm ngừng gửi để không đè lên kết quả đang hiện trên web, BTC bấm bật lại cho giải mới.
- Trang web ai cũng xem được, nên gói gửi chỉ có tên giải, đoàn, nội dung thi, họ tên và kết quả. Không gửi năm sinh, ảnh, điểm của từng giám định và lý do dừng thi.
- Mã kết nối lưu trong `web-results.json` cạnh cơ sở dữ liệu, không nằm trong tệp dữ liệu giải và bản `--backup`. Mất tệp này thì dán lại mã.
- Phía web nằm trong theme WordPress `vietvodao`: `tournament-results.php` nhận và lưu tệp `uploads/ket-qua/truc-tiep.json`, `live-results.js` hiển thị. Đổi tên trường trong `WebResultsSnapshot` thì phải sửa cả hai tệp đó.

### Khi máy chủ không có Internet

Bấm **Tải tệp kết quả**, chuyển tệp sang điện thoại có 4G rồi đưa lên ở trang **Kết quả trực tiếp** trong quản trị web. Tệp có chữ ký như gói tự gửi. Có mạng trở lại thì phần mềm tự gửi tiếp.

## Dữ liệu và triển khai

- Phiên bản cấu trúc dữ liệu nằm trong bảng `VOVINAM_SCHEMA`, không dùng migration EF. Khi đổi cấu trúc lưu trữ, thêm một bước vào cuối `TournamentDatabase.Upgrades`, và nếu có bảng mới thì thêm vào `TournamentArchive`. Khi khởi động, máy chủ chép dữ liệu Firebird vào `backups` rồi chạy các bước còn thiếu. Nếu quên thêm bước, máy chủ báo tên cột thiếu và không mở. Luôn thử nâng cấp trên bản sao.
- `vovinam.fdb` và thư mục `logs` nằm cạnh chương trình đang chạy. Bản Debug thông thường đặt chúng trong `bin/Debug/net8.0`. Ảnh do người dùng tải lên nằm trong `wwwroot/uploads` của ứng dụng đang chạy.
- Khóa JWT và tài khoản quản trị nằm trong `appsettings.Local.json` cạnh `appsettings.json`. Tệp này không vào git và không đi kèm bản phát hành. Lần chạy đầu, máy chủ tự sinh khóa JWT, và sinh mật khẩu quản trị nếu chưa cấu hình ở nơi nào. Để đổi mật khẩu, sửa `AdminAuth` trong tệp này rồi khởi động lại. Các biến môi trường `AdminAuth__Username`, `AdminAuth__Password` và `Jwt__Key` vẫn được ưu tiên hơn. Không ghi mật khẩu vào `appsettings.json`.
- Token của thư ký mất hiệu lực ngay khi tài khoản bị xóa, đổi mật khẩu hoặc đổi sân. Token quản trị mất hiệu lực khi đổi `AdminAuth`.
- Mật khẩu thư ký tối thiểu 8 ký tự. Sai 5 lần liên tiếp trên một máy thì máy đó phải chờ 30 giây, các lần sau chờ gấp đôi, tối đa 10 phút. Máy khác vẫn đăng nhập được. Khởi động lại máy chủ thì bỏ thời gian chờ.
- `TrustedLocalHosts` chỉ có trong `appsettings.Development.json`. Bản phát hành không tải ảnh từ địa chỉ trong mạng nội bộ.
- Giám định chỉ cần chọn tên. Máy đầu tiên chọn được cấp mã riêng để gửi phiếu, máy khác không dùng được tên đó cho đến khi Bàn thư ký bấm Reset lựa chọn. Mã băm lưu trong `judge-devices.json` cạnh cơ sở dữ liệu. Nếu mất tệp này, giám định chọn lại tên.
- Một số API đọc vẫn mở cho trang trọng tài và màn hình công khai. Chỉ vận hành trên mạng dành cho giải.
- Script `scripts/publish.cjs` cần hai dự án cùng cấp và đã chạy `npm ci` ở frontend. Bản dựng tạm nằm trong `bin/.vovinam-publish-work`. Khi cài vào `bin/publish`, script giữ DB, log và ảnh đã tải lên. Lần đầu script chép cấu hình từ dự án. Khi phát hành lại, các tệp appsettings đã có trong bin/publish được giữ nguyên. Nếu bạn chủ động sửa cấu hình dự án, hãy đối chiếu và cập nhật các giá trị tương ứng ở máy chủ.
- Nếu có thông báo phục hồi thất bại, giữ thư mục tạm và đối chiếu `previous` với `bin/publish` trước khi build lại. Khi đã chắc `bin/publish` chạy đúng, xóa `bin/.vovinam-publish-work` thì mới build lại được. Nếu bản trước đã cài xong mà chỉ chưa dọn được thư mục tạm, lần build sau tự dọn.

## Vận hành sân

- Lệnh điều hành SignalR dành cho Admin và BanThuKy và các API REST thay đổi dữ liệu của sân đều kiểm tra sân của tài khoản đã phân công. Tài khoản thư ký chưa gán sân không đăng nhập được. Admin thao tác được mọi sân và phải tự chọn sân. Phiếu của giám định phải kèm mã thiết bị đã nhận tên.
- Sau khi khởi động lại, sân nạp tối đa 300 dòng nhật ký từ cơ sở dữ liệu. Trận mở mới bằng SwitchCourtMatch có thêm mốc `logFromUtc` trong trạng thái trực tiếp để tách các lần đấu lại. Với bản lưu cũ thiếu mốc này, nhật ký được tra theo mã trận. Phiếu bấm chưa đạt đồng thuận trước lúc mất kết nối máy chủ không được chuyển sang phiên chấm mới.
- Đủ 3 phiếu cùng màu trong cửa sổ đồng thuận thì ghi điểm ngay, theo mức có nhiều phiếu hơn. Khi cửa sổ (tính từ phiếu đầu) chưa hết, phiếu của giám định còn lại vẫn được cộng vào đòn đó: mức nào nhiều phiếu hơn thì điểm sửa theo mức đó, bằng phiếu thì giữ nguyên. Tạm dừng hoặc hết giờ thì không nhận thêm phiếu nào, điểm giữ theo số phiếu đã có. Riêng đòn làm trận tự kết thúc (cách biệt 10 điểm, điểm vàng) vẫn nhận phiếu còn lại đến hết cửa sổ. Nếu điểm sửa làm mất cách biệt 10 điểm, trận mở lại ở trạng thái tạm dừng. Quy tắc nằm ở `LiveCourtStateStore.Scoring`.
- Tạm dừng trận đối kháng có hiệu lực ngay cả khi cơ sở dữ liệu không ghi được. Lệnh được ghi vào `pending-presses` như phiếu giám định rồi tự lưu sau. Các lệnh khác, kể cả Tiếp tục, phải chờ lưu xong.
- Phiếu trong `pending-presses` bị hỏng hoặc không còn khớp trận nào được chuyển vào `pending-presses/hong` và ghi vào `logs`, máy chủ vẫn chạy. Bàn thư ký của sân đó hiện cảnh báo. Đối chiếu điểm với giám định, xóa tệp trong `hong` khi đã xử lý xong. Cảnh báo mất khi khởi động lại máy chủ.
- Mở khóa điểm của lượt quyền đã xác nhận xong thì lượt đó trở lại chưa hoàn thành, phải khóa điểm và bấm Xong lần nữa. Chỉ làm được khi lượt còn trên sân.
- Khi trận tự kết thúc, Bàn thư ký đếm ngược đến khi hết hạn nhận phiếu bổ sung mới cho chốt. Yêu cầu chốt trận trên sân phải gửi `matchRunId` và `expectedUpdatedAt` từ `capNhatLuc` của trạng thái đang hiển thị. Máy chủ kiểm tra lại người thắng, lý do và trạng thái trong khóa sân. Nếu nhận HTTP 409, đối chiếu bảng điểm mới nhất trước khi chốt lại. Cập nhật giao diện cùng phiên bản máy chủ và tải lại các tab thư ký khi triển khai.
- Trận cả hai VĐV cùng bị loại hoặc bỏ cuộc lưu `NguoiThangId` là null và lý do `hai_ben_bi_loai`. Suất vào vòng sau để trống. VĐV ở nhánh bên kia thắng luôn trận sau, trận đó tự xong với lý do `khong_co_doi_thu` và không sửa trực tiếp được, phải sửa trận trước. Hai người cùng bị loại xếp hạng như người thua của trận đó: chung kết là hai bạc và không có vàng, bán kết là hai đồng. Quy tắc nằm ở `BracketAdvance` và `StandingsCalculator`.
- Nhắc nhở và cảnh cáo do `ChangeReminder` tính. Bấm trừ khi đang có 0 nhắc nhở thì hoàn tác cảnh cáo gần nhất của hiệp đó và cộng lại 2 điểm. Nhắc nhở, cảnh cáo và y tế đều ghi vào nhật ký cùng lúc với trạng thái trận.
- Một VĐV không mở được ở hai sân cùng lúc, tính cả đối kháng, quyền cá nhân và đồng đội. Quy tắc nằm ở `AthleteAvailability`.
- Máy chủ giữ đồng hồ. `CombatClock` và `QuyenClock` tính thời gian lúc bắt đầu, tạm dừng và kết thúc, bỏ qua mốc giờ trình duyệt gửi lên. `CourtClockService` tự kết thúc hiệp và xử lý hết 60 giây y tế, kể cả khi trang thư ký đã đóng. Trang thư ký reo chuông theo sự kiện `RoundTimeUp`.
- Máy chủ khởi động lại thì trận hoặc lượt quyền đang chạy chuyển sang tạm dừng, thư ký bấm Tiếp tục. Thời gian máy chủ ngừng không bị trừ vào giờ thi đấu hay giờ y tế. Mốc hoạt động cuối ghi mỗi giây vào `clock-alive.txt` cạnh cơ sở dữ liệu.
- Khi bốc thăm, máy chủ đối chiếu toàn bộ VĐV hoặc đội với danh sách đăng ký. Nếu danh sách đã đổi, tải lại trang và kiểm tra trước khi thử lại. Được bốc thăm lại đối kháng trước khi thi. Số trận giữ nguyên sau khi tải lại cùng sơ đồ và danh sách nội dung. Nội dung đồng đội có đội thiếu hoặc thừa người so với số người đã đặt thì chưa bốc thăm được.
- Nội dung đã bốc thăm thì khóa thông tin và danh sách đăng ký, kể cả chuyển đoàn của thành viên đội. Muốn đổi đội hình phải Reset bốc thăm trước. Nội dung đang hoặc đã thi không thể xóa, bốc thăm lại hay reset. Lượt quyền đã mở trên sân được bảo vệ ngay từ lúc chờ bắt đầu. Quy tắc nằm ở `EventProgress`.
- Trước khi giảm số sân, phải kết thúc hoặc trả các lượt đang mở ở những sân sắp bỏ. Kiểm tra lại phân công thư ký và giám định sau khi giảm sân.
- Số hiệp từ 1 đến 5, thời gian hiệp và nghỉ từ 10 đến 600 giây. Quy tắc nằm ở `CourtSettingsRules`.
- Chống trùng khóa điểm, phiếu, kết quả và dấu hoàn thành của lượt quyền bằng chỉ mục duy nhất. `ScoreIndexes` tạo khi khởi động. Nếu dữ liệu cũ đã có dòng trùng, máy chủ ghi cảnh báo vào `logs` và vẫn chạy.
- Khóa điểm quyền chỉ tính 5 giám định đang ngồi vị trí 1-5 của sân. Phiếu của người đã được thay bị bỏ khi khóa.
- Quyền xếp hạng theo tổng điểm, rồi theo điểm cao nhất. Các lượt vẫn bằng nhau ở chỗ quyết định huy chương thì nội dung chờ BTC phân hạng tại **Kết quả → Quyền**. Chọn nhầm thì bấm **Sửa thứ hạng**, bảng tổng kết đang chiếu sẽ tự gỡ. Quyết định chỉ có hiệu lực với đúng các phiếu lúc chọn: chấm lại hoặc thi lại thì phải phân hạng lại. Quy tắc nằm ở `StandingsCalculator`.
- Nhật ký vận hành chuyển tệp theo ngày khi ghi. Lệnh `--backup` chạy riêng trên máy chủ Windows đã dừng: mở PowerShell tại thư mục chứa EXE và chạy `.\vovinam-backend.exe --backup`. Kết quả nằm trong thư mục `backups`.
- Trang Thiết lập giải có nút tải toàn bộ dữ liệu giải kèm ảnh thành một tệp JSON, dùng được khi máy chủ đang chạy. Tệp chỉ nhập lại được vào phần mềm đang trống. Tài khoản thư ký và cấu hình đăng nhập không nằm trong tệp. Xử lý nằm ở `TournamentArchive`.
- Tệp JSON xuất và nhập giới hạn 8 GiB, mỗi ảnh tối đa 5 MiB. Khi xuất cần đủ chỗ trên ổ tạm cho tệp JSON và trên máy tải về cho bản lưu. Khi nhập cần chỗ cho ảnh giải mã trên ổ tạm và cho ảnh khôi phục trong `wwwroot/uploads`. Các bảng dữ liệu giải vẫn được đọc vào bộ nhớ. Máy chủ báo lỗi khi xuất thiếu ảnh cục bộ. Tệp mới có `soAnh` để kiểm tra khi nhập, tệp cũ thiếu trường này vẫn đọc được.
- Trước khi xóa giải, kiểm tra bản sao lưu trên một bản cài trống. Nếu giải vượt giới hạn JSON, dùng `--backup` sau khi dừng máy chủ. Xóa toàn bộ dữ liệu đưa thông số sân về 2 hiệp, 60 giây mỗi hiệp và 30 giây nghỉ. Tài khoản thư ký vẫn được giữ. Nhập lại tệp JSON sẽ khôi phục thông số sân của giải trong tệp.
