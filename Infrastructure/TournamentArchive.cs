using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;
using VovinamApi.Hubs;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

// Xuất cả giải thành một tệp JSON và nhập lại vào phần mềm đang trống để xem lại.
// Tài khoản thư ký, cấu hình và khóa đăng nhập không nằm trong tệp.
internal static class TournamentArchive
{
    internal const string Format = "vovinam-giai";
    // Tăng khi tệp mới không còn đọc được bằng cách cũ. Chỉ thêm cột thì không cần tăng.
    // 2: tên nội dung chỉ còn tên bài, hạng cân dưới, trên và số người mỗi đội nằm ở cột riêng.
    // 3: tên quyền giữ đúng như ban tổ chức ghi, không cắt còn tên bài nữa.
    internal const int Version = 3;

    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".avif", ".svg" };

    private static string? ImageField(string table) => table switch
    {
        "vdv" or "canBoDoan" or "trongTai" => "anhDaiDien",
        "doan" => "logoUrl",
        "logo" => "duongDan",
        _ => null
    };

    private static void CheckImage(string? path, HashSet<string> saved)
    {
        if (path?.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) == true && !saved.Contains(path))
            throw new InvalidDataException($"Thiếu ảnh {path}. Hãy kiểm tra lại bản sao lưu và ảnh của giải.");
    }

    private abstract class Table(string name, bool clearFirst)
    {
        internal string Name { get; } = name;
        // Có thể đã có dòng mặc định dù phần mềm đang trống.
        internal bool ClearFirst { get; } = clearFirst;
        internal abstract Type Entity { get; }
        internal abstract Task<List<object>> ReadAsync(ApplicationDbContext db, CancellationToken token);
        internal abstract Task<bool> AnyAsync(ApplicationDbContext db);
        internal abstract Task ClearAsync(ApplicationDbContext db);
        internal abstract object New();
    }

    private sealed class Table<T>(string name, bool clearFirst = false) : Table(name, clearFirst) where T : class, new()
    {
        internal override Type Entity => typeof(T);
        internal override async Task<List<object>> ReadAsync(ApplicationDbContext db, CancellationToken token) =>
            [.. await db.Set<T>().AsNoTracking().ToListAsync(token)];
        internal override Task<bool> AnyAsync(ApplicationDbContext db) => db.Set<T>().AnyAsync();
        internal override Task ClearAsync(ApplicationDbContext db) => db.Set<T>().ExecuteDeleteAsync();
        internal override object New() => new T();
    }

    // Bảng cha đứng trước bảng con theo khóa ngoại.
    private static readonly Table[] Tables =
    [
        new Table<Tournament>("giai", true), new Table<CourtSettings>("caiDatSan", true),
        new Table<TrongTai>("trongTai"), new Table<TheVdvLogo>("logo"),
        new Table<Team>("doan"), new Table<CanBoDoan>("canBoDoan"), new Table<Athlete>("vdv"),
        new Table<CompetitionEvent>("noiDung"), new Table<Registration>("dangKy"),
        new Table<Match>("tran"), new Table<MatchLiveSnapshot>("trangThaiTran"),
        new Table<MatchLogEntryRecord>("nhatKyTran"), new Table<PerformanceOrder>("thuTuQuyen"),
        new Table<QuyenLiveSnapshot>("trangThaiQuyen"), new Table<QuyenScoreLock>("khoaDiemQuyen"),
        new Table<QuyenJudgeScore>("phieuQuyen"), new Table<QuyenLuotHoanThanh>("luotQuyenXong"),
        new Table<QuyenResult>("ketQuaQuyen"),
    ];

    private static IEnumerable<(string Name, System.Reflection.PropertyInfo Info)> Columns(
        ApplicationDbContext db, Table table) =>
        db.Model.FindEntityType(table.Entity)!.GetProperties()
            .Select(p => (JsonNamingPolicy.CamelCase.ConvertName(p.Name), p.PropertyInfo!));

    // Quên thêm bảng mới vào danh sách thì tệp xuất sẽ thiếu dữ liệu. Báo lỗi thay vì xuất thiếu.
    private static void CheckTables(ApplicationDbContext db)
    {
        var known = Tables.Select(t => t.Entity).Append(typeof(BanThuKyAccount)).ToHashSet();
        if (!known.SetEquals(db.Model.GetEntityTypes().Select(e => e.ClrType)))
            throw new InvalidOperationException("Có bảng chưa được đưa vào tệp dữ liệu giải.");
    }

    internal static async Task<bool> IsEmptyAsync(ApplicationDbContext db)
    {
        // GET /tournament luôn tạo sẵn một giải chưa đặt tên.
        if (await db.Tournaments.AnyAsync(t => t.Ten != "")) return false;
        foreach (var table in Tables.Where(t => !t.ClearFirst))
            if (await table.AnyAsync(db)) return false;
        return true;
    }

    // Đọc mọi bảng ở cùng một thời điểm. Giao dịch snapshot không chặn các sân đang ghi.
    internal static async Task<List<(string Name, JsonArray Rows)>> ReadAsync(ApplicationDbContext db, CancellationToken token)
    {
        CheckTables(db);
        await db.Database.OpenConnectionAsync(token);
        var connection = db.Database.GetDbConnection();
        await using var read = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Snapshot, token);
        await using var tx = await db.Database.UseTransactionAsync(read, token);
        var result = new List<(string, JsonArray)>();
        foreach (var table in Tables)
        {
            var columns = Columns(db, table).ToArray();
            var rows = new JsonArray();
            foreach (var row in await table.ReadAsync(db, token))
            {
                var item = new JsonObject();
                foreach (var (name, info) in columns)
                    item[name] = JsonSerializer.SerializeToNode(info.GetValue(row), info.PropertyType);
                rows.Add(item);
            }
            result.Add((table.Name, rows));
        }
        await read.CommitAsync(token);
        return result;
    }

    internal static async Task WriteAsync(List<(string Name, JsonArray Rows)> data, DateTimeOffset at,
        string webRoot, Stream output, CancellationToken token)
    {
        await using var json = new Utf8JsonWriter(output,
            new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        json.WriteStartObject();
        json.WriteString("dinhDang", Format);
        json.WriteNumber("phienBan", Version);
        json.WriteString("xuatLuc", at);
        json.WriteStartObject("duLieu");
        foreach (var (name, rows) in data)
        {
            json.WritePropertyName(name);
            rows.WriteTo(json);
            await FlushAsync();
        }
        json.WriteEndObject();
        json.WriteStartObject("anh");
        var uploads = Path.Combine(webRoot, "uploads");
        var saved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(uploads))
            foreach (var file in Directory.EnumerateFiles(uploads, "*", SearchOption.AllDirectories)
                         .Where(f => ImageTypes.Contains(Path.GetExtension(f))))
            {
                var name = Path.GetRelativePath(uploads, file).Replace('\\', '/');
                if (new FileInfo(file).Length > TournamentArchiveFile.MaxImageBytes)
                    throw new InvalidDataException($"Ảnh {name} vượt quá 5 MiB.");
                var bytes = await File.ReadAllBytesAsync(file, token);
                if (bytes.Length is 0 or > TournamentArchiveFile.MaxImageBytes)
                    throw new InvalidDataException($"Ảnh {name} trống hoặc vượt quá 5 MiB. Hãy kiểm tra trước khi sao lưu.");
                json.WriteBase64String(name, bytes);
                saved.Add("/uploads/" + name);
                await FlushAsync();
            }
        json.WriteEndObject();
        // Ảnh có thể bị thay hoặc xóa trong lúc đọc dữ liệu. Không trả thành công khi thiếu ảnh.
        foreach (var (name, rows) in data)
        {
            if (ImageField(name) is not string field) continue;
            foreach (var row in rows) CheckImage((string?)row?[field], saved);
        }
        json.WriteNumber("soAnh", saved.Count);
        json.WriteEndObject();
        await FlushAsync();

        async Task FlushAsync()
        {
            await json.FlushAsync(token);
            if (output.Position > TournamentArchiveFile.MaxBytes)
                throw new InvalidDataException("Dữ liệu vượt giới hạn nhập 8 GiB. Hãy dừng máy chủ và dùng --backup trước khi xóa giải.");
        }
    }

    // Chỉ gọi khi đã chặn các yêu cầu khác. Lỗi ở bất kỳ bước nào thì phần mềm vẫn trống như cũ.
    internal static async Task ImportAsync(ApplicationDbContext db, TournamentArchiveFile file, Stream images, string webRoot)
    {
        CheckTables(db);
        if (file.DinhDang != Format)
            throw new InvalidDataException("Đây không phải tệp dữ liệu giải do phần mềm này xuất ra.");
        var version = file.PhienBan;
        if (version < 1)
            throw new InvalidDataException("Tệp thiếu phiên bản.");
        if (version > Version)
            throw new InvalidDataException("Tệp do phiên bản phần mềm mới hơn tạo ra. Hãy cập nhật phần mềm.");
        if (file.XuatLuc is not DateTimeOffset exportedAt || file.DuLieu is not { } data)
            throw new InvalidDataException("Tệp thiếu dữ liệu giải.");

        // Bản cũ chưa có soAnh và có thể đã bỏ sót ảnh. Vẫn cho phục hồi dữ liệu thi đấu từ bản đó.
        if (file.SoAnh.HasValue)
        {
            var saved = (file.Anh ?? []).Keys.Select(name => "/uploads/" + name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rows) in data)
            {
                if (rows == null || ImageField(name) is not string field) continue;
                foreach (var row in rows)
                    if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value)
                        && value.ValueKind == JsonValueKind.String)
                        CheckImage(value.GetString(), saved);
            }
        }

        var written = new List<string>();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            foreach (var table in Tables.Where(t => t.ClearFirst)) await table.ClearAsync(db);
            foreach (var table in Tables)
            {
                if (!data.TryGetValue(table.Name, out var rows) || rows == null)
                    throw new InvalidDataException($"Tệp thiếu phần \"{table.Name}\".");
                var columns = Columns(db, table).ToArray();
                // Ghi từng dòng để giữ thứ tự danh sách như giải gốc. Ghi theo lô thì EF tự sắp lại theo mã.
                foreach (var row in rows)
                {
                    var entity = ReadRow(table, columns, row, exportedAt);
                    if (entity is CompetitionEvent old)
                    {
                        if (version < 2) EventNames.SplitOld(old);
                        else if (version == 2 && old.Loai == LoaiNoiDung.Quyen) old.Ten = EventNames.Composed(old);
                    }
                    db.Add(entity);
                    await db.SaveChangesAsync();
                    db.ChangeTracker.Clear();
                }
            }
            if (file.Anh != null)
                await WriteImagesAsync(file.Anh, images, Path.GetFullPath(Path.Combine(webRoot, "uploads")), written);
            await tx.CommitAsync();
        }
        catch
        {
            db.ChangeTracker.Clear();
            foreach (var path in written)
                try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static object ReadRow(Table table, (string Name, System.Reflection.PropertyInfo Info)[] columns,
        JsonElement row, DateTimeOffset exportedAt)
    {
        var entity = table.New();
        foreach (var (name, info) in columns)
            if (row.TryGetProperty(name, out var value)) // Tệp cũ thiếu cột mới thì giữ giá trị mặc định.
                info.SetValue(entity, value.Deserialize(info.PropertyType));
        // Tệp không chứa mã thiết bị của giám định, nên không ai còn giữ tên.
        if (entity is TrongTai judge) judge.DaChonThietBi = false;
        else if (entity is MatchLiveSnapshot match) match.StateJson = Pause(match.StateJson, exportedAt);
        else if (entity is QuyenLiveSnapshot turn) turn.StateJson = Pause(turn.StateJson, exportedAt);
        return entity;
    }

    // Trận đang chạy lúc xuất tệp được tạm dừng tại đúng thời điểm đó.
    private static string Pause(string text, DateTimeOffset exportedAt)
    {
        if (JsonNode.Parse(text) is not JsonObject state) return text;
        var status = (string?)state["trangThai"];
        if (status is not ("dang_thi" or "y_te")) return text;
        var stoppedAt = exportedAt.ToUnixTimeMilliseconds();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (state["matchId"] != null)
        {
            if (status == "dang_thi") MatchHub.ApplyScoreWin(state);
            CombatClock.Suspend(state, stoppedAt, now);
        }
        else
        {
            state["thoiGianDaTroiGiay"] = QuyenClock.Elapsed(state, stoppedAt);
            state["trangThai"] = "tam_dung";
            state[CombatClock.StoppedByServer] = true;
        }
        // Mốc mới để bước khôi phục sân không trừ thời gian thêm lần nữa.
        state["capNhatLuc"] = now;
        return state.ToJsonString();
    }

    private static async Task WriteImagesAsync(Dictionary<string, TournamentArchiveFile.ImageLocation> images,
        Stream source, string uploads, List<string> written)
    {
        foreach (var (name, image) in images)
        {
            var path = Path.GetFullPath(Path.Combine(uploads, name));
            if (!path.StartsWith(uploads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || name.Contains(':') || !ImageTypes.Contains(Path.GetExtension(path)))
                throw new InvalidDataException("Tệp chứa đường dẫn ảnh không hợp lệ.");
            source.Position = image.Offset;
            var bytes = new byte[image.Length];
            await source.ReadExactlyAsync(bytes);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                if (bytes.SequenceEqual(await File.ReadAllBytesAsync(path))) continue;
                throw new InvalidDataException($"Ảnh {name} trùng tên với một tệp khác trên máy.");
            }
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            written.Add(path);
            await output.WriteAsync(bytes);
        }
    }
}
