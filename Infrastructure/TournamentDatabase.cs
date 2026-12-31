using System.Data.Common;
using System.Runtime.InteropServices;
using FirebirdSql.Data.FirebirdClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using VovinamApi.Data;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

internal static class TournamentDatabase
{
    private static readonly string Root = AppContext.BaseDirectory;
    internal static readonly string DatabaseFile = Path.Combine(Root, "vovinam.fdb");
    internal static readonly string Marker = Path.Combine(Root, "firebird.active");
    internal static readonly string Home = Path.GetFullPath(Environment.GetEnvironmentVariable("VOVINAM_FB_HOME")
        ?? DefaultHome());
    private static readonly string Client = Path.Combine(Home, OperatingSystem.IsWindows()
        ? "fbclient.dll" : "lib/libfbclient.so.2");

    // Bản phát hành có sẵn thư mục firebird. Khi chạy từ mã nguồn, dùng bộ do scripts/firebird-kit.cjs giải nén vào bin/firebird.
    private static string DefaultHome()
    {
        var packaged = Path.Combine(Root, "firebird");
        var development = Path.Combine(Root, "..", "..", "firebird");
        return !Directory.Exists(packaged) && Directory.Exists(development) ? development : packaged;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    internal static FileStream AcquireOwner()
    {
        Directory.CreateDirectory(PressJournal.Folder);
        try
        {
            return File.Open(Path.Combine(PressJournal.Folder, "writer.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) { throw new IOException("Hãy dừng máy chủ trước khi mở dữ liệu bằng tiến trình khác.", ex); }
    }

    internal static void CheckPending()
    {
        if (Directory.EnumerateFiles(PressJournal.Folder, "*.press").Any())
            throw new InvalidOperationException("Còn phiếu chưa lưu. Hãy chạy lại máy chủ hiện tại để đồng bộ.");
    }

    [DllImport("libc", EntryPoint = "setlocale")]
    private static extern IntPtr SetLocale(int category, string locale);

    private static void LoadKit()
    {
        if (!File.Exists(Client) || !Environment.Is64BitProcess)
            throw new InvalidOperationException($"Thiếu Firebird Embedded 5.0 x64 tại {Home}. Khi chạy từ mã nguồn, chạy node scripts/firebird-kit.cjs trước.");
        // fbclient trên Linux dùng LC_CTYPE của tiến trình khi chuyển đổi đường dẫn UTF-8.
        if (OperatingSystem.IsLinux()) SetLocale(0, "");
        Environment.SetEnvironmentVariable("FIREBIRD", Home);
        if (OperatingSystem.IsWindows() && !SetDllDirectory(Home))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    // Mở dữ liệu đang có. Máy mới chưa có dữ liệu thì tạo giải trống.
    internal static void Prepare()
    {
        if (!File.Exists(Marker) && !File.Exists(DatabaseFile)) Create();
        else Open();
    }

    internal static void Open()
    {
        if (!File.Exists(DatabaseFile))
            throw new FileNotFoundException("Không tìm thấy vovinam.fdb cạnh chương trình. Hãy kiểm tra đúng thư mục giải.");
        if (!File.Exists(Marker))
            throw new InvalidDataException("Đã có vovinam.fdb nhưng thiếu firebird.active. Kiểm tra bản phục hồi.");
        LoadKit();
    }

    private static string Connection(string file, bool pooling) => new FbConnectionStringBuilder
    {
        ServerType = FbServerType.Embedded, ClientLibrary = Client, Database = file,
        UserID = "SYSDBA", Charset = "UTF8", Pooling = pooling
    }.ToString();

    internal static void Configure(DbContextOptionsBuilder options) =>
        options.UseFirebird(Connection(DatabaseFile, true));

    internal static ApplicationDbContext Offline(string file) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseFirebird(Connection(file, false)).Options);

    // Mỗi phần tử nâng dữ liệu Firebird đang có lên một phiên bản. Chỉ thêm vào cuối, không sửa phần tử cũ.
    // Cột mới chưa đọc ghi được trong cùng phần tử vừa tạo nó, cần điền dữ liệu thì tách thành phần tử kế tiếp.
    // Phần tử viết bằng C# cũng chỉ dùng câu SQL, vì mô hình EF có thể đã có thêm cột của các phiên bản sau.
    // Số nguyên là phiên bản dữ liệu lúc bắt đầu nâng cấp.
    private static readonly Action<DbConnection, DbTransaction, int>[] Upgrades =
    [
        Sql("ALTER TABLE \"Events\" ADD \"KieuHangCan\" INTEGER DEFAULT 0 NOT NULL",
            "ALTER TABLE \"Events\" ADD \"CanTu\" INTEGER",
            "ALTER TABLE \"Events\" ADD \"SoNguoiToiThieu\" INTEGER",
            "ALTER TABLE \"Events\" ADD \"SoNguoiToiDa\" INTEGER"),
        SplitEventNames,
        RestoreEventNames,
    ];
    private static int CurrentSchema => 1 + Upgrades.Length;

    private static Action<DbConnection, DbTransaction, int> Sql(params string[] statements) => (connection, tx, _) =>
    {
        foreach (var statement in statements) Execute(connection, tx, statement);
    };

    private static void Execute(DbConnection connection, DbTransaction tx, string sql, params (string, object?)[] values)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(parameter);
        }
        cmd.ExecuteNonQuery();
    }

    // Bản 3 cắt tên quyền còn tên bài rồi ghép lại lúc hiển thị. Ghi lại đúng tên mọi người đang thấy.
    private static void RestoreEventNames(DbConnection connection, DbTransaction tx, int from)
    {
        // Dữ liệu cũ hơn chưa từng bị cắt tên.
        if (from < 3) return;
        var events = new List<CompetitionEvent>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT \"Id\", \"Ten\", \"GioiTinh\", \"HinhThucThi\" FROM \"Events\" WHERE \"Loai\" = {(int)LoaiNoiDung.Quyen}";
            using var row = cmd.ExecuteReader();
            while (row.Read())
                events.Add(new CompetitionEvent
                {
                    Id = row.GetGuid(0), Ten = row.GetString(1), Loai = LoaiNoiDung.Quyen,
                    GioiTinh = (GioiTinhNoiDung)row.GetInt32(2), HinhThucThi = (HinhThucThi)row.GetInt32(3)
                });
        }
        foreach (var e in events)
            Execute(connection, tx, "UPDATE \"Events\" SET \"Ten\" = @ten WHERE \"Id\" = @id", ("@ten", EventNames.Composed(e)), ("@id", e.Id));
    }

    // Tên đối kháng cũ gộp cả giới tính và hạng cân. Tách thành cột riêng.
    private static void SplitEventNames(DbConnection connection, DbTransaction tx, int from)
    {
        var events = new List<CompetitionEvent>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT \"Id\", \"Ten\", \"Loai\", \"HangCan\" FROM \"Events\"";
            using var row = cmd.ExecuteReader();
            while (row.Read())
                events.Add(new CompetitionEvent
                {
                    Id = row.GetGuid(0), Ten = row.GetString(1), Loai = (LoaiNoiDung)row.GetInt32(2),
                    HangCan = row.IsDBNull(3) ? null : row.GetInt32(3)
                });
        }
        foreach (var e in events)
        {
            EventNames.SplitOld(e);
            Execute(connection, tx, """
                UPDATE "Events" SET "Ten" = @ten, "KieuHangCan" = @kieu, "HangCan" = @can, "CanTu" = @tu WHERE "Id" = @id
                """, ("@ten", e.Ten), ("@kieu", (int)e.KieuHangCan), ("@can", e.HangCan), ("@tu", e.CanTu), ("@id", e.Id));
        }
    }

