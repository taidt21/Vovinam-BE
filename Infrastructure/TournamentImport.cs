using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;

namespace VovinamApi.Infrastructure;

// Chỉ chuyển một lần khi đã dừng máy chủ. Không chạy migration trên bản gốc.
internal static class TournamentImport
{
    internal static void Copy(string path, ApplicationDbContext target)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var read = connection.BeginTransaction(deferred: true);
        using var source = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        source.Database.UseTransaction(read);
        if (!source.Database.GetMigrations().ToHashSet().SetEquals(source.Database.GetAppliedMigrations()))
            throw new InvalidDataException("Cần cập nhật cơ sở dữ liệu bằng bản SQLite trước khi chuyển.");
        using var check = connection.CreateCommand();
        check.Transaction = read;
        check.CommandText = "PRAGMA integrity_check";
        if (check.ExecuteScalar() as string != "ok")
            throw new InvalidDataException("Dữ liệu SQLite lỗi. Hãy kiểm tra bản sao lưu.");

        var copied = new HashSet<Type>();
        void CopyTable<T, TKey>(Func<T, TKey> key) where T : class where TKey : notnull
        {
            var entity = source.Model.FindEntityType(typeof(T))!;
            var name = entity.GetTableName();
            var pk = entity.FindPrimaryKey()!.Properties.Single().Name;
            var columns = entity.GetProperties().Select(p => p.PropertyInfo!).ToArray();
            var total = 0;
            // Giới hạn RAM khi chuyển nhật ký dài. Đối chiếu từng cột bằng khóa gốc.
            foreach (var batch in source.Set<T>().AsNoTracking().AsEnumerable().Chunk(200))
            {
                var keys = batch.Select(key).ToArray();
                if (keys.Any(k => k is Guid id && id == Guid.Empty))
                    throw new InvalidDataException($"Mã trống trong bảng {name}. Hãy kiểm tra dữ liệu nguồn.");
                target.AddRange(batch);
                target.SaveChanges();
                target.ChangeTracker.Clear();
                var rows = target.Set<T>().AsNoTracking().Where(x => keys.Contains(EF.Property<TKey>(x, pk)))
                    .ToDictionary(key);
                foreach (var old in batch)
                {
                    if (!rows.TryGetValue(key(old), out var row))
                        throw new InvalidDataException($"Thiếu dòng {name} / {key(old)}.");
                    foreach (var column in columns)
                    {
                        var from = column.GetValue(old);
                        var to = column.GetValue(row);
                        if (!Equals(from, to) || (from is DateTimeOffset time && !time.EqualsExact((DateTimeOffset)to!)))
                            throw new InvalidDataException($"Sai dữ liệu {name}.{column.Name} / {key(old)}.");
                    }
                }
                total += batch.Length;
            }
            if (target.Set<T>().Count() != total) throw new InvalidDataException($"Sai số dòng {name}.");
            copied.Add(typeof(T));
            Console.WriteLine($"Đã đối chiếu {name} ({total} dòng)");
        }

        CopyTable<Tournament, Guid>(x => x.Id);
        CopyTable<BanThuKyAccount, Guid>(x => x.Id);
        CopyTable<CourtSettings, string>(x => x.CourtId);
        CopyTable<TrongTai, Guid>(x => x.Id);
        CopyTable<TheVdvLogo, Guid>(x => x.Id);
        CopyTable<Team, Guid>(x => x.Id);
        CopyTable<CanBoDoan, Guid>(x => x.Id);
        CopyTable<Athlete, Guid>(x => x.Id);
        CopyTable<CompetitionEvent, Guid>(x => x.Id);
        CopyTable<Registration, Guid>(x => x.Id);
        CopyTable<Match, Guid>(x => x.Id);
        CopyTable<MatchLiveSnapshot, Guid>(x => x.Id);
        CopyTable<MatchLogEntryRecord, Guid>(x => x.Id);
        CopyTable<PerformanceOrder, Guid>(x => x.Id);
        CopyTable<QuyenLiveSnapshot, string>(x => x.CourtId);
        CopyTable<QuyenScoreLock, Guid>(x => x.Id);
        CopyTable<QuyenJudgeScore, Guid>(x => x.Id);
        CopyTable<QuyenLuotHoanThanh, Guid>(x => x.Id);
        CopyTable<QuyenResult, Guid>(x => x.Id);
        if (!copied.SetEquals(source.Model.GetEntityTypes().Select(e => e.ClrType)))
            throw new InvalidDataException("Có bảng chưa được chuyển.");
    }
}
