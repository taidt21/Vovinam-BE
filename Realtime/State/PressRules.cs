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
        ImmutableList<TrongTaiDto> Roster, ImmutableDictionary<Guid, string> Devices)
    {
        internal Assignment? Find(Guid id, string court) =>
            Judges.TryGetValue(id, out var judge) && judge.Court == court ? judge : null;

        internal bool OwnsDevice(Guid id, string? token) => !string.IsNullOrEmpty(token)
            && Devices.TryGetValue(id, out var hash) && hash == JudgeDeviceFile.Hash(token);
    }

    private static readonly Snapshot Empty = new(ImmutableDictionary<Guid, Assignment>.Empty,
        TimeSpan.FromSeconds(1.5), ImmutableList<TrongTaiDto>.Empty,
        ImmutableDictionary<Guid, string>.Empty);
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
        var saved = JudgeDeviceFile.Read();
        var rows = db.TrongTais.AsNoTracking().AsEnumerable().Select(ToDto).ToImmutableList();
        var devices = rows.Where(j => j.DaChonThietBi && saved.ContainsKey(j.Id))
            .ToImmutableDictionary(j => j.Id, j => saved[j.Id]);
        // Bản cũ chỉ đánh dấu đã chọn mà không có mã thiết bị. Cho giám định nhận lại tên.
        foreach (var row in rows) row.DaChonThietBi = devices.ContainsKey(row.Id);
        var judges = rows.Where(j => j.CourtId != null && j.ThuTuGiamDinh != null)
            .ToImmutableDictionary(j => j.Id,
                j => new Assignment(j.CourtId!, j.ThuTuGiamDinh!.Value, j.HoTen, ++_version));
        _current = new(judges, TimeSpan.FromSeconds(Seconds(db).FirstOrDefault() ?? 1.5), rows, devices);
    }

    internal void Clear()
    {
        _current = Empty;
        JudgeDeviceFile.Write(Empty.Devices);
    }

    private Snapshot UpdateJudge(Snapshot current, Guid id, TrongTai? entity, string? device)
    {
        var roster = current.Roster;
        var index = roster.FindIndex(j => j.Id == id);
        if (entity == null)
            return current with
            {
                Roster = index < 0 ? roster : roster.RemoveAt(index),
                Judges = current.Judges.Remove(id),
                Devices = current.Devices.Remove(id)
            };

        // Đổi sân hoặc nhả tên sẽ gỡ cờ trong DB, thiết bị cũ mất quyền chấm cùng lúc.
        var oldDevice = current.Devices.GetValueOrDefault(id);
        device = entity.DaChonThietBi ? device ?? oldDevice : null;
        current = current with
        {
            Devices = device == null ? current.Devices.Remove(id) : current.Devices.SetItem(id, device)
        };

        var row = ToDto(entity);
        row.DaChonThietBi = device != null;
        roster = index < 0 ? roster.Add(row) : roster.SetItem(index, row);
        if (row.CourtId is not string court || row.ThuTuGiamDinh is not int position)
            return current with { Roster = roster, Judges = current.Judges.Remove(id) };

        var old = current.Find(id, court);
        var version = old != null && old.Position == position && device == oldDevice ? old.Version : ++_version;
        var judge = new Assignment(court, position, row.HoTen, version);
        return current with { Roster = roster, Judges = current.Judges.SetItem(id, judge) };
    }

    // Chỉ tuần tự hóa các lần sửa cấu hình. Luồng bấm đèn luôn đọc trực tiếp từ RAM.
    // Đọc lại các cột cần thiết trong giao dịch để tránh dùng entity cũ khi sửa đồng thời.
    internal async Task SaveTournamentAsync(ApplicationDbContext db, CompetitionTransaction.Change tx, Tournament tournament)
    {
        await _edits.WaitAsync();
        try
        {
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            _current = _current with { Duration = TimeSpan.FromSeconds(tournament.CuaSoDongThuanGiay) };
        }
        finally { _edits.Release(); }
    }

    internal async Task<int> SaveAsync(ApplicationDbContext db, Guid judgeId,
        Func<Task<int>>? execute = null)
    {
        await _edits.WaitAsync();
        try { return await SaveCoreAsync(db, judgeId, execute, null); }
        finally { _edits.Release(); }
    }

    // Trả về mã riêng của thiết bị, hoặc null nếu tên đã có máy khác giữ hoặc không còn.
    internal async Task<string?> ClaimAsync(ApplicationDbContext db, Guid judgeId)
    {
        await _edits.WaitAsync();
        try
        {
            if (_current.Devices.ContainsKey(judgeId)) return null;
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var changed = await SaveCoreAsync(db, judgeId, () => db.TrongTais.Where(t => t.Id == judgeId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.DaChonThietBi, true)), JudgeDeviceFile.Hash(token));
            return changed == 0 ? null : token;
        }
        finally { _edits.Release(); }
    }

    private async Task<int> SaveCoreAsync(ApplicationDbContext db, Guid judgeId,
        Func<Task<int>>? execute, string? device)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var changed = execute == null ? await db.SaveChangesAsync() : await execute();
        var entity = await db.TrongTais.AsNoTracking().SingleOrDefaultAsync(j => j.Id == judgeId);
        var next = UpdateJudge(_current, judgeId, entity, device);
        await tx.CommitAsync();
        var devicesChanged = next.Devices != _current.Devices;
        _current = next;
        if (devicesChanged) JudgeDeviceFile.Write(next.Devices);
        return changed;
    }
}