    internal static int Validate(ApplicationDbContext db)
    {
        db.Database.OpenConnection();
        try
        {
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT VERSION_NO FROM VOVINAM_SCHEMA";
            if (cmd.ExecuteScalar() is not int version || version < 1)
                throw new InvalidDataException("Không đọc được phiên bản dữ liệu Firebird.");
            if (version > CurrentSchema)
                throw new InvalidDataException("Dữ liệu do phiên bản phần mềm mới hơn tạo ra. Hãy dùng lại bản mới đó.");
            return version;
        }
        finally { db.Database.CloseConnection(); }
    }

    // Chạy trước khi nhận kết nối. Bước nào lỗi thì hoàn tác bước đó và máy chủ không khởi động.
    internal static void Upgrade(ApplicationDbContext db, ILogger logger)
    {
        var version = Validate(db);
        if (version < CurrentSchema)
        {
            // Engine nhúng giữ tệp cho đến khi mọi kết nối đã đóng.
            FbConnection.ClearAllPools();
            var folder = Directory.CreateDirectory(Path.Combine(Root, "backups")).FullName;
            var copy = Path.Combine(folder, $"truoc-nang-cap-v{version}-{DateTime.Now:yyyyMMdd-HHmmss}.fdb");
            File.Copy(DatabaseFile, copy);
            logger.LogInformation("Nâng cấp dữ liệu từ phiên bản {From} lên {To}. Bản sao trước nâng cấp: {Copy}",
                version, CurrentSchema, copy);
        }
        db.Database.OpenConnection();
        try
        {
            var connection = db.Database.GetDbConnection();
            var from = version;
            for (; version < CurrentSchema; version++)
            {
                using var tx = connection.BeginTransaction();
                Upgrades[version - 1](connection, tx, from);
                Execute(connection, tx, $"UPDATE VOVINAM_SCHEMA SET VERSION_NO = {version + 1}");
                tx.Commit();
            }
        }
        finally { db.Database.CloseConnection(); }
        CheckColumns(db);
    }

