using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;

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

    // Đọc trong giao dịch bốc thăm. Một đội là một đơn vị có VĐV đăng ký nội dung đồng đội.
    internal static async Task<string?> DrawRosterErrorAsync(this ApplicationDbContext db,
        Guid eventId, bool team, IEnumerable<Guid> entrants)
    {
        var query = db.Registrations.Where(r => r.EventId == eventId);
        var registered = team
            ? await query.Select(r => r.Athlete!.TeamId).Distinct().ToListAsync()
            : await query.Select(r => r.AthleteId).ToListAsync();
        var requested = entrants.ToList();
        if (requested.Count == registered.Count && registered.ToHashSet().SetEquals(requested))
            return team ? await db.TeamSizeErrorAsync(eventId) : null;
        var unit = team ? "đội" : "VĐV";
        return $"Danh sách bốc thăm không khớp đăng ký ({requested.Count}/{registered.Count} {unit}). " +
            "Hãy tải lại trang để kiểm tra danh sách trước khi bốc thăm.";
    }

    // Đội thiếu hoặc thừa người thì chưa được bốc thăm. Nội dung chưa đặt số người thì không giới hạn.
    private static async Task<string?> TeamSizeErrorAsync(this ApplicationDbContext db, Guid eventId)
    {
        var e = await db.Events.FindAsync(eventId);
        if (e == null || e.SoNguoiToiThieu == null && e.SoNguoiToiDa == null) return null;
        var sizes = await db.Registrations.Where(r => r.EventId == eventId)
            .GroupBy(r => new { r.Athlete!.TeamId, r.Athlete.Team!.Ten })
            .Select(g => new { g.Key.Ten, Count = g.Count() }).ToListAsync();
        var wrong = sizes.Where(t => t.Count < e.SoNguoiToiThieu || t.Count > e.SoNguoiToiDa)
            .OrderBy(t => t.Ten, StringComparer.CurrentCultureIgnoreCase).Select(t => $"{t.Ten} có {t.Count} người").ToList();
        return wrong.Count == 0 ? null
            : $"Chưa thể bốc thăm: mỗi đội cần {EventRules.SizeText(e)}, nhưng {string.Join(", ", wrong)}. Hãy sửa danh sách đăng ký trước.";
    }

    // VĐV của nội dung này còn đăng ký một nội dung đối kháng khác. Chỉ gặp ở dữ liệu có từ trước khi chặn.
    internal static async Task<List<string>> ManyFightsAsync(this ApplicationDbContext db, Guid eventId)
    {
        var people = await db.Registrations.Where(r => r.EventId == eventId && db.Registrations.Any(other =>
                other.AthleteId == r.AthleteId && other.EventId != eventId
                && db.Events.Any(e => e.Id == other.EventId && e.Loai == LoaiNoiDung.DoiKhang)))
            .Select(r => new { r.Athlete!.HoTen, r.Athlete.Team!.Ten }).ToListAsync();
        return [.. people.Select(p => $"{p.HoTen} ({p.Ten})").Order(StringComparer.CurrentCultureIgnoreCase)];
    }

    // Trả về câu báo lỗi nếu có nội dung đã bốc thăm trong danh sách.
    internal static async Task<string?> DrawnErrorAsync(this ApplicationDbContext db, IEnumerable<Guid> eventIds, string action)
    {
        var drawn = await db.DrawnEventsAsync();
        drawn.IntersectWith(eventIds);
        var events = await db.Events.AsNoTracking().Where(e => drawn.Contains(e.Id)).ToListAsync();
        return events.Count == 0 ? null
            : $"{action} vì đã bốc thăm: {string.Join(", ", events.Select(EventNames.Full))}. Nếu nội dung chưa thi, hãy bấm Reset bốc thăm trước.";
    }
}
