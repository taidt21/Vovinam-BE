using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Lưu và khôi phục trạng thái sống của sân. Dùng chung cho lệnh của thư ký và đồng hồ máy chủ.
// Mọi hàm ở đây phải được gọi bên trong khóa sân.
internal static class CourtSnapshots
{
    // Bản lưu đi theo matchId nằm ngay trong trạng thái, để restart đọc lại được đúng trận.
    internal static async Task SaveMatchAsync(ApplicationDbContext db, JsonNode state)
    {
        if (!Guid.TryParse((string?)state["matchId"], out var matchId)) return;
        var row = await db.MatchLiveSnapshots.FindAsync(matchId);
        if (row == null) db.MatchLiveSnapshots.Add(row = new MatchLiveSnapshot { Id = matchId });
        row.StateJson = state.ToJsonString();
        row.CapNhatLuc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    // Quyền khóa theo courtId vì không có "Id" ổn định cho từng lượt thi.
    internal static async Task SaveQuyenAsync(ApplicationDbContext db, JsonNode state)
    {
        var courtId = (string?)state["courtId"];
        if (string.IsNullOrEmpty(courtId)) return;
        var row = await db.QuyenLiveSnapshots.FindAsync(courtId);
        if (row == null) db.QuyenLiveSnapshots.Add(row = new QuyenLiveSnapshot { CourtId = courtId });
        row.StateJson = state.ToJsonString();
        row.CapNhatLuc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    internal static async Task CommitMatchAsync(ApplicationDbContext db, LiveCourtStateStore store,
        string courtId, JsonObject next, LiveCourtStateStore.LogEntry? log = null)
    {
        var previous = store.GetMatchState(courtId);
        MatchHub.SetPressSession(next, previous);
        next["capNhatLuc"] = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            (long?)previous?["capNhatLuc"] + 1 ?? 0);
        if (log != null)
            db.MatchLogEntries.Add(new MatchLogEntryRecord
            {
                Id = Guid.Parse(log.Id),
                MatchId = Guid.Parse((string)next["matchId"]!),
                Luc = log.Luc,
                NoiDung = log.NoiDung,
                MatchTimeLabel = log.MatchTimeLabel,
                GiamDinhId = log.GiamDinhId,
            });
        await SaveMatchAsync(db, next);
        store.SetMatchState(courtId, next);
        if (log != null) store.AppendLog(courtId, log);
    }

    // Đưa trận hoặc lượt đang dở từ DB vào RAM. Đồng hồ đang chạy được chuyển sang tạm dừng
    // tại lúc máy chủ còn hoạt động lần cuối, thư ký tự bấm Tiếp tục.
    internal static async Task RestoreAsync(ApplicationDbContext db, LiveCourtStateStore store, string courtId)
    {
        // CHỈ khôi phục nếu chế độ KHÔNG phải "quyen". Khi thư ký chủ động chuyển sang quyền,
        // "dang_thi" trong DB có thể là dữ liệu cũ, khôi phục sẽ đè mất lượt quyền đang sống.
        if (store.GetMatchState(courtId) == null && store.GetActiveMode(courtId) != "quyen")
        {
            var match = await db.Matches.AsNoTracking()
                .FirstOrDefaultAsync(m => m.CourtId == courtId && m.TrangThai == "dang_thi");
            var row = match == null ? null : await db.MatchLiveSnapshots.FindAsync(match.Id);
            if (row != null && JsonNode.Parse(row.StateJson) is JsonObject state)
            {
                await RestoreLogAsync(db, store, courtId, row.Id, state);
                // Cách biệt đủ 10 điểm thì trận đã kết thúc, không còn gì để tạm dừng.
                if ((string?)state["trangThai"] == "dang_thi") MatchHub.ApplyScoreWin(state);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (CombatClock.Suspend(state, store.StoppedAt(state, now), now))
                    await CommitMatchAsync(db, store, courtId, state);
                else
                {
                    MatchHub.SetPressSession(state, null);
                    store.SetMatchState(courtId, state);
                }
            }
        }

        // Quyền không có bảng Match để đối chiếu, chỉ dựa vào bản lưu và chế độ của sân.
        if (store.GetMatchState(courtId) == null && store.GetQuyenState(courtId) == null
            && store.GetActiveMode(courtId) != "doi_khang")
        {
            var row = await db.QuyenLiveSnapshots.FindAsync(courtId);
            if (row != null && JsonNode.Parse(row.StateJson) is JsonObject state)
            {
                if ((string?)state["trangThai"] == "dang_thi")
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var stoppedAt = store.StoppedAt(state, now);
                    state["thoiGianDaTroiGiay"] = QuyenClock.Elapsed(state, stoppedAt);
                    state["trangThai"] = "tam_dung";
                    state[CombatClock.StoppedByServer] = true;
                    // Phiên bản mới để lệnh cũ của thư ký không áp nhầm lên lượt vừa tạm dừng.
                    state["capNhatLuc"] = Math.Max(now, (long)CombatClock.Number(state["capNhatLuc"]) + 1);
                    await SaveQuyenAsync(db, state);
                }
                store.SetQuyenState(courtId, state);
            }
        }

        // Sau khi khởi động lại, chế độ trong RAM có thể chưa được khôi phục.
        if (store.GetActiveMode(courtId) == null)
        {
            if (store.GetMatchState(courtId) != null) store.SetActiveMode(courtId, "doi_khang");
            else if (store.GetQuyenState(courtId) != null) store.SetActiveMode(courtId, "quyen");
        }
    }

    private static async Task RestoreLogAsync(ApplicationDbContext db, LiveCourtStateStore store,
        string courtId, Guid matchId, JsonObject state)
    {
        // DateTimeOffset được lưu dạng chuỗi. Sắp xếp sau khi đọc như API xem lại.
        var rows = await db.MatchLogEntries.AsNoTracking()
            .Where(entry => entry.MatchId == matchId).ToListAsync();
        // Snapshot cũ chưa có mốc mở trận. Giữ lịch sử theo mã trận như màn hình xem lại.
        DateTimeOffset.TryParse((string?)state["logFromUtc"], out var from);
        store.RestoreLog(courtId, rows.Where(entry => entry.Luc >= from)
            .Select(entry => new LiveCourtStateStore.LogEntry
            {
                Id = entry.Id.ToString("N"),
                Luc = entry.Luc,
                NoiDung = entry.NoiDung,
                MatchTimeLabel = entry.MatchTimeLabel,
                GiamDinhId = entry.GiamDinhId,
            }));
    }
}
