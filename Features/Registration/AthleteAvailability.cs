using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;

namespace VovinamApi.Services;

// Một VĐV không được thi đấu cùng lúc ở hai sân, tính cả đối kháng, quyền cá nhân và quyền đồng đội.
// Gọi bên trong BeginCompetitionChangeAsync để hai sân không cùng mở một VĐV.
internal static class AthleteAvailability
{
    // Trả về câu báo lỗi nếu có VĐV đang ở sân khác, hoặc null nếu mở được.
    internal static async Task<string?> FindConflictAsync(ApplicationDbContext db, string courtId,
        IReadOnlyCollection<Guid> athletes)
    {
        var matches = await db.Matches.AsNoTracking()
            .Where(m => m.TrangThai == "dang_thi" && m.CourtId != null && m.CourtId != courtId)
            .Select(m => new { m.CourtId, m.AthleteRedId, m.AthleteBlueId }).ToListAsync();
        foreach (var match in matches)
            foreach (var id in new[] { match.AthleteRedId, match.AthleteBlueId })
                if (id is Guid busy && athletes.Contains(busy)) return await Describe(db, busy, match.CourtId!);

        var turns = await db.QuyenLiveSnapshots.AsNoTracking().Where(q => q.CourtId != courtId).ToListAsync();
        foreach (var turn in turns)
        {
            var state = JsonNode.Parse(turn.StateJson);
            // Đã thi xong, chỉ còn chờ chấm điểm thì VĐV được sang sân khác.
            if (state == null || (string?)state["trangThai"] == "da_ket_thuc"
                || !Guid.TryParse((string?)state["eventId"], out var eventId)) continue;
            Guid? athlete = Guid.TryParse((string?)state["athleteId"], out var a) ? a : null;
            Guid? team = Guid.TryParse((string?)state["teamId"], out var t) ? t : null;
            foreach (var id in await PerformersAsync(db, eventId, athlete, team))
                if (athletes.Contains(id)) return await Describe(db, id, turn.CourtId);
        }
        return null;
    }

    // Quyền đồng đội tính mọi VĐV của đoàn đã đăng ký nội dung đó.
    internal static async Task<List<Guid>> PerformersAsync(ApplicationDbContext db, Guid eventId,
        Guid? athleteId, Guid? teamId) => athleteId is Guid id ? [id]
        : await db.Athletes.Where(x => x.TeamId == teamId && x.Registrations.Any(r => r.EventId == eventId))
            .Select(x => x.Id).ToListAsync();

    private static async Task<string> Describe(ApplicationDbContext db, Guid athlete, string court)
    {
        var name = await db.Athletes.Where(x => x.Id == athlete).Select(x => x.HoTen).FirstOrDefaultAsync();
        return $"VĐV {name} đang ở lượt thi trên Sân {court.TrimStart('c')}. Hãy đợi lượt đó kết thúc.";
    }
}
