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
            // Khi tạm dừng, chỉ xét thắng khi chỉnh điểm, không xét lại lúc hoàn tác.
            if (!undoLogId.HasValue && (string?)next["trangThai"] != "dang_thi")
                ApplyScoreWin(next);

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

    // Ghi người thắng và đóng phiên trong cùng bản trạng thái với điểm quyết định.
    // Trận vẫn chờ thư ký xác nhận trước khi chuyển người thắng sang vòng sau.
    private static void ApplyScoreWin(JsonObject next, string? judgeSide = null)
    {
        var gap = (long)((int?)next["diemChinhThucDo"] ?? 0) - ((int?)next["diemChinhThucXanh"] ?? 0);
        if (Math.Abs(gap) >= 10)
        {
            next["nguoiThang"] = gap > 0 ? "do" : "xanh";
            next["lyDoKetThuc"] = "cach_biet_10_diem";
        }
        else if (judgeSide != null && (int?)next["tongSoHiep"] is > 0 &&
                 (int?)next["hiepHienTai"] > (int?)next["tongSoHiep"])
        {
            next["nguoiThang"] = judgeSide;
            next["lyDoKetThuc"] = "diem_vang";
        }
        else return;

        next["trangThai"] = "da_ket_thuc";
        next.Remove("pressSessionId");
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
        if (CurrentPressState(courtId, matchId, round, sessionId) == null) return InactiveSession;
        if (_store.ComputeRemainingSeconds(courtId) is not > 0) return ExpiredPress;

        // Giữ thứ tự chấm ngay khi nhận phiếu. Đọc và phát đèn không chờ
        // lượt ghi của sân. Không dùng chung DbContext cho hai tác vụ song song.
        var validated = new TaskCompletionSource<(string Name, double Seconds)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? rejection = null;
        var scoring = _store.WithLiveCourtLockAsync(courtId, async () =>
        {
            if (await validated.Task is { } vote)
                rejection = await AcceptPressAsync(courtId, matchId, round, sessionId, judgeId,
                    color, points, matchTimeLabel, receivedAt, vote.Name, vote.Seconds);
        });

        try
        {
            // SQLite WAL cho phép đọc khi một giao dịch khác đang ghi.
            var judge = await _db.TrongTais
                .Where(j => j.Id == judgeId && j.CourtId == courtId && j.ThuTuGiamDinh != null)
                .Select(j => new
                {
                    j.HoTen,
                    Seconds = _db.Tournaments.OrderBy(t => t.Id)
                        .Select(t => (double?)t.CuaSoDongThuanGiay).FirstOrDefault() ?? 1.5,
                    Active = _db.Matches.Any(m => m.Id == matchId && m.CourtId == courtId && m.TrangThai == "dang_thi")
                }).FirstOrDefaultAsync();
            if (judge == null) return UnassignedJudge;
            if (!judge.Active || CurrentPressState(courtId, matchId, round, sessionId) == null) return InactiveSession;
            if (_store.ComputeRemainingSeconds(courtId) is not > 0) return ExpiredPress;

            // Phát đèn ngay. Phiếu hợp lệ đi vào bộ đếm của sân theo thứ tự đã giữ.
            var light = BroadcastLightAsync(courtId, judgeId, judge.HoTen, color, points, receivedAt);
            validated.SetResult((judge.HoTen, judge.Seconds));
            await light;
        }
        finally
        {
            // Luôn trả lượt cho sân kể cả khi truy vấn lỗi hoặc phiếu không hợp lệ.
            validated.TrySetResult(null);
            await scoring;
        }
        return rejection;
    }

    private const string InactiveSession = "Trận đã dừng hoặc đổi hiệp. Lượt bấm cũ đã được bỏ qua.";
    private const string UnassignedJudge = "Bạn chưa được xếp vị trí giám định trên sân này.";
    private const string ExpiredPress = "Đồng hồ đã hết giờ hoặc chưa sẵn sàng, lượt bấm chưa được tính.";

    private JsonObject? CurrentPressState(string courtId, Guid matchId, int round, string sessionId)
    {
        var state = _store.GetMatchState(courtId) as JsonObject;
        return state != null && state["trangThai"]?.GetValue<string>() == "dang_thi" &&
            state["matchId"]?.GetValue<string>() == matchId.ToString() &&
            state["hiepHienTai"]?.GetValue<int>() == round &&
            state["pressSessionId"]?.GetValue<string>() == sessionId ? state : null;
    }

    private async Task BroadcastLightAsync(string courtId, Guid judgeId, string name, string color,
        int points, DateTimeOffset receivedAt)
    {
        try
        {
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("LightPressed", courtId,
                judgeId.ToString(), name, color, points, receivedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Không phát được đèn sân {CourtId}, vẫn xử lý phiếu", courtId);
        }
    }

    private async Task<string?> AcceptPressAsync(string courtId, Guid matchId, int round, string sessionId,
        Guid judgeId, string color, int points, string? matchTimeLabel, DateTimeOffset receivedAt,
        string judgeName, double seconds)
    {
        var state = CurrentPressState(courtId, matchId, round, sessionId);
        if (state == null) return InactiveSession;
        if (_store.ComputeRemainingSeconds(courtId) is not > 0) return ExpiredPress;
        var duration = TimeSpan.FromSeconds(seconds);
        if (receivedAt < DateTimeOffset.UtcNow - duration) return "Lượt bấm đã quá thời gian đồng thuận.";

        var label = color == "do" ? "Đỏ" : "Xanh";
        var window = _store.PreviewPress(courtId, color, sessionId,
            new LiveCourtStateStore.JudgePress(judgeId, points, receivedAt), receivedAt - duration);
        var pressLog = new LiveCourtStateStore.LogEntry
        {
            Luc = receivedAt,
            NoiDung = $"{judgeName} bấm {label} +{points}" +
                (window.IsSupplemental ? $" (bổ sung cho đòn đã chốt, {window.LastScore!.JudgeIds.Count}/5)" : ""),
            GiamDinhId = judgeId.ToString(),
            MatchTimeLabel = matchTimeLabel,
        };

        LiveCourtStateStore.LogEntry? scoreLog = null;
        JsonObject? updated = null;
        if (window.Points > 0)
        {
            updated = (JsonObject)state.DeepClone();
            var key = color == "do" ? "diemChinhThucDo" : "diemChinhThucXanh";
            updated[key] = (updated[key]?.GetValue<int>() ?? 0) + window.Points;
            // Vẫn giữ khóa sân. Phiếu đang xếp hàng phải kiểm tra lại phiên khi đến lượt.
            ApplyScoreWin(updated, color);
            if ((string?)updated["trangThai"] == "da_ket_thuc")
                updated["thoiGianConLaiGiay"] = _store.ComputeRemainingSeconds(courtId) ?? 0;
            updated["capNhatLuc"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            scoreLog = new LiveCourtStateStore.LogEntry
            {
                Luc = DateTimeOffset.UtcNow,
                MatchTimeLabel = matchTimeLabel,
                NoiDung = $"✓ GHI ĐIỂM: {label} +{window.Points} ({window.Votes.Count}/5 trọng tài đồng thuận)",
            };
        }

        // Chốt theo thời điểm nhận phiếu, không loại phiếu do SQLite ghi xong sau còi.
        var entry = new PressJournal.Entry(courtId, matchId, (string?)state["matchRunId"],
            updated?.ToJsonString(), pressLog, scoreLog);
        await _store.Presses.PublishAsync(entry, async () =>
        {
            _store.CommitPress(courtId, color, window);
            _store.AppendLog(courtId, pressLog);
            var group = Clients.Group(GroupName(courtId));
            if (updated != null && scoreLog != null)
            {
                _store.SetMatchState(courtId, updated);
                _store.AppendLog(courtId, scoreLog);
                await group.SendAsync("MatchStateUpdated", courtId, updated);
                await group.SendAsync("ConsensusScored", courtId, color, window.Points, window.Votes.Count, receivedAt);
            }
            await group.SendAsync("LogEntryAdded", courtId, pressLog);
            if (scoreLog != null) await group.SendAsync("LogEntryAdded", courtId, scoreLog);
        });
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
