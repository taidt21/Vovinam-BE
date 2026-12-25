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
    internal const int Version = 1;

    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".avif", ".svg" };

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

    // Đọc mọi bảng ở cùng một thời điểm. Giao dịch deferred của SQLite không chặn các sân đang ghi.
    internal static async Task<List<(string Name, JsonArray Rows)>> ReadAsync(ApplicationDbContext db, CancellationToken token)
    {
        CheckTables(db);
        await db.Database.OpenConnectionAsync(token);
        var connection = db.Database.GetDbConnection();
        await using var read = connection is Microsoft.Data.Sqlite.SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : await connection.BeginTransactionAsync(System.Data.IsolationLevel.Snapshot, token);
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
        string webRoot, System.IO.Pipelines.PipeWriter output, ILogger logger, CancellationToken token)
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
        if (Directory.Exists(uploads))
            foreach (var file in Directory.EnumerateFiles(uploads, "*", SearchOption.AllDirectories)
                         .Where(f => ImageTypes.Contains(Path.GetExtension(f))))
            {
                byte[] bytes;
                try { bytes = await File.ReadAllBytesAsync(file, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Không đọc được ảnh {File} khi xuất dữ liệu giải.", file);
                    continue;
                }
                json.WriteBase64String(Path.GetRelativePath(uploads, file).Replace('\\', '/'), bytes);
                await FlushAsync();
            }
        json.WriteEndObject();
        json.WriteEndObject();
        await FlushAsync();

        async Task FlushAsync()
        {
            await json.FlushAsync(token);
            await output.FlushAsync(token);
        }
    }

    // Chỉ gọi khi đã chặn các yêu cầu khác. Lỗi ở bất kỳ bước nào thì phần mềm vẫn trống như cũ.
    internal static async Task ImportAsync(ApplicationDbContext db, JsonElement root, string webRoot)
    {
        CheckTables(db);
        if (root.ValueKind != JsonValueKind.Object || Text(root, "dinhDang") != Format)
            throw new InvalidDataException("Đây không phải tệp dữ liệu giải do phần mềm này xuất ra.");
        if (!root.TryGetProperty("phienBan", out var v) || !v.TryGetInt32(out var version) || version < 1)
            throw new InvalidDataException("Tệp thiếu phiên bản.");
        if (version > Version)
            throw new InvalidDataException("Tệp do phiên bản phần mềm mới hơn tạo ra. Hãy cập nhật phần mềm.");
        if (!root.TryGetProperty("xuatLuc", out var time) || time.ValueKind != JsonValueKind.String
            || !time.TryGetDateTimeOffset(out var exportedAt)
            || !root.TryGetProperty("duLieu", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Tệp thiếu dữ liệu giải.");

        var written = new List<string>();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            foreach (var table in Tables.Where(t => t.ClearFirst)) await table.ClearAsync(db);
            foreach (var table in Tables)
            {
                if (!data.TryGetProperty(table.Name, out var rows) || rows.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"Tệp thiếu phần \"{table.Name}\".");
                var columns = Columns(db, table).ToArray();
                // Ghi từng dòng để giữ thứ tự danh sách như giải gốc. Ghi theo lô thì EF tự sắp lại theo mã.
                foreach (var row in rows.EnumerateArray())
                {
                    db.Add(ReadRow(table, columns, row, exportedAt));
                    await db.SaveChangesAsync();
                    db.ChangeTracker.Clear();
                }
            }
            if (root.TryGetProperty("anh", out var images) && images.ValueKind == JsonValueKind.Object)
                await WriteImagesAsync(images, Path.GetFullPath(Path.Combine(webRoot, "uploads")), written);
            await tx.CommitAsync();
        }
        catch
        {
            db.ChangeTracker.Clear();
            foreach (var file in written)
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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

    private static async Task WriteImagesAsync(JsonElement images, string uploads, List<string> written)
    {
        foreach (var image in images.EnumerateObject())
        {
            var path = Path.GetFullPath(Path.Combine(uploads, image.Name));
            if (!path.StartsWith(uploads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || image.Name.Contains(':') || !ImageTypes.Contains(Path.GetExtension(path)))
                throw new InvalidDataException("Tệp chứa đường dẫn ảnh không hợp lệ.");
            if (image.Value.ValueKind != JsonValueKind.String || !image.Value.TryGetBytesFromBase64(out var bytes))
                throw new InvalidDataException($"Ảnh {image.Name} trong tệp bị hỏng.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) written.Add(path);
            await File.WriteAllBytesAsync(path, bytes);
        }
    }
}
