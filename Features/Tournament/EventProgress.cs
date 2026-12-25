using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;

namespace VovinamApi.Services;

// Nội dung đã bốc thăm thì không đổi thông tin và danh sách đăng ký.
// Nội dung đang hoặc đã thi thì không bốc thăm lại, kể cả Reset bốc thăm.
internal static class EventProgress
{
    internal const string StartedMessage = "Nội dung đang hoặc đã thi đấu nên không thể bốc thăm lại hay reset bốc thăm. " +
        "Nếu trận hoặc lượt chỉ đang chờ trên sân, hãy bấm \"Bỏ, cho sân nghỉ\" trước.";

    internal static async Task<HashSet<Guid>> DrawnEventsAsync(this ApplicationDbContext db) =>
        [.. await db.Matches.Select(x => x.EventId)
            .Union(db.PerformanceOrders.Select(x => x.EventId)).ToListAsync()];

    internal static async Task<HashSet<Guid>> StartedEventsAsync(this ApplicationDbContext db)
    {
        HashSet<Guid> started = [.. await db.Matches
            .Where(m => m.TrangThai != "cho_thi" || m.NguoiThangId != null).Select(m => m.EventId).Distinct().ToListAsync()];
        // Trận đã đấu rồi được mở lại về chờ thi vẫn còn nhật ký.
        started.UnionWith(await db.MatchLogEntries.Join(db.Matches, l => l.MatchId, m => m.Id, (l, m) => m.EventId)
            .Distinct().ToListAsync());
        started.UnionWith(await db.QuyenJudgeScores.Select(x => x.EventId).Distinct().ToListAsync());
        started.UnionWith(await db.QuyenScoreLocks.Select(x => x.EventId).Distinct().ToListAsync());
        started.UnionWith(await db.QuyenLuotHoanThanhs.Select(x => x.EventId).Distinct().ToListAsync());
        started.UnionWith(await db.QuyenResults.Select(x => x.EventId).Distinct().ToListAsync());
        foreach (var state in await db.QuyenLiveSnapshots.Select(x => x.StateJson).ToListAsync())
            if (Guid.TryParse((string?)JsonNode.Parse(state)?["eventId"], out var id)) started.Add(id);
        return started;
    }

    // Trả về câu báo lỗi nếu có nội dung đã bốc thăm trong danh sách.
    internal static async Task<string?> DrawnErrorAsync(this ApplicationDbContext db, IEnumerable<Guid> eventIds, string action)
    {
        var drawn = await db.DrawnEventsAsync();
        drawn.IntersectWith(eventIds);
        var names = await db.Events.Where(e => drawn.Contains(e.Id)).Select(e => e.Ten).ToListAsync();
        return names.Count == 0 ? null
            : $"{action} vì đã bốc thăm: {string.Join(", ", names)}. Nếu nội dung chưa thi, hãy bấm Reset bốc thăm trước.";
    }
}