    // Sửa mô hình mà quên thêm bước nâng cấp thì báo ngay lúc mở, không đợi lỗi giữa buổi thi.
    private static void CheckColumns(ApplicationDbContext db)
    {
        var existing = db.Database.SqlQueryRaw<string>("""
            SELECT TRIM(RDB$RELATION_NAME) || '.' || TRIM(RDB$FIELD_NAME) AS "Value" FROM RDB$RELATION_FIELDS
            """).ToList().ToHashSet();
        var missing = db.Model.GetEntityTypes().SelectMany(entity => entity.GetProperties()
            .Select(p => $"{entity.GetTableName()}.{p.GetColumnName()}")).Where(c => !existing.Contains(c)).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"Dữ liệu Firebird thiếu cột {string.Join(", ", missing)}. Cần thêm bước nâng cấp.");
    }

    private static void Create()
    {
        CheckPending();
        if (File.Exists(DatabaseFile) || File.Exists(Marker))
            throw new IOException("Đã có dữ liệu Firebird. Không ghi đè.");
        LoadKit();
        var tmp = Path.Combine(Root, $"new-{Guid.NewGuid():N}.fdb");
        var flag = tmp + ".ready";
        try
        {
            FbConnection.CreateDatabase(Connection(tmp, false), 16384, true, false);
            using (var target = Offline(tmp))
            {
                target.Database.GetService<IRelationalDatabaseCreator>().CreateTables();
                // EF Firebird 11 chuyển HasFilter thành COMPUTED BY, cần tạo partial index bằng DDL của FB5.
                target.Database.ExecuteSqlRaw("""
                    CREATE UNIQUE INDEX "UX_Judge_Court_Position" ON "TrongTais" ("CourtId","ThuTuGiamDinh")
                    WHERE "ThuTuGiamDinh" IS NOT NULL
                    """);
                target.Database.ExecuteSqlRaw("CREATE TABLE VOVINAM_SCHEMA (VERSION_NO INTEGER NOT NULL)");
                using var tx = target.Database.BeginTransaction();
                target.Database.ExecuteSql($"INSERT INTO VOVINAM_SCHEMA VALUES ({CurrentSchema})");
                tx.Commit();
            }
            using (var check = Offline(tmp)) Validate(check);
            File.WriteAllText(flag, $"Firebird Embedded 5.0 / schema {CurrentSchema}");
            File.Move(tmp, DatabaseFile);
            File.Move(flag, Marker);
        }
        finally
        {
            File.Delete(tmp);
            File.Delete(flag);
        }
    }
}
