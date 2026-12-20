using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace VovinamApi.Infrastructure;

// Lệnh cục bộ, chạy riêng khi đã dừng máy chủ để ảnh và dữ liệu cùng thời điểm.
// Không xuất appsettings, khóa JWT hoặc log. Không tạo DB nếu người dùng chạy sai thư mục.
internal static class TournamentBackup
{
    internal static int Run()
    {
        var root = AppContext.BaseDirectory;
        var dir = Path.Combine(root, "backups");
        var name = $"Vovinam-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var snapshot = Path.Combine(dir, name + ".db");
        var archive = Path.Combine(dir, name + ".zip");
        var pending = archive + ".tmp";
        try
        {
            Directory.CreateDirectory(dir);
            var journal = VovinamApi.Services.PressJournal.Folder;
            if (Directory.Exists(journal) && Directory.EnumerateFiles(journal, "*.press").Any())
                throw new InvalidOperationException("Còn phiếu chưa đồng bộ. Chạy lại máy chủ để khôi phục trước khi sao lưu.");
            using (var source = Open(Path.Combine(root, "vovinam.db"), SqliteOpenMode.ReadOnly))
            using (var copy = Open(snapshot, SqliteOpenMode.ReadWriteCreate))
            {
                source.BackupDatabase(copy);
                using var check = copy.CreateCommand();
                check.CommandText = "PRAGMA integrity_check";
                if (check.ExecuteScalar() as string != "ok")
                    throw new InvalidDataException("Bản sao SQLite không đạt kiểm tra toàn vẹn.");
            }

            using (var zip = ZipFile.Open(pending, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snapshot, "vovinam.db");
                var uploads = Path.Combine("wwwroot", "uploads");
                // Bản phát hành lưu ảnh cạnh EXE. dotnet run dùng thư mục dự án.
                var webRoot = File.Exists(Path.Combine(root, "wwwroot", "index.html"))
                    ? root : Directory.GetCurrentDirectory();
                var photos = Path.Combine(webRoot, uploads);
                if (Directory.Exists(photos))
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = false,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    };
                    foreach (var file in Directory.EnumerateFiles(photos, "*", options))
                        zip.CreateEntryFromFile(file, Path.GetRelativePath(webRoot, file).Replace('\\', '/'));
                }
            }
            File.Move(pending, archive);
            Console.WriteLine($"Đã sao lưu vào {archive}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Không thể sao lưu. {ex.Message}");
            return 1;
        }
        finally
        {
            foreach (var file in new[] { snapshot, snapshot + "-shm", snapshot + "-wal", pending })
            {
                try { File.Delete(file); }
                catch (Exception ex) { Console.Error.WriteLine($"Không dọn được {file}. {ex.Message}"); }
            }
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }
}
