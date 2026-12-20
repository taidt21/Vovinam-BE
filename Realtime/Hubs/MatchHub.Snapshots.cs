using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;
using VovinamApi.Models;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    // Lưu lại state sống của ĐÚNG trận đang có (dựa vào field matchId ngay
    // trong chính JSON đó) — gọi sau MỌI lần SetMatchState, để restart
    // backend có gì đọc lại tự khôi phục, không cần Bàn thư ký gõ tay.
    private async Task LuuSnapshotAsync(JsonNode matchState)
    {
        var matchIdNode = matchState["matchId"];
        if (matchIdNode == null) return;
        if (!Guid.TryParse(matchIdNode.GetValue<string>(), out var matchId)) return;

        var existing = await _db.MatchLiveSnapshots.FindAsync(matchId);
        var json = matchState.ToJsonString();
        if (existing != null)
        {
            existing.StateJson = json;
            existing.CapNhatLuc = DateTimeOffset.UtcNow;
        }
        else
        {
            _db.MatchLiveSnapshots.Add(new MatchLiveSnapshot
            {
                Id = matchId,
                StateJson = json,
                CapNhatLuc = DateTimeOffset.UtcNow,
            });
        }
        await _db.SaveChangesAsync();
    }

    // Y hệt LuuSnapshotAsync ở trên nhưng cho quyền — khoá theo courtId
    // (đọc thẳng từ field courtId trong JSON) thay vì matchId, vì quyền
    // không có 1 "Id" ổn định cho từng lượt thi.
    private async Task LuuQuyenSnapshotAsync(JsonNode quyenState)
    {
        var courtIdNode = quyenState["courtId"];
        if (courtIdNode == null) return;
        var courtId = courtIdNode.GetValue<string>();
        if (string.IsNullOrEmpty(courtId)) return;

        var existing = await _db.QuyenLiveSnapshots.FindAsync(courtId);
        var json = quyenState.ToJsonString();
        if (existing != null)
        {
            existing.StateJson = json;
            existing.CapNhatLuc = DateTimeOffset.UtcNow;
        }
        else
        {
            _db.QuyenLiveSnapshots.Add(new QuyenLiveSnapshot
            {
                CourtId = courtId,
                StateJson = json,
                CapNhatLuc = DateTimeOffset.UtcNow,
            });
        }
        await _db.SaveChangesAsync();
    }

    private async Task RestoreMatchLog(string courtId, Guid matchId, JsonObject snapshot)
    {
        // SQLite không sắp xếp được DateTimeOffset. Sắp xếp sau khi đọc như API xem lại.
        var rows = await _db.MatchLogEntries.AsNoTracking()
            .Where(entry => entry.MatchId == matchId).ToListAsync();
        // Snapshot cũ chưa có mốc mở trận. Giữ lịch sử theo mã trận như màn hình xem lại.
        DateTimeOffset.TryParse((string?)snapshot["logFromUtc"], out var from);
        _store.RestoreLog(courtId, rows.Where(entry => entry.Luc >= from)
            .Select(entry => new Services.LiveCourtStateStore.LogEntry
            {
                Id = entry.Id.ToString("N"),
                Luc = entry.Luc,
                NoiDung = entry.NoiDung,
                MatchTimeLabel = entry.MatchTimeLabel,
                GiamDinhId = entry.GiamDinhId,
            }));
    }

    private async Task SendCourtSnapshot(string courtId)
    {
        // Chưa có gì sống trong RAM cho sân này — kiểm tra xem có đúng 1
        // trận đang "dang_thi" tại sân này trong DB không, và nếu có bản
        // lưu snapshot của đúng trận đó thì tự khôi phục thẳng vào RAM
        // TRƯỚC khi gửi snapshot cho client — âm thầm, không ai phải làm
        // gì cả.
        //
        // CHỈ khôi phục nếu ActiveMode KHÔNG phải "quyen" — nếu BTK đã
        // chủ động chuyển sang quyền (không phải do crash), "dang_thi"
        // trong DB có thể chỉ là dữ liệu cũ chưa kịp cập nhật (đổi tab
        // không tự đổi TrangThai của Match), khôi phục lúc này sẽ vô tình
        // đè mất đúng lượt quyền đang thật sự sống (do 2 loại tự xoá lẫn
        // nhau).
        if (_store.GetMatchState(courtId) == null && _store.GetActiveMode(courtId) != "quyen")
        {
            var dangThi = await _db.Matches.FirstOrDefaultAsync(m =>
                m.CourtId == courtId && m.TrangThai == "dang_thi");
            if (dangThi != null)
            {
                var snapshot = await _db.MatchLiveSnapshots.FindAsync(dangThi.Id);
                if (snapshot != null)
                {
                    var node = JsonNode.Parse(snapshot.StateJson);
                    if (node is JsonObject restored)
                    {
                        await RestoreMatchLog(courtId, dangThi.Id, restored);
                        SetPressSession(restored, null);
                        _store.SetMatchState(courtId, restored);
                    }
                }
            }
        }

        // Y hệt lý do ở trên, chỉ đảo ngược điều kiện: quyền không có bảng
        // Match để đối chiếu "còn đang thật sự sống không" (PerformanceOrder
        // không mang trạng thái sống), nên chỉ dựa vào việc CÓ bản snapshot
        // hay không + ActiveMode không phải "doi_khang" (tránh đè lên đúng
        // lúc BTK vừa chủ động chuyển sang đối kháng).
        if (_store.GetMatchState(courtId) == null && _store.GetQuyenState(courtId) == null
            && _store.GetActiveMode(courtId) != "doi_khang")
        {
            var quyenSnapshot = await _db.QuyenLiveSnapshots.FindAsync(courtId);
            if (quyenSnapshot != null)
            {
                var node = JsonNode.Parse(quyenSnapshot.StateJson);
                if (node != null) _store.SetQuyenState(courtId, node);
            }
        }

        // Sau khi khởi động lại, chế độ trong RAM có thể chưa được khôi phục.
        if (_store.GetActiveMode(courtId) == null)
        {
            if (_store.GetMatchState(courtId) != null) _store.SetActiveMode(courtId, "doi_khang");
            else if (_store.GetQuyenState(courtId) != null) _store.SetActiveMode(courtId, "quyen");
        }
        await Clients.Caller.SendAsync("CourtSnapshot", courtId, _store.GetSnapshot(courtId));
    }
}
