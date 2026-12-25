using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    // Đủ 3 nhắc nhở thành 1 cảnh cáo và trừ 2 điểm. Đủ 3 cảnh cáo trong hiệp hoặc 4 cả trận thì thua.
    // Bấm trừ khi không còn nhắc nhở nào thì hoàn tác cảnh cáo gần nhất của hiệp này.
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public Task ChangeReminder(string courtId, string matchId, string? runId, string side, int delta)
    {
        if (side is not ("do" or "xanh") || delta is not (-1 or 1))
            throw new HubException("Mức điều chỉnh không hợp lệ.");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return _store.WithCourtLockAsync(courtId, async () =>
        {
            var next = CopyCurrentMatch(courtId, matchId, runId);
            if ((string?)next["trangThai"] is "da_ket_thuc" or "y_te")
                throw new HubException("Không thể sửa nhắc nhở ở trạng thái hiện tại.");
            var label = CombatClock.Label(next, now);
            var suffix = side == "do" ? "Do" : "Xanh";
            var name = side == "do" ? "Đỏ" : "Xanh";
            int Get(string field) => (int)CombatClock.Number(next[field + suffix]);
            void Set(string field, int value) => next[field + suffix] = value;
            var reminders = Get("nhacNho");
            var inRound = Get("soCanhCaoHiep");
            var inMatch = Get("soCanhCao");
            string text;
            if (delta < 0 && reminders > 0)
            {
                Set("nhacNho", --reminders);
                text = $"Bỏ nhắc nhở {name} (còn {reminders}/3)";
            }
            else if (delta < 0)
            {
                if (inRound == 0) throw new HubException($"{name} không có nhắc nhở hoặc cảnh cáo nào trong hiệp này để hoàn tác.");
                Set("nhacNho", 2);
                Set("soCanhCaoHiep", inRound - 1);
                Set("soCanhCao", Math.Max(0, inMatch - 1));
                Set("diemChinhThuc", Get("diemChinhThuc") + 2);
                text = $"Hoàn tác cảnh cáo {name}, cộng lại 2 điểm (còn 2/3 nhắc nhở)";
            }
            else if (reminders < 2)
            {
                Set("nhacNho", ++reminders);
                text = $"Nhắc nhở {name} ({reminders}/3)";
            }
            else
            {
                Set("nhacNho", 0);
                Set("soCanhCaoHiep", ++inRound);
                Set("soCanhCao", ++inMatch);
                Set("diemChinhThuc", Get("diemChinhThuc") - 2);
                text = $"Nhắc nhở {name} (3/3): cảnh cáo, trừ 2 điểm. " +
                    $"Cảnh cáo {inRound}/3 trong hiệp, {inMatch}/4 cả trận";
                if (inRound >= 3 || inMatch >= 4)
                {
                    next["thoiGianConLaiGiay"] = CombatClock.Remaining(next, now);
                    next["trangThai"] = "da_ket_thuc";
                    next["nguoiThang"] = side == "do" ? "xanh" : "do";
                    next["lyDoKetThuc"] = "xu_thua_canh_cao";
                    text += $". {name} bị xử thua";
                }
            }
            await CommitWithLog(courtId, next, text, label);
        });
    }

    // Trạng thái và dòng nhật ký được lưu trong cùng một lần ghi, rồi mới báo cho các màn hình.
    private async Task CommitWithLog(string courtId, JsonObject next, string? text, string? label)
    {
        var entry = text == null ? null : new LiveCourtStateStore.LogEntry
        {
            Luc = DateTimeOffset.UtcNow,
            NoiDung = text,
            MatchTimeLabel = label,
        };
        await CourtSnapshots.CommitMatchAsync(_db, _store, courtId, next, entry);
        var group = Clients.Group(GroupName(courtId));
        await group.SendAsync("MatchStateUpdated", courtId, next);
        if (entry != null) await group.SendAsync("LogEntryAdded", courtId, entry);
    }
}
