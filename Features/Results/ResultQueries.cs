using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using static VovinamApi.Services.Results.StandingsCalculator;

namespace VovinamApi.Services.Results;

internal static class ResultQueries
{
    // Chỉ lấy phiếu của lượt đã khóa điểm.
    internal static async Task<QuyenData> ReadQuyenAsync(this ApplicationDbContext db, Guid? eventId, CancellationToken ct)
    {
        var orders = await db.PerformanceOrders.AsNoTracking().Where(o => eventId == null || o.EventId == eventId)
            .ToListAsync(ct);
        var turns = await db.QuyenLuotHoanThanhs.AsNoTracking().Where(t => eventId == null || t.EventId == eventId)
            .ToListAsync(ct);
        var locked = await db.QuyenJudgeScores.AsNoTracking().Where(s => (eventId == null || s.EventId == eventId)
            && db.QuyenScoreLocks.Any(l => l.EventId == s.EventId && l.AthleteId == s.AthleteId && l.TeamId == s.TeamId))
            .ToListAsync(ct);
        return new(orders, turns, ResultMappings.LatestScores(locked).ToList());
    }
}
