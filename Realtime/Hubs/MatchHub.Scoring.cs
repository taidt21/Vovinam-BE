using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task<string> ChangeMatchScore(string courtId, string matchId, string? runId,
        string side, int delta, Guid? undoLogId, string? matchTimeLabel)
    {
        if (side is not ("do" or "xanh") || delta is not (-2 or -1 or 1 or 2 or 3))
            throw new HubException("Mức điều chỉnh không hợp lệ.");
        var logId = undoLogId ?? Guid.NewGuid();
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            var next = CopyCurrentMatch(courtId, matchId, runId);
            var matchGuid = Guid.Parse(matchId);
            var color = side == "do" ? "Đỏ" : "Xanh";
            var description = $"Bàn thư ký {(delta > 0 ? "cộng" : "trừ")} {color} {(delta > 0 ? "+" : "")}{delta}đ";
            var now = DateTimeOffset.UtcNow;
            if (undoLogId.HasValue)
            {
                var original = await _db.MatchLogEntries.FindAsync(logId);
                if (original == null) return; // Lượt hoàn tác này đã được xử lý.
                if (original.MatchId != matchGuid || original.NoiDung != description || original.GiamDinhId != null)
                    throw new HubException("Dòng nhật ký không khớp thao tác cần hoàn tác.");
                _db.MatchLogEntries.Remove(original);
            }
            else
            {
                _db.MatchLogEntries.Add(new MatchLogEntryRecord
                {
                    Id = logId,
                    MatchId = matchGuid,
                    Luc = now,
                    NoiDung = description,
                    MatchTimeLabel = matchTimeLabel,
                });
            }
            if (next["trangThai"]?.GetValue<string>() is "da_ket_thuc" or "y_te")
                throw new HubException("Không thể chỉnh điểm ở trạng thái hiện tại.");
            var key = side == "do" ? "diemChinhThucDo" : "diemChinhThucXanh";
            next[key] = (next[key]?.GetValue<int>() ?? 0) + (undoLogId.HasValue ? -delta : delta);
            next["diemDaChinhTay"] = true;
            var gap = (next["diemChinhThucDo"]?.GetValue<int>() ?? 0) - (next["diemChinhThucXanh"]?.GetValue<int>() ?? 0);
            if (!undoLogId.HasValue && Math.Abs(gap) >= 10)
            {
                next["trangThai"] = "da_ket_thuc";
                next["nguoiThang"] = gap > 0 ? "do" : "xanh";
                next["lyDoKetThuc"] = "cach_biet_10_diem";
            }

            // Cùng DbContext và một SaveChanges cho cả snapshot và dòng nhật ký.
            await PersistMatchUpdate(courtId, next);
            var group = Clients.Group(GroupName(courtId));
            if (undoLogId.HasValue)
            {
                _store.RemoveLog(courtId, logId.ToString());
                await group.SendAsync("MatchStateUpdated", courtId, next);
                await group.SendAsync("LogEntryRemoved", courtId, logId.ToString());
            }
            else
            {
                var entry = new LiveCourtStateStore.LogEntry
                {
                    Id = logId.ToString(),
                    Luc = now,
                    NoiDung = description,
                    MatchTimeLabel = matchTimeLabel,
                };
                _store.AppendLog(courtId, entry);
                await group.SendAsync("MatchStateUpdated", courtId, next);
                await group.SendAsync("LogEntryAdded", courtId, entry);
            }
        });
        return logId.ToString();
    }

    // Thiết bị còn mở bản cũ chưa gửi kèm mã hiệp/phiên đang thấy trên màn hình.
    public Task PressLight(string courtId, string giamDinhId, string tenTrongTai, string mau, int diem, string? matchTimeLabel = null)
        => Clients.Caller.SendAsync("PressRejected", "Hãy tải lại trang trọng tài để đồng bộ phiên chấm.");

    public async Task<string?> PressLightForRound(string courtId, Guid matchId, int round, string sessionId,
        Guid judgeId, string color, int points, string? matchTimeLabel)
    {
        if (color is not ("do" or "xanh") || points is not (1 or 2) || string.IsNullOrEmpty(sessionId))
            return "Lượt bấm không hợp lệ.";

        var receivedAt = DateTimeOffset.UtcNow;
        string? rejection = null;
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            rejection = await AcceptPressAsync(courtId, matchId, round, sessionId, judgeId,
                color, points, matchTimeLabel, receivedAt);
        });
        return rejection;
    }

    private async Task<string?> AcceptPressAsync(string courtId, Guid matchId, int round, string sessionId,
        Guid judgeId, string color, int points, string? matchTimeLabel, DateTimeOffset receivedAt)
    {
        var state = _store.GetMatchState(courtId) as JsonObject;
        if (state == null || state["trangThai"]?.GetValue<string>() != "dang_thi" ||
            state["matchId"]?.GetValue<string>() != matchId.ToString() ||
            state["hiepHienTai"]?.GetValue<int>() != round ||
            state["pressSessionId"]?.GetValue<string>() != sessionId)
            return "Trận đã dừng hoặc đổi hiệp. Lượt bấm cũ đã được bỏ qua.";

        const string expired = "Đồng hồ đã hết giờ hoặc chưa sẵn sàng, lượt bấm chưa được tính.";
        var label = color == "do" ? "Đỏ" : "Xanh";
        LiveCourtStateStore.PressWindow window;
        LiveCourtStateStore.LogEntry pressLog;
        LiveCourtStateStore.LogEntry? scoreLog = null;
        JsonObject? updated = null;
        string judgeName;
        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            var active = await _db.Matches.AnyAsync(m => m.Id == matchId && m.CourtId == courtId && m.TrangThai == "dang_thi");
            if (!active) return "Trận không còn thi đấu trên sân này.";
            var name = await _db.TrongTais.Where(j => j.Id == judgeId && j.CourtId == courtId && j.ThuTuGiamDinh != null)
                .Select(j => j.HoTen).FirstOrDefaultAsync();
            if (name == null) return "Bạn chưa được xếp vị trí giám định trên sân này.";
            judgeName = name;
            var seconds = await _db.Tournaments.OrderBy(t => t.Id)
                .Select(t => (double?)t.CuaSoDongThuanGiay).FirstOrDefaultAsync() ?? 1.5;

            if (_store.ComputeRemainingSeconds(courtId) is not > 0) return expired;
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(seconds);
            if (receivedAt < cutoff) return "Lượt bấm đã quá thời gian đồng thuận.";
            window = _store.PreviewPress(courtId, color, sessionId,
                new LiveCourtStateStore.JudgePress(judgeId, points, receivedAt), cutoff);

            pressLog = new LiveCourtStateStore.LogEntry
            {
                Luc = receivedAt,
                NoiDung = $"{judgeName} bấm {label} +{points}",
                GiamDinhId = judgeId.ToString(),
                MatchTimeLabel = matchTimeLabel,
            };
            StageLog(matchId, pressLog);
            if (window.Points > 0)
            {
                updated = (JsonObject)state.DeepClone();
                var key = color == "do" ? "diemChinhThucDo" : "diemChinhThucXanh";
                updated[key] = (updated[key]?.GetValue<int>() ?? 0) + window.Points;
                updated["capNhatLuc"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                scoreLog = new LiveCourtStateStore.LogEntry
                {
                    Luc = DateTimeOffset.UtcNow,
                    MatchTimeLabel = matchTimeLabel,
                    NoiDung = $"✓ GHI ĐIỂM: {label} +{window.Points} ({window.Votes.Count}/5 trọng tài đồng thuận)",
                };
                StageLog(matchId, scoreLog);
                await LuuSnapshotAsync(updated); // cùng DbContext với cả hai dòng nhật ký
            }
            else
            {
                await _db.SaveChangesAsync();
            }
            // Việc ghi SQLite có thể phải chờ. Nếu hiệp hết giờ trong lúc đó,
            // Dispose transaction sẽ hủy cả phiếu, snapshot và nhật ký vừa ghi.
            if (_store.ComputeRemainingSeconds(courtId) is not > 0) return expired;
            await tx.CommitAsync();
        }

        _store.CommitPress(courtId, color, window);
        _store.AppendLog(courtId, pressLog);
        if (updated != null && scoreLog != null)
        {
            _store.SetMatchState(courtId, updated);
            _store.AppendLog(courtId, scoreLog);
        }

        var group = Clients.Group(GroupName(courtId));
        await Clients.OthersInGroup(GroupName(courtId)).SendAsync("LightPressed", courtId, judgeId.ToString(), judgeName, color, points, receivedAt);
        await group.SendAsync("LogEntryAdded", courtId, pressLog);
        if (updated != null && scoreLog != null)
        {
            await group.SendAsync("MatchStateUpdated", courtId, updated);
            await group.SendAsync("ConsensusScored", courtId, color, window.Points, window.Votes.Count, receivedAt);
            await group.SendAsync("LogEntryAdded", courtId, scoreLog);
        }
        return null;
    }

    public async Task SubmitRefereeScore(string courtId, string giamDinhId, JsonElement score)
    {
        var node = JsonNode.Parse(score.GetRawText());
        if (node != null) _store.SetRefereeScore(courtId, giamDinhId, node);
        await Clients.OthersInGroup(GroupName(courtId)).SendAsync("RefereeScoreUpdated", courtId, score);
    }

    public async Task RemoveRefereeScore(string courtId, string giamDinhId)
    {
        _store.RemoveRefereeScore(courtId, giamDinhId);
        await Clients.OthersInGroup(GroupName(courtId)).SendAsync("RefereeScoreRemoved", courtId, giamDinhId);
    }
}
