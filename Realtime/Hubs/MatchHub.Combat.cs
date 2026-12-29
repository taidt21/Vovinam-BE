using Microsoft.AspNetCore.SignalR;
using VovinamApi.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    // Một lệnh cho mở, thay hoặc trả trận đang chờ. Chỉ công bố sau khi lịch
    // và bản lưu của sân đã được ghi cùng nhau. Không gửi lại toàn bộ Match từ UI.
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public Task SwitchCourtMatch(string courtId, Guid? expectedId, string? expectedRunId,
        Guid? nextId, Guid? redId, Guid? blueId)
    {
        EnsureAssignedCourt(courtId);
        if (string.IsNullOrWhiteSpace(courtId) || (expectedId == null && nextId == null))
            throw new HubException("Thiếu thông tin sân hoặc trận.");
        return _store.WithCourtLockAsync(courtId, async () =>
        {
            if (_store.GetQuyenState(courtId) != null)
                throw new HubException("Sân đang có lượt quyền.");
            await using var tx = await _db.BeginCompetitionChangeAsync();
            var active = await _db.Matches.Where(m => m.CourtId == courtId && m.TrangThai == "dang_thi")
                .Take(2).ToListAsync();
            if (active.Count > 1) throw new HubException("Sân có nhiều trận đang mở. Hãy kiểm tra lịch.");
            var current = active.SingleOrDefault();
            var live = _store.GetMatchState(courtId);
            // Máy thư ký mất phản hồi rồi yêu cầu mở cùng trận: giữ nguyên đồng hồ và điểm.
            if (current != null && current.Id == nextId && current.AthleteRedId == redId &&
                current.AthleteBlueId == blueId && (string?)live?["matchId"] == current.Id.ToString())
            {
                await tx.RollbackAsync();
                await SendCourtSnapshot(courtId);
                return;
            }
            if (current?.Id != expectedId || (string?)live?["matchId"] != expectedId?.ToString()
                || (string?)live?["matchRunId"] != expectedRunId
                || (live != null && (string?)live["trangThai"] != "cho_bat_dau"))
                throw new HubException("Sân đã đổi trận hoặc đã bắt đầu thi đấu.");

            JsonObject? next = null;
            if (nextId is Guid id)
            {
                await EnsureCourtExistsAsync(courtId);
                var match = await _db.Matches.Include(m => m.Event)
                    .Include(m => m.AthleteRed).ThenInclude(a => a!.Team)
                    .Include(m => m.AthleteBlue).ThenInclude(a => a!.Team)
                    .SingleOrDefaultAsync(m => m.Id == id);
                if (match?.TrangThai != "cho_thi" || match.CourtId != null || match.Event == null ||
                    match.AthleteRed == null || match.AthleteBlue == null ||
                    match.AthleteRedId != redId || match.AthleteBlueId != blueId)
                    throw new HubException("Trận hoặc VĐV đã thay đổi. Hãy kiểm tra lịch.");
                if (await AthleteAvailability.FindConflictAsync(_db, courtId,
                    [match.AthleteRed.Id, match.AthleteBlue.Id]) is string conflict)
                    throw new HubException(conflict);
                match.CourtId = courtId;
                match.TrangThai = "dang_thi";
                next = InitialMatch(match,
                    CourtSettingsRules.ValidOrNull(await _db.CourtSettings.FindAsync(courtId)));
            }
            if (current != null)
            {
                current.CourtId = null;
                current.TrangThai = "cho_thi";
                await _db.MatchLiveSnapshots.Where(s => s.Id == current.Id).ExecuteDeleteAsync();
            }
            if (next != null) await CourtSnapshots.SaveMatchAsync(_db, next);
            else await _db.SaveChangesAsync();
            await tx.CommitAsync();

            _store.ClearMatchState(courtId);
            _store.SetDangNghiDoiKhang(courtId, next == null);
            if (next != null)
            {
                _store.SetActiveMode(courtId, "doi_khang");
                _store.SetMatchState(courtId, next);
            }
            var group = Clients.Group(GroupName(courtId));
            await group.SendAsync("CourtSnapshot", courtId, _store.GetSnapshot(courtId));
            await Clients.All.SendAsync("MatchesChanged");
        });
    }

    // Kiểm tra trong cùng khóa ghi với thao tác giảm số sân, kể cả khi máy thư ký còn giữ danh sách cũ.
    private async Task EnsureCourtExistsAsync(string courtId)
    {
        var count = await _db.Tournaments.OrderBy(t => t.Id).Select(t => (int?)t.SoSan).FirstOrDefaultAsync() ?? 1;
        if (!courtId.StartsWith('c') || !int.TryParse(courtId[1..], out var n) || n < 1 || n > count || courtId != $"c{n}")
            throw new HubException("Sân không còn trong cấu hình giải. Hãy tải lại danh sách sân.");
    }

    private static JsonObject InitialMatch(Match match, CourtSettings? settings)
    {
        var red = match.AthleteRed!;
        var blue = match.AthleteBlue!;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var seconds = settings?.ThoiGianHiepGiay ?? 60;
        return new JsonObject
        {
            ["matchId"] = match.Id.ToString(),
            ["courtId"] = match.CourtId,
            ["matchRunId"] = Guid.NewGuid().ToString("N"),
            // Khi mở lại cùng mã trận, không đưa nhật ký lượt cũ lên sân sau khi khởi động lại.
            ["logFromUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["tenNoiDung"] = EventNames.Full(match.Event!),
            ["vong"] = match.Vong,
            ["tenDo"] = red.HoTen,
            ["donViDo"] = red.Team?.Ten ?? "",
            ["anhDo"] = red.AnhDaiDien,
            ["tenXanh"] = blue.HoTen,
            ["donViXanh"] = blue.Team?.Ten ?? "",
            ["anhXanh"] = blue.AnhDaiDien,
            ["gioiTinhDo"] = red.GioiTinh == GioiTinh.Nam ? "nam" : "nu",
            ["gioiTinhXanh"] = blue.GioiTinh == GioiTinh.Nam ? "nam" : "nu",
            ["trangThai"] = "cho_bat_dau",
            ["hiepHienTai"] = 0,
            ["tongSoHiep"] = settings?.TongSoHiep ?? 2,
            ["thoiGianHiepGiay"] = seconds,
            ["thoiGianNghiGiay"] = settings?.ThoiGianNghiGiay ?? 30,
            ["thoiGianConLaiGiay"] = (double)seconds,
            ["capNhatDongHoLuc"] = (double)now,
            ["hetHiepLuc"] = 0L,
            ["soTrongTaiCanCo"] = 5,
            ["diemChinhThucDo"] = 0,
            ["diemChinhThucXanh"] = 0,
            ["diemDaChinhTay"] = false,
            ["nhacNhoDo"] = 0,
            ["nhacNhoXanh"] = 0,
            ["soCanhCaoDo"] = 0,
            ["soCanhCaoXanh"] = 0,
            ["soCanhCaoHiepDo"] = 0,
            ["soCanhCaoHiepXanh"] = 0,
            ["dangGoiYTe"] = null,
            ["yTeBatDauLuc"] = 0L,
            ["soLanYTeDo"] = 0,
            ["soLanYTeXanh"] = 0,
            ["soLanYTeHiepDo"] = 0,
            ["soLanYTeHiepXanh"] = 0,
            ["nguoiThang"] = null,
            ["capNhatLuc"] = now,
        };
    }

    // Cấp trạng thái ban đầu khi mở/khôi phục trận. Những lần gọi trùng chỉ
    // nhận lại trạng thái hiện hành, kể cả khi máy gửi còn giữ tỷ số cũ.
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task PublishMatchState(string courtId, JsonElement matchState)
    {
        EnsureAssignedCourt(courtId);
        var initial = JsonNode.Parse(matchState.GetRawText()) as JsonObject;
        if (initial == null || initial["courtId"]?.GetValue<string>() != courtId ||
            !Guid.TryParse(initial["matchId"]?.GetValue<string>(), out var matchId))
            throw new HubException("Dữ liệu mở trận không hợp lệ.");
        if (CourtSettingsRules.Error(initial) is string error) throw new HubException(error);

        await _store.WithCourtLockAsync(courtId, async () =>
        {
            if (!await _db.Matches.AnyAsync(m => m.Id == matchId && m.CourtId == courtId && m.TrangThai == "dang_thi"))
                throw new HubException("Trận không còn diễn ra trên sân này.");
            var current = _store.GetMatchState(courtId);
            if (current?["matchId"]?.GetValue<string>() == initial["matchId"]!.GetValue<string>())
            {
                await Clients.Caller.SendAsync("MatchStateUpdated", courtId, current);
                return;
            }
            initial["matchRunId"] = Guid.NewGuid().ToString("N");
            // Thời gian còn lại do thư ký nhập tay, mốc bắt đầu tính giờ theo máy chủ.
            initial["capNhatDongHoLuc"] = (double)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await PersistMatchUpdate(courtId, initial);
            await Clients.Group(GroupName(courtId)).SendAsync("MatchStateUpdated", courtId, initial);
        });
    }

    private JsonObject CopyCurrentMatch(string courtId, string matchId, string? runId)
    {
        EnsureAssignedCourt(courtId);
        var current = _store.GetMatchState(courtId);
        if (current is not JsonObject state || state["matchId"]?.GetValue<string>() != matchId ||
            state["matchRunId"]?.GetValue<string>() != runId)
            throw new HubException("Trận hoặc lượt đấu đã thay đổi.");
        return (JsonObject)state.DeepClone();
    }

    // Một mã cho mỗi quãng đồng hồ chạy liên tục. Khi phục hồi từ cơ sở dữ liệu,
    // bắt đầu một phiên chấm mới, kể cả với snapshot từ phiên bản cũ.
    internal static void SetPressSession(JsonObject next, JsonNode? previous)
    {
        // Xét cả khi tiếp tục, trừ điểm hoặc khôi phục bản lưu cũ. Không tự kết
        // thúc lại khi thư ký chọn "Bấm nhầm, chọn lại" và đang sửa ở trạng thái tạm dừng.
        if ((string?)next["trangThai"] == "dang_thi")
            ApplyScoreWin(next, freezeAt: previous == null ? null : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        // Lệnh của thư ký hoặc đồng hồ đóng luôn đòn vừa kết thúc trận, không nhận thêm phiếu.
        next.Remove(OpenScore);
        if (next["trangThai"]?.GetValue<string>() != "dang_thi")
        {
            next.Remove("pressSessionId");
            return;
        }
        var session = previous?["pressSessionId"]?.GetValue<string>();
        if (previous == null || session == null || previous["trangThai"]?.GetValue<string>() != "dang_thi" ||
            !JsonNode.DeepEquals(previous["matchId"], next["matchId"]) ||
            !JsonNode.DeepEquals(previous["matchRunId"], next["matchRunId"]) ||
            !JsonNode.DeepEquals(previous["hiepHienTai"], next["hiepHienTai"]) ||
            !JsonNode.DeepEquals(previous["capNhatDongHoLuc"], next["capNhatDongHoLuc"]))
            session = Guid.NewGuid().ToString("N");
        next["pressSessionId"] = session;
    }

    private Task PersistMatchUpdate(string courtId, JsonObject next) =>
        CourtSnapshots.CommitMatchAsync(_db, _store, courtId, next);

    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public Task PatchMatchState(string courtId, string matchId, string? runId, JsonObject changes,
        JsonObject expected, string? scoreAction)
    {
        var receivedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (CourtSettingsRules.Error(changes) is string error) throw new HubException(error);
        if (scoreAction == null && changes.Count == 1 && (string?)changes["trangThai"] == "tam_dung"
            && (string?)expected["trangThai"] == "dang_thi")
            return PauseMatch(courtId, matchId, runId, expected, receivedAt);
        return _store.WithCourtLockAsync(courtId, async () =>
        {
            var next = CopyCurrentMatch(courtId, matchId, runId);
            var current = (JsonObject)_store.GetMatchState(courtId)!;
            EnsureExpected(next, expected);
            if ((string?)next["trangThai"] == "da_ket_thuc" && scoreAction != "restart")
            {
                // Chỉ mở lại qua thao tác chọn lại của thư ký, luôn về tạm dừng.
                if (scoreAction != null || (string?)changes["trangThai"] != "tam_dung" ||
                    (string?)expected["trangThai"] != "da_ket_thuc" ||
                    !changes.ContainsKey("nguoiThang") || changes["nguoiThang"] != null)
                    throw new HubException("Trận đã kết thúc. Hãy chọn lại trước khi điều chỉnh.");
            }
            foreach (var field in changes)
            {
                if (field.Key is "matchId" or "courtId" or "matchRunId" or "logFromUtc" or "pressSessionId" or OpenScore or "diemChinhThucDo" or "diemChinhThucXanh")
                    throw new HubException("Không thể gán trực tiếp tỷ số hoặc mã trận.");
                next[field.Key] = field.Value?.DeepClone();
            }
            switch (scoreAction)
            {
                case "restart":
                    next["matchRunId"] = Guid.NewGuid().ToString("N");
                    next["diemChinhThucDo"] = 0;
                    next["diemChinhThucXanh"] = 0;
                    break;
                case null: break;
                default: throw new HubException("Thao tác điểm không hợp lệ.");
            }
            // Bỏ qua mọi mốc giờ máy thư ký gửi lên.
            CombatClock.Apply(next, current, changes.ContainsKey("hetHiepLuc"), receivedAt,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await CommitWithLog(courtId, next, CombatClock.DescribeMedical(current, next),
                CombatClock.Label(current, receivedAt));
        });
    }

    private static void EnsureExpected(JsonObject state, JsonObject expected)
    {
        foreach (var field in expected)
            if (!JsonNode.DeepEquals(state[field.Key], field.Value))
                throw new HubException("Trạng thái sân vừa thay đổi.");
    }

    // Tạm dừng có hiệu lực ngay, không chờ cơ sở dữ liệu. Bản lưu xếp sau các phiếu đã nhận
    // trong PressJournal, nên lệnh kế tiếp của thư ký chỉ chạy khi cả hai đã lưu xong.
    private Task PauseMatch(string courtId, string matchId, string? runId, JsonObject expected, long receivedAt) =>
        _store.WithLiveCourtLockAsync(courtId, async () =>
        {
            var next = CopyCurrentMatch(courtId, matchId, runId);
            var current = (JsonObject)_store.GetMatchState(courtId)!;
            EnsureExpected(next, expected);
            // Hết giờ thì để CourtClockService kết thúc hiệp, không chuyển thành tạm dừng ở 0 giây.
            if (CombatClock.Expired(current, receivedAt))
                throw new HubException("Hiệp đã hết giờ, máy chủ đang kết thúc hiệp.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            next["trangThai"] = "tam_dung";
            CombatClock.Apply(next, current, false, receivedAt, now);
            SetPressSession(next, current);
            next["capNhatLuc"] = now;
            var entry = new PressJournal.Entry(courtId, Guid.Parse(matchId), runId, next.ToJsonString(), null, null);
            await _store.Presses.PublishAsync(entry, async () =>
            {
                _store.SetMatchState(courtId, next);
                await Clients.Group(GroupName(courtId)).SendAsync("MatchStateUpdated", courtId, next);
            }, mustPublish: true);
        });

    // xoaLuuTru: mặc định true (giữ nguyên hành vi cũ — "Bỏ, cho sân
    // nghỉ" hoặc "Đấu lại từ đầu" thì xoá hẳn, không có gì đáng xem lại
    // từ 1 lượt bị bỏ dở/làm lại). Truyền false khi trận THẬT SỰ đã kết
    // thúc bình thường (BTK bấm "Xác nhận, qua trận tiếp theo") — GIỮ
    // LẠI bản lưu để tính năng "Xem lại trận đã kết thúc" còn dữ liệu
    // mà đọc, dù RAM của sân đó đã được dọn sạch để nhường cho trận kế
    // tiếp.
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task ClearMatchState(string courtId, bool xoaLuuTru = true)
    {
        EnsureAssignedCourt(courtId);
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            var matchState = _store.GetMatchState(courtId);
            var matchIdNode = matchState?["matchId"];
            Guid? matchIdToDelete = null;
            if (matchIdNode != null && Guid.TryParse(matchIdNode.GetValue<string>(), out var parsedId))
                matchIdToDelete = parsedId;

            if (matchIdToDelete != null && xoaLuuTru)
                await _db.MatchLiveSnapshots.Where(m => m.Id == matchIdToDelete).ExecuteDeleteAsync();
            _store.ClearMatchState(courtId);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("MatchStateCleared", courtId);
        });
    }
}
