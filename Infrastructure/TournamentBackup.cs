using System.IO.Compression;
using System.Diagnostics;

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
        var snapshot = Path.Combine(dir, name + ".fdb");
        var archive = Path.Combine(dir, name + ".zip");
        var pending = archive + ".tmp";
        try
        {
            Directory.CreateDirectory(dir);
            TournamentDatabase.CheckPending();
            TournamentDatabase.Open();
            BackupFirebird(snapshot);

            using (var zip = ZipFile.Open(pending, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snapshot, "vovinam.fdb");
                zip.CreateEntryFromFile(TournamentDatabase.Marker, "firebird.active");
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
            foreach (var file in new[] { snapshot, pending })
            {
                try { File.Delete(file); }
                catch (Exception ex) { Console.Error.WriteLine($"Không dọn được {file}. {ex.Message}"); }
            }
        }
    }

    private static void BackupFirebird(string snapshot)
    {
        var gbak = Path.Combine(TournamentDatabase.Home, OperatingSystem.IsWindows() ? "gbak.exe" : "bin/gbak");
        void RunTool(params string[] args)
        {
            var info = new ProcessStartInfo(gbak) { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("-user");
            info.ArgumentList.Add("SYSDBA");
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException("Không thể chạy gbak.");
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException($"gbak báo lỗi {process.ExitCode}.");
        }

        var backup = snapshot + ".fbk";
        try
        {
            // Dùng gbak để tạo và phục hồi thử. Chỉ đóng gói bản đã mở được.
            RunTool("-b", "-g", TournamentDatabase.DatabaseFile, backup);
            RunTool("-c", backup, snapshot);
            using var restored = TournamentDatabase.Offline(snapshot);
            TournamentDatabase.Validate(restored);
        }
        finally { File.Delete(backup); }
    }
}
