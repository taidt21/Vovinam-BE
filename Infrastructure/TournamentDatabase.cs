using System.Runtime.InteropServices;
using FirebirdSql.Data.FirebirdClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using VovinamApi.Data;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

internal sealed class TournamentDatabase(bool firebird)
{
    internal bool Firebird { get; } = firebird;
    private static readonly string Root = AppContext.BaseDirectory;
    internal static readonly string SQLiteFile = Path.Combine(Root, "vovinam.db");
    internal static readonly string DatabaseFile = Path.Combine(Root, "vovinam.fdb");
    internal static readonly string Marker = Path.Combine(Root, "firebird.active");
    internal static readonly string Home = Path.GetFullPath(Environment.GetEnvironmentVariable("VOVINAM_FB_HOME")
        ?? Path.Combine(Root, "firebird"));
    private static readonly string Client = Path.Combine(Home, OperatingSystem.IsWindows()
        ? "fbclient.dll" : "lib/libfbclient.so.2");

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
            throw new InvalidOperationException($"Thiếu Firebird Embedded 5.0 x64 tại {Home}.");
        // fbclient trên Linux dùng LC_CTYPE của tiến trình khi chuyển đổi đường dẫn UTF-8.
        if (OperatingSystem.IsLinux()) SetLocale(0, "");
        Environment.SetEnvironmentVariable("FIREBIRD", Home);
        if (OperatingSystem.IsWindows() && !SetDllDirectory(Home))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static TournamentDatabase Select()
    {
        if (File.Exists(Marker))
        {
            if (!File.Exists(DatabaseFile))
                throw new FileNotFoundException("Mất vovinam.fdb. Dừng để tránh mở nhầm giải SQLite cũ.");
            LoadKit();
            return new(true);
        }
        if (File.Exists(DatabaseFile))
            throw new InvalidDataException("Đã có vovinam.fdb nhưng thiếu firebird.active. Kiểm tra bản phục hồi.");
        if (!File.Exists(SQLiteFile) && (File.Exists(SQLiteFile + "-wal") || File.Exists(SQLiteFile + "-shm")))
            throw new InvalidDataException("Còn tệp phụ của SQLite nhưng thiếu vovinam.db. Kiểm tra dữ liệu trước khi chạy.");
        if (File.Exists(SQLiteFile) || !File.Exists(Path.Combine(Root, "firebird.enabled")))
            return new(false);
        Create(false);
        return new(true);
    }

    private static string Connection(string file, bool pooling) => new FbConnectionStringBuilder
    {
        ServerType = FbServerType.Embedded, ClientLibrary = Client, Database = file,
        UserID = "SYSDBA", Charset = "UTF8", Pooling = pooling
    }.ToString();

    internal void Configure(DbContextOptionsBuilder options)
    {
        if (Firebird) options.UseFirebird(Connection(DatabaseFile, true));
        else options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = SQLiteFile }.ToString());
    }

    internal static ApplicationDbContext Offline(string file) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseFirebird(Connection(file, false)).Options);

    internal static void Validate(ApplicationDbContext db)
    {
        db.Database.OpenConnection();
        try
        {
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT VERSION_NO FROM VOVINAM_SCHEMA";
            if (cmd.ExecuteScalar() is not int version || version != 1)
                throw new InvalidDataException("Phiên bản dữ liệu Firebird chưa được hỗ trợ.");
        }
        finally { db.Database.CloseConnection(); }
    }

    internal static int ConvertToFirebird()
    {
        try
        {
            if (!File.Exists(SQLiteFile))
                throw new FileNotFoundException("Thiếu vovinam.db cạnh chương trình. Hãy kiểm tra đúng thư mục giải.");
            Create(true);
            Console.WriteLine("Đã kích hoạt Firebird Embedded 5.0. Khởi động lại ứng dụng.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Không chuyển được dữ liệu. {ex.GetBaseException().Message}");
            return 1;
        }
    }

    private static void Create(bool import)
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
                if (import) TournamentImport.Copy(SQLiteFile, target);
                target.Database.ExecuteSqlRaw("INSERT INTO VOVINAM_SCHEMA VALUES (1)");
                tx.Commit();
            }
            using (var check = Offline(tmp)) Validate(check);
            File.WriteAllText(flag, "Firebird Embedded 5.0 / schema 1");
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
