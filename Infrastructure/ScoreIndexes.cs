using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;

namespace VovinamApi.Infrastructure;

// Mỗi lượt quyền chỉ có một khóa điểm, một dấu hoàn thành, một kết quả và một phiếu cho mỗi giám định.
// AthleteId hoặc TeamId để trống tùy nội dung, nên mỗi bảng cần hai chỉ mục có điều kiện.
// Chạy sau mỗi lần mở dữ liệu, không đổi cấu trúc bảng: giải cũ trên SQLite và Firebird đều dùng được.
internal static class ScoreIndexes
{
    private static readonly (string Table, string Extra)[] Tables =
    [
        ("QuyenJudgeScores", ",\"GiamKhaoId\""),
        ("QuyenScoreLocks", ""),
        ("QuyenLuotHoanThanhs", ""),
        ("QuyenResults", ""),
    ];

    internal static void Ensure(ApplicationDbContext db, ILogger logger)
    {
        var existing = db.Database.SqlQueryRaw<string>(db.Database.IsSqlite()
            ? "SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'index'"
            : "SELECT TRIM(RDB$INDEX_NAME) AS \"Value\" FROM RDB$INDICES").ToList().ToHashSet();
        foreach (var (table, extra) in Tables)
            foreach (var (owner, empty) in new[] { ("AthleteId", "TeamId"), ("TeamId", "AthleteId") })
            {
                var name = $"UX_{table}_{owner}";
                if (existing.Contains(name)) continue;
                var sql = $"CREATE UNIQUE INDEX \"{name}\" ON \"{table}\" (\"EventId\",\"{owner}\"{extra}) " +
                    $"WHERE \"{empty}\" IS NULL";
                try { db.Database.ExecuteSqlRaw(sql); }
                catch (DbException ex)
                {
                    // Dữ liệu cũ có dòng trùng: không tự xóa điểm và không chặn buổi thi.
                    logger.LogWarning("Chưa bật được chống trùng cho bảng {Table}, có thể đã có dòng trùng. {Error}",
                        table, ex.Message);
                }
            }
    }
}
