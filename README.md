# Phần mềm quản lý giải Vovinam: Backend

Máy chủ của phần mềm tổ chức và chấm điểm giải Vovinam. Máy chủ lưu dữ liệu giải, tính điểm, giữ đồng hồ thi đấu và cập nhật tức thời cho mọi màn hình. Giao diện nằm ở kho [Vovinam-FE](https://github.com/taidt21/Vovinam-FE).

## Tổng quan

Phần mềm chạy trên một máy Windows đặt tại nơi thi đấu, không cần Internet. Các máy khác kết nối cùng mạng LAN và chỉ cần trình duyệt. Nếu máy chủ có thêm Internet, ví dụ từ điện thoại phát 4G, phần mềm tự đưa kết quả lên web Vector Sport sau mỗi trận để các đoàn theo dõi.

```mermaid
flowchart LR
    BTC["Ban tổ chức"] --> S
    BTK["Bàn thư ký từng sân"] --> S
    GD["Điện thoại giám định"] --> S
    S["Máy chủ, cổng 2004"] --> TV["Màn hình công khai"]
    S --> DB[("Firebird<br/>vovinam.fdb")]
    S -. "khi có Internet" .-> W["Trang kết quả trên web"]
```

Quy trình một giải:

1. **Thiết lập:** nhập thông tin giải, số sân, luật thi, nội dung thi và tài khoản Bàn thư ký.
2. **Đăng ký:** nhập đoàn, vận động viên và cán bộ đoàn bằng tay hoặc từ Excel. Cổng đăng ký WordPress là hệ thống riêng, xuất ra một tệp Excel có đủ nội dung thi, đoàn, vận động viên và cán bộ đoàn. Nhập tệp này khi máy chủ còn Internet để tải được ảnh.
3. **Bốc thăm:** tạo sơ đồ đối kháng và thứ tự thi quyền.
4. **Thi đấu:** Bàn thư ký điều hành sân, giám định chấm bằng điện thoại, khán giả xem trên màn hình công khai.
5. **Kết quả:** xếp hạng, tổng sắp huy chương, xuất Word và PDF, tự đưa lên web nếu đã kết nối.

### Hai thể thức thi

| | Đối kháng | Quyền |
|---|---|---|
| Hình thức | Hai VĐV đấu loại trực tiếp theo sơ đồ | Cá nhân hoặc đồng đội, thi lần lượt |
| Chấm điểm | 5 giám định bấm +1 hoặc +2, đủ 3 phiếu cùng màu thì tính điểm | 5 giám định cho điểm, bỏ cao nhất và thấp nhất, cộng 3 điểm còn lại |
| Máy chủ xử lý | Hiệp đấu, nhắc nhở, cảnh cáo, y tế, hiệp phụ, người đi tiếp | Thời gian thi, khóa điểm, xếp hạng, trường hợp hòa |

### Người dùng

| Vai trò | Quyền |
|---|---|
| Ban tổ chức (`Admin`) | Toàn bộ chức năng, điều hành được mọi sân |
| Bàn thư ký (`BanThuKy`) | Điều hành đúng sân được gán, xem dữ liệu và kết quả |
| Giám định | Chọn tên trên điện thoại rồi chấm, không cần tài khoản |
| Khán giả | Xem màn hình công khai |

## Công nghệ

| Thành phần | Công nghệ | Dùng để |
|---|---|---|
| Nền tảng | .NET 8, ASP.NET Core Web API | Cung cấp API và phục vụ luôn giao diện web |
| Thời gian thực | SignalR | Đồng bộ điểm, đồng hồ và trạng thái sân |
| Cơ sở dữ liệu | Firebird Embedded 5.0 | Lưu trong một tệp, không phải cài dịch vụ riêng |
| Truy cập dữ liệu | Entity Framework Core | Đọc và ghi cơ sở dữ liệu |
| Đăng nhập | JWT | Phân quyền theo vai trò và theo sân |
| Excel | ClosedXML | Đọc tệp đăng ký |
| Tài liệu API | Swagger (Swashbuckle) | Xem và thử API khi phát triển |
| Đóng gói | Node.js, `dotnet publish` | Tạo bản Windows x64 không cần cài .NET |

## Chạy khi phát triển

Cần Windows x64, .NET SDK 8 và Node.js 22.12 trở lên. Lần đầu cần Internet để tải các gói.

```shell
node scripts/firebird-kit.cjs
dotnet run --project vovinam-backend.csproj --launch-profile http -- --LaunchBrowser=false
```

- Lệnh đầu tải và giải nén Firebird, chỉ cần chạy một lần.
- Máy chủ chạy tại `http://localhost:2004`, tài liệu API tại `http://localhost:2004/swagger`.
- Lần chạy đầu, máy chủ tạo tài khoản `admin` và mật khẩu trong `appsettings.Local.json` ở thư mục dự án. Git bỏ qua tệp này.
- Để chạy giao diện, làm theo README của kho Vovinam-FE.

Kiểm thử tích hợp cho API, Firebird và SignalR nằm ở frontend, chạy bằng `npm run test:integration`.

## Đóng gói và cài đặt

Đặt hai thư mục `vovinam-backend` và `vovinam-frontend` cạnh nhau, chạy `npm ci` trong frontend, tắt phần mềm nếu đang mở rồi chạy:

```shell
build-publish.bat
```

Kết quả nằm trong `bin/publish`. Chạy `vovinam-backend.exe` để mở phần mềm. Khi đóng gói lại, dữ liệu, ảnh và cấu hình đang có được giữ nguyên.

Tương tự khi phát triển, bản cài đặt tự sinh mật khẩu quản trị ở lần chạy đầu và ghi vào `appsettings.Local.json` cạnh tệp EXE. Tệp này chứa thông tin bí mật, không gửi kèm khi chia sẻ phần mềm.

Các máy trong mạng LAN mở `http://<IP máy chủ>:2004`:

| Đường dẫn | Dành cho |
|---|---|
| `/dashboard` | Ban tổ chức và Bàn thư ký |
| `/trong-tai` | Giám định |
| `/man-hinh-cong-khai` | Màn hình khán giả |

Một số API đọc không yêu cầu đăng nhập, vì vậy chỉ dùng phần mềm trên mạng riêng của giải.

## Cấu trúc mã nguồn

| Thư mục | Nội dung |
|---|---|
| `Features` | API và nghiệp vụ, chia theo chức năng: tài khoản, giải, đăng ký, đối kháng, quyền, trọng tài, kết quả, kết quả trên web, màn hình |
| `Realtime` | Kênh SignalR `/hubs/match`, trạng thái sân, đồng hồ và bấm điểm |
| `Infrastructure` | Khởi động, đăng nhập, cơ sở dữ liệu, sao lưu, nhật ký |
| `Data`, `Models` | DbContext và các bảng dữ liệu |
| `scripts` | Chuẩn bị Firebird và đóng gói |

Quy tắc chấm điểm, đưa kết quả lên web, sao lưu, phục hồi, nâng cấp cơ sở dữ liệu và xử lý sự cố đóng gói: xem [Ghi chú kỹ thuật và vận hành](docs/ky-thuat-va-van-hanh.md).
