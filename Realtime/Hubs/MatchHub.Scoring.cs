using Microsoft.AspNetCore.SignalR;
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
            // Không xét thắng lúc hoàn tác. Cộng điểm trong hiệp phụ là điểm vàng, như giám định bấm.
            if (!undoLogId.HasValue)
                ApplyScoreWin(next, delta > 0 ? side : null, now.ToUnixTimeMilliseconds());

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
    // freezeAt: chốt thời gian còn lại nếu đồng hồ đang chạy, để "chọn lại" không trả lại giờ đã đấu.
    internal static void ApplyScoreWin(JsonObject next, string? scoringSide = null, long? freezeAt = null)
    {
        var gap = (long)((int?)next["diemChinhThucDo"] ?? 0) - ((int?)next["diemChinhThucXanh"] ?? 0);
        if (Math.Abs(gap) >= 10)
        {
            next["nguoiThang"] = gap > 0 ? "do" : "xanh";
            next["lyDoKetThuc"] = "cach_biet_10_diem";
        }
        else if (scoringSide != null && (int?)next["tongSoHiep"] is > 0 &&
                 (int?)next["hiepHienTai"] > (int?)next["tongSoHiep"])
        {
            next["nguoiThang"] = scoringSide;
            next["lyDoKetThuc"] = "diem_vang";
        }
        else return;

        if (freezeAt is long at) next["thoiGianConLaiGiay"] = CombatClock.Remaining(next, at);
        next["trangThai"] = "da_ket_thuc";
        next.Remove("pressSessionId");
    }

    public async Task<string?> PressLightForRound(string courtId, Guid matchId, int round, string sessionId,
        Guid judgeId, string color, int points, string? matchTimeLabel, string? deviceToken)
    {
        if (color is not ("do" or "xanh") || points is not (1 or 2) || string.IsNullOrEmpty(sessionId))
            return "Lượt bấm không hợp lệ.";

        var receivedAt = DateTimeOffset.UtcNow;
        if (CurrentPressState(courtId, matchId, round, sessionId) is not { } seen) return InactiveSession;
        if (StoppedReason(courtId, seen, color, sessionId, judgeId, receivedAt) is string stopped) return stopped;

        var assignment = _store.Rules.Current.Find(judgeId, courtId);
        if (assignment == null) return UnassignedJudge;
        // Mã giám định là công khai. Chỉ thiết bị đã nhận tên mới được bấm thay cho tên đó.
        if (!_store.Rules.Current.OwnsDevice(judgeId, deviceToken)) return UnknownDevice;

        // Giữ thứ tự nhận trước khi phát đèn. Không chờ ghi phiếu trước hoặc
        // chờ gửi đèn xong mới tính điểm.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? rejection = null;
        var scoring = _store.WithLiveCourtLockAsync(courtId, async () =>
        {
            await ready.Task;
            rejection = await AcceptPressAsync(courtId, matchId, round, sessionId, judgeId,
                color, points, matchTimeLabel, receivedAt, assignment.Version);
        });
        var light = BroadcastLightAsync(courtId, judgeId, assignment.Name, color, points, receivedAt);
        ready.SetResult();
        await Task.WhenAll(light, scoring);
        return rejection;
    }

    private const string InactiveSession = "Trận đã dừng hoặc đổi hiệp. Lượt bấm cũ đã được bỏ qua.";
    private const string UnassignedJudge = "Bạn chưa được xếp vị trí giám định trên sân này.";
    internal const string UnknownDevice = "Thiết bị này chưa nhận tên giám định. Bấm Đổi rồi chọn lại tên.";
    private const string ExpiredPress = "Đồng hồ đã hết giờ hoặc chưa sẵn sàng, lượt bấm chưa được tính.";

    // Đòn vừa làm trận tự kết thúc (cách biệt 10 điểm, điểm vàng): phiên chấm và hạn nhận phiếu
    // bổ sung. Tạm dừng hoặc hết giờ thì không có trường này, mọi phiếu đều bị từ chối.
    internal const string OpenScore = "donVuaGhi";

    // Trả về null nếu còn được bấm: đồng hồ đang chạy, hoặc phiếu bổ sung cho đòn vừa kết thúc trận.
    private string? StoppedReason(string courtId, JsonObject state, string color, string sessionId,
        Guid judgeId, DateTimeOffset receivedAt)
    {
        if ((string?)state["trangThai"] == "dang_thi")
            return _store.ComputeRemainingSeconds(courtId) is > 0 ? null : ExpiredPress;
        return (long?)state[OpenScore]?[color] >= receivedAt.ToUnixTimeMilliseconds()
            && _store.CanSupplement(courtId, color, sessionId, judgeId, receivedAt) ? null : InactiveSession;
    }

    private JsonObject? CurrentPressState(string courtId, Guid matchId, int round, string sessionId)
    {
        var state = _store.GetMatchState(courtId) as JsonObject;
        return state != null && state["courtId"]?.GetValue<string>() == courtId &&
            state["matchId"]?.GetValue<string>() == matchId.ToString() &&
            state["hiepHienTai"]?.GetValue<int>() == round &&
            ((string?)state["trangThai"] == "dang_thi" ? (string?)state["pressSessionId"]
                : (string?)state[OpenScore]?["phien"]) == sessionId ? state : null;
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
        long assignmentVersion)
    {
        var state = CurrentPressState(courtId, matchId, round, sessionId);
        if (state == null) return InactiveSession;
        if (StoppedReason(courtId, state, color, sessionId, judgeId, receivedAt) is string stopped) return stopped;
        // Dùng cùng một bản phân công cho cả phiếu mới và những phiếu đang chờ.
        var rules = _store.Rules.Current;
        var judge = rules.Find(judgeId, courtId);
        if (judge == null || judge.Version != assignmentVersion) return UnassignedJudge;
        var duration = rules.Duration;
        if (receivedAt < DateTimeOffset.UtcNow - duration) return "Lượt bấm đã quá thời gian đồng thuận.";

        var label = color == "do" ? "Đỏ" : "Xanh";
        var window = _store.PreviewPress(courtId, color, sessionId,
            new LiveCourtStateStore.JudgePress(judgeId, assignmentVersion, points, receivedAt), rules);
        var pressLog = new LiveCourtStateStore.LogEntry
        {
            Luc = receivedAt,
            NoiDung = $"{judge.Name} bấm {label} +{points}" +
                (window.IsSupplemental ? $" (bổ sung cho đòn đã chốt, {window.LastScore!.Votes.Count}/5)" : ""),
            GiamDinhId = judgeId.ToString(),
            MatchTimeLabel = matchTimeLabel,
        };

        LiveCourtStateStore.LogEntry? scoreLog = null;
        JsonObject? updated = null;
        var awarded = window.Points;
        var change = window.IsSupplemental ? window.Correction : awarded;
        if (change != 0)
        {
            updated = (JsonObject)state.DeepClone();
            var key = color == "do" ? "diemChinhThucDo" : "diemChinhThucXanh";
            updated[key] = (updated[key]?.GetValue<int>() ?? 0) + change;
            // Vẫn giữ khóa sân. Phiếu đang xếp hàng phải kiểm tra lại phiên khi đến lượt.
            var reopened = false;
            if (window.IsSupplemental) reopened = ReviewResult(state, updated);
            else ApplyScoreWin(updated, color);
            if ((string?)state["trangThai"] == "dang_thi" && (string?)updated["trangThai"] == "da_ket_thuc")
            {
                updated["thoiGianConLaiGiay"] = _store.ComputeRemainingSeconds(courtId) ?? 0;
                var startedAt = window.IsSupplemental
                    ? window.LastScore!.StartedAt : window.Votes.Min(v => v.ReceivedAt);
                updated[OpenScore] = new JsonObject
                {
                    ["phien"] = sessionId,
                    [color] = (startedAt + duration).ToUnixTimeMilliseconds(),
                };
            }
            updated["capNhatLuc"] = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                (long?)state["capNhatLuc"] + 1 ?? 0);
            scoreLog = new LiveCourtStateStore.LogEntry
            {
                Luc = DateTimeOffset.UtcNow,
                MatchTimeLabel = matchTimeLabel,
                NoiDung = window.IsSupplemental
                    ? $"✓ SỬA ĐIỂM: {label} +{window.LastScore!.Points - change} thành +{window.LastScore.Points} " +
                        $"({AgreeCount(window.LastScore)}/{window.LastScore.Votes.Count} phiếu)" +
                        (reopened ? ". Chưa đủ cách biệt 10 điểm, trận chuyển sang tạm dừng" : "")
                    : $"✓ GHI ĐIỂM: {label} +{awarded} ({window.Votes.Count}/5 trọng tài đồng thuận)",
            };
        }

        // Chốt theo thời điểm nhận phiếu, không loại phiếu do cơ sở dữ liệu ghi xong sau còi.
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
                if (window.LastScore is { } corrected && window.IsSupplemental)
                    await group.SendAsync("ConsensusCorrected", courtId, color, corrected.Points - change,
                        corrected.Points, AgreeCount(corrected), receivedAt);
                else
                    await group.SendAsync("ConsensusScored", courtId, color, awarded, window.Votes.Count, receivedAt);
            }
            await group.SendAsync("LogEntryAdded", courtId, pressLog);
            if (scoreLog != null) await group.SendAsync("LogEntryAdded", courtId, scoreLog);
        });
        return null;
    }

    private static int AgreeCount(LiveCourtStateStore.ScoredAction action) =>
        action.Votes.Count(vote => vote.Points == action.Points);

    // Xét lại kết quả sau khi đòn đã ghi đổi mức điểm. Trả về true nếu trận đã xử thắng cách biệt
    // 10 điểm nhưng điểm đúng chưa đủ. Khi đó trận chuyển sang tạm dừng để thư ký bấm Tiếp tục.
    // Kết quả do điểm vàng hoặc do thư ký chọn thì giữ nguyên, chỉ đổi điểm.
    private static bool ReviewResult(JsonObject before, JsonObject next)
    {
        static double Gap(JsonObject s) =>
            Math.Abs(CombatClock.Number(s["diemChinhThucDo"]) - CombatClock.Number(s["diemChinhThucXanh"]));
        switch ((string?)next["trangThai"])
        {
            case "dang_thi":
                ApplyScoreWin(next);
                return false;
            case "da_ket_thuc" when (string?)next["lyDoKetThuc"] == "cach_biet_10_diem"
                && Gap(before) >= 10 && Gap(next) < 10:
                next["trangThai"] = "tam_dung";
                next["nguoiThang"] = null;
                next.Remove("lyDoKetThuc");
                next.Remove(OpenScore);
                return true;
            default:
                return false;
        }
    }
}
