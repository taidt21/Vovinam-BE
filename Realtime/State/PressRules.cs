using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Dữ liệu xác thực phiếu đối kháng của một giải. Không giữ DbContext hoặc entity EF.
internal sealed class PressRules
{
    internal sealed record Assignment(string Court, int Position, string Name, long Version);

    internal sealed record Snapshot(ImmutableDictionary<Guid, Assignment> Judges, TimeSpan Duration,
        ImmutableList<TrongTaiDto> Roster)
    {
        internal Assignment? Find(Guid id, string court) =>
            Judges.TryGetValue(id, out var judge) && judge.Court == court ? judge : null;
    }

    private static readonly Snapshot Empty = new(ImmutableDictionary<Guid, Assignment>.Empty,
        TimeSpan.FromSeconds(1.5), ImmutableList<TrongTaiDto>.Empty);
    private readonly SemaphoreSlim _edits = new(1, 1);
    private volatile Snapshot _current = Empty;
    private long _version;
    internal Snapshot Current => _current;

    private static IQueryable<double?> Seconds(ApplicationDbContext db) =>
        db.Tournaments.OrderBy(t => t.Id).Select(t => (double?)t.CuaSoDongThuanGiay);

    internal static TrongTaiDto ToDto(TrongTai t) => new()
    {
        Id = t.Id,
        HoTen = t.HoTen,
        CourtId = t.CourtId,
        ThuTuGiamDinh = t.ThuTuGiamDinh,
        DonVi = t.DonVi,
        AnhDaiDien = t.AnhDaiDien,
        DaChonThietBi = t.DaChonThietBi,
    };

    // Chỉ gọi trước khi nhận kết nối hoặc khi đã chặn toàn bộ yêu cầu để đặt lại giải.
    internal void Initialize(ApplicationDbContext db)
    {
        var rows = db.TrongTais.AsNoTracking().AsEnumerable().Select(ToDto).ToImmutableList();
        var judges = rows.Where(j => j.CourtId != null && j.ThuTuGiamDinh != null)
            .ToImmutableDictionary(j => j.Id,
                j => new Assignment(j.CourtId!, j.ThuTuGiamDinh!.Value, j.HoTen, ++_version));
        _current = new(judges, TimeSpan.FromSeconds(Seconds(db).FirstOrDefault() ?? 1.5), rows);
    }

    internal void Clear() => _current = Empty;

    private Snapshot UpdateJudge(Snapshot current, Guid id, TrongTai? entity)
    {
        var roster = current.Roster;
        var index = roster.FindIndex(j => j.Id == id);
        if (entity == null)
            return current with
            {
                Roster = index < 0 ? roster : roster.RemoveAt(index),
                Judges = current.Judges.Remove(id)
            };

        var row = ToDto(entity);
        roster = index < 0 ? roster.Add(row) : roster.SetItem(index, row);
        if (row.CourtId is not string court || row.ThuTuGiamDinh is not int position)
            return current with { Roster = roster, Judges = current.Judges.Remove(id) };

        var old = current.Find(id, court);
        var version = old != null && old.Position == position ? old.Version : ++_version;
        var judge = new Assignment(court, position, row.HoTen, version);
        return current with { Roster = roster, Judges = current.Judges.SetItem(id, judge) };
    }

    // Chỉ tuần tự hóa các lần sửa cấu hình. Luồng bấm đèn luôn đọc trực tiếp từ RAM.
    // Đọc lại các cột cần thiết trong giao dịch để tránh dùng entity cũ khi sửa đồng thời.
    internal async Task<int> SaveAsync(ApplicationDbContext db, Guid? judgeId = null,
        Func<Task<int>>? execute = null)
    {
        await _edits.WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var changed = execute == null ? await db.SaveChangesAsync() : await execute();
            var next = _current;
            if (judgeId is Guid id)
            {
                var entity = await db.TrongTais.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id);
                next = UpdateJudge(next, id, entity);
            }
            else
            {
                var seconds = await Seconds(db).FirstOrDefaultAsync() ?? 1.5;
                next = next with { Duration = TimeSpan.FromSeconds(seconds) };
            }
            await tx.CommitAsync();
            _current = next;
            return changed;
        }
        finally { _edits.Release(); }
    }
}
