using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using VovinamApi.Data;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public class MatchHub : Hub
{
    private readonly LiveCourtStateStore _store;
    private readonly ApplicationDbContext _db;
    private readonly ILogger<MatchHub> _logger;

    public MatchHub(LiveCourtStateStore store, ApplicationDbContext db, ILogger<MatchHub> logger)
    {
        _store = store;
        _db = db;
        _logger = logger;
    }

    public string SyncTournament(string? previousVersion, [FromServices] TournamentResetGate gate)
        => gate.ConfirmConnection(Context, previousVersion);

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

    // Y hệt LuuSnapshotAsync ở trên nhưng cho 1 dòng Nhật ký — gọi NGAY
    // lúc tạo log (không đợi tới lúc trận kết thúc mới lưu 1 lần), để
    // backend có restart giữa chừng trận cũng không mất nhật ký từ
    // trước đó. matchId lấy thẳng từ MatchState hiện có của sân (null
    // thì bỏ qua, không có gì để gắn dòng log này vào).
    private async Task LuuLogEntryAsync(string courtId, LiveCourtStateStore.LogEntry entry)
    {
        var matchState = _store.GetMatchState(courtId);
        var matchIdNode = matchState?["matchId"];
        if (matchIdNode == null) return;
        if (!Guid.TryParse(matchIdNode.GetValue<string>(), out var matchId)) return;

        StageLog(matchId, entry);
        await _db.SaveChangesAsync();
    }

    private void StageLog(Guid matchId, LiveCourtStateStore.LogEntry entry)
    {
        _db.MatchLogEntries.Add(new MatchLogEntryRecord
        {
            Id = Guid.Parse(entry.Id),
            MatchId = matchId,
            Luc = entry.Luc,
            NoiDung = entry.NoiDung,
            MatchTimeLabel = entry.MatchTimeLabel,
            GiamDinhId = entry.GiamDinhId,
        });
    }

    public async Task JoinCourt(string courtId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(courtId));

        await _store.WithCourtLockAsync(courtId, () => SendCourtSnapshot(courtId));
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
        if (_store.GetQuyenState(courtId) == null && _store.GetActiveMode(courtId) != "doi_khang")
        {
            var quyenSnapshot = await _db.QuyenLiveSnapshots.FindAsync(courtId);
            if (quyenSnapshot != null)
            {
                var node = JsonNode.Parse(quyenSnapshot.StateJson);
                if (node != null) _store.SetQuyenState(courtId, node);
            }
        }

        await Clients.Caller.SendAsync("CourtSnapshot", courtId, _store.GetSnapshot(courtId));
    }

    // Tổng kết nội dung là state hiển thị độc lập. Không clear MatchState/
    // QuyenState, không đổi ActiveMode/CourtResting và không đụng auto-next.
    public async Task PublishEventSummary(string courtId, JsonElement summary)
    {
        var node = JsonNode.Parse(summary.GetRawText());
        if (node == null) return;

        var revision = _store.SetEventSummary(courtId, node);
        await Clients.Group(GroupName(courtId))
            .SendAsync("EventSummaryUpdated", courtId, summary, revision);
    }

    public async Task ClearEventSummary(string courtId)
    {
        if (_store.GetEventSummary(courtId) == null) return;
        var revision = _store.ClearEventSummary(courtId);
        await Clients.Group(GroupName(courtId))
            .SendAsync("EventSummaryCleared", courtId, revision);
    }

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
            await using var tx = await _db.Database.BeginTransactionAsync();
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
                var match = await _db.Matches.Include(m => m.Event)
                    .Include(m => m.AthleteRed).ThenInclude(a => a!.Team)
                    .Include(m => m.AthleteBlue).ThenInclude(a => a!.Team)
                    .SingleOrDefaultAsync(m => m.Id == id);
                if (match?.TrangThai != "cho_thi" || match.CourtId != null || match.Event == null ||
                    match.AthleteRed == null || match.AthleteBlue == null ||
                    match.AthleteRedId != redId || match.AthleteBlueId != blueId)
                    throw new HubException("Trận hoặc VĐV đã thay đổi. Hãy kiểm tra lịch.");
                match.CourtId = courtId;
                match.TrangThai = "dang_thi";
                next = InitialMatch(match, await _db.CourtSettings.FindAsync(courtId));
            }
            if (current != null)
            {
                current.CourtId = null;
                current.TrangThai = "cho_thi";
                await _db.MatchLiveSnapshots.Where(s => s.Id == current.Id).ExecuteDeleteAsync();
            }
            if (next != null) await LuuSnapshotAsync(next);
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
            ["tenNoiDung"] = match.Event!.Ten,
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
            await PersistMatchUpdate(courtId, initial);
            await Clients.Group(GroupName(courtId)).SendAsync("MatchStateUpdated", courtId, initial);
        });
    }

    private void EnsureAssignedCourt(string courtId)
    {
        var assigned = Context.User?.FindFirst("courtId")?.Value;
        if (!string.IsNullOrEmpty(assigned) && assigned != courtId)
            throw new HubException("Tài khoản thư ký được phân công cho sân khác.");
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

    // Một mã cho mỗi quãng đồng hồ chạy liên tục. Khi phục hồi từ SQLite,
    // bắt đầu một phiên chấm mới, kể cả với snapshot từ phiên bản cũ.
    private static void SetPressSession(JsonObject next, JsonNode? previous)
    {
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

    private async Task PersistMatchUpdate(string courtId, JsonObject next)
    {
        SetPressSession(next, _store.GetMatchState(courtId));
        next["capNhatLuc"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await LuuSnapshotAsync(next);
        _store.SetMatchState(courtId, next);
    }

    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public Task PatchMatchState(string courtId, string matchId, string? runId, JsonObject changes,
        JsonObject expected, string? scoreAction) => _store.WithCourtLockAsync(courtId, async () =>
        {
            var next = CopyCurrentMatch(courtId, matchId, runId);
            foreach (var field in expected)
                if (!JsonNode.DeepEquals(next[field.Key], field.Value))
                    throw new HubException("Trạng thái sân vừa thay đổi.");
            foreach (var field in changes)
            {
                if (field.Key is "matchId" or "courtId" or "matchRunId" or "pressSessionId" or "diemChinhThucDo" or "diemChinhThucXanh")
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
                case "penaltyDo":
                case "penaltyXanh":
                    var key = scoreAction == "penaltyDo" ? "diemChinhThucDo" : "diemChinhThucXanh";
                    next[key] = (next[key]?.GetValue<int>() ?? 0) - 2;
                    break;
                case null: break;
                default: throw new HubException("Thao tác điểm không hợp lệ.");
            }
            await PersistMatchUpdate(courtId, next);
            await Clients.Group(GroupName(courtId)).SendAsync("MatchStateUpdated", courtId, next);
        });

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

    public async Task<string> GhiLogDieuChinhDiem(string courtId, string noiDung, string? matchTimeLabel = null)
    {
        var log = _store.AddLog(courtId, noiDung, matchTimeLabel: matchTimeLabel);
        await Clients.Group(GroupName(courtId)).SendAsync("LogEntryAdded", courtId, log);

        try
        {
            await LuuLogEntryAsync(courtId, log);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lưu nhật ký thất bại cho sân {CourtId} (GhiLogDieuChinhDiem)", courtId);
        }

        return log.Id;
    }

    // Hoàn tác điều chỉnh điểm tay — xoá HẲN dòng log gốc (không thêm
    // dòng "hoàn tác" mới), để log trông như chưa từng có thao tác đó,
    // đúng yêu cầu. Im lặng bỏ qua nếu Id không còn tồn tại (VD log đã
    // bị dọn do quá 300 dòng, hoặc trận đã reset) — không có gì để báo
    // lỗi, phía điểm số vẫn đã tự lùi lại đúng rồi (frontend tự xử lý
    // riêng phần đó, không phụ thuộc kết quả gọi này).
    public async Task XoaLogDieuChinhDiem(string courtId, string id)
    {
        if (_store.RemoveLog(courtId, id))
        {
            await Clients.Group(GroupName(courtId)).SendAsync("LogEntryRemoved", courtId, id);

            // Xoá luôn bản đã lưu DB — "hoàn tác" nghĩa là coi như thao
            // tác đó CHƯA TỪNG xảy ra, không nên còn sót lại trong nhật
            // ký lúc "Xem lại trận đã kết thúc" sau này.
            try
            {
                if (Guid.TryParse(id, out var logId))
                {
                    var record = await _db.MatchLogEntries.FindAsync(logId);
                    if (record != null)
                    {
                        _db.MatchLogEntries.Remove(record);
                        await _db.SaveChangesAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Xoá nhật ký đã lưu thất bại cho sân {CourtId}, dòng {Id} (XoaLogDieuChinhDiem)", courtId, id);
            }
        }
    }

    // xoaLuuTru: mặc định true (giữ nguyên hành vi cũ — "Bỏ, cho sân
    // nghỉ" hoặc "Đấu lại từ đầu" thì xoá hẳn, không có gì đáng xem lại
    // từ 1 lượt bị bỏ dở/làm lại). Truyền false khi trận THẬT SỰ đã kết
    // thúc bình thường (BTK bấm "Xác nhận, qua trận tiếp theo") — GIỮ
    // LẠI bản lưu để tính năng "Xem lại trận đã kết thúc" còn dữ liệu
    // mà đọc, dù RAM của sân đó đã được dọn sạch để nhường cho trận kế
    // tiếp.
    public async Task ClearMatchState(string courtId, bool xoaLuuTru = true)
    {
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
    public async Task PublishQuyenState(string courtId, JsonElement quyenState)
    {
        var node = JsonNode.Parse(quyenState.GetRawText());
        if (node == null) return;

        await _store.WithCourtLockAsync(courtId, async () =>
        {
            if (_store.GetMatchState(courtId) != null || (string?)node["courtId"] != courtId)
                throw new HubException("Trạng thái sân đã thay đổi.");
            await using var tx = await _db.Database.BeginTransactionAsync();
            if (!Guid.TryParse((string?)node["eventId"], out var eventId))
                throw new HubException("Thiếu nội dung thi.");
            Guid? athlete = Guid.TryParse((string?)node["athleteId"], out var a) ? a : null;
            Guid? team = Guid.TryParse((string?)node["teamId"], out var t) ? t : null;
            var order = await _db.PerformanceOrders.FirstOrDefaultAsync(o =>
                o.EventId == eventId && o.AthleteId == athlete && o.TeamId == team);
            if (order == null || (node["orderId"] != null &&
                (!Guid.TryParse((string?)node["orderId"], out var orderId) || orderId != order.Id)))
                throw new HubException("Thứ tự thi đã thay đổi. Hãy tải lại danh sách.");
            if (team.HasValue && order.RosterJson == null && (string?)node["trangThai"] != "cho_bat_dau")
            {
                var roster = await _db.Athletes.Where(x => x.TeamId == team &&
                    x.Registrations.Any(r => r.EventId == eventId)).OrderBy(x => x.HoTen).ThenBy(x => x.Id)
                    .Select(x => new { hoTen = x.HoTen, namSinh = x.NamSinh }).ToListAsync();
                order.RosterJson = JsonSerializer.Serialize(roster);
            }
            await LuuQuyenSnapshotAsync(node);
            await tx.CommitAsync();
            _store.SetQuyenState(courtId, node);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("QuyenStateUpdated", courtId, quyenState);
        });
    }

    public async Task ClearQuyenState(string courtId)
    {
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            await _db.QuyenLiveSnapshots.Where(q => q.CourtId == courtId).ExecuteDeleteAsync();
            _store.ClearQuyenState(courtId);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("QuyenStateCleared", courtId);
        });
    }

    // Tab Bàn thư ký đang mở cho sân này ("doi_khang"/"quyen"/null) — quyết
    // định màn hình trọng tài hiện gì, KHÔNG suy ra từ việc có dữ liệu sống
    // hay không (dữ liệu có thể chưa kịp tạo dù đã chọn đúng tab).
    public async Task SetActiveMode(string courtId, string? mode)
    {
        _store.SetActiveMode(courtId, mode);
        await Clients.Group(GroupName(courtId)).SendAsync("ActiveModeUpdated", courtId, mode);
    }

    // BTC bấm "X" gỡ trận/lượt đang chờ ở ĐÚNG 1 bên (doi_khang hoặc
    // quyen) tại 1 sân — dọn sạch trạng thái sống của đúng bên đó và tạm
    // ngưng tự động nhận trận/lượt kế tiếp CHO ĐÚNG bên đó, bên còn lại
    // không bị đụng tới. Bắt đầu thủ công 1 trận/lượt mới (bên tương ứng)
    // sẽ tự tắt lại cờ này — xem chỗ gọi ở BanThuKy.tsx.
    public async Task SetCourtResting(string courtId, string mode, bool dangNghi)
    {
        if (mode != "doi_khang" && mode != "quyen") return;
        if (mode == "doi_khang")
        {
            if (dangNghi)
            {
                await ClearMatchState(courtId);
                // ClearMatchState broadcast cho OthersInGroup vì các flow cũ
                // thường tự clear optimistic ở caller. Riêng SetCourtResting
                // là command authoritative duy nhất nên caller cũng phải nhận clear.
                await Clients.Caller.SendAsync("MatchStateCleared", courtId);
            }
        }
        else
        {
            if (dangNghi)
            {
                await ClearQuyenState(courtId);
                await Clients.Caller.SendAsync("QuyenStateCleared", courtId);
            }
        }
        if (mode == "doi_khang") _store.SetDangNghiDoiKhang(courtId, dangNghi);
        else _store.SetDangNghiQuyen(courtId, dangNghi);
        await Clients.Group(GroupName(courtId)).SendAsync("CourtRestingUpdated", courtId, mode, dangNghi);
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

    internal static string GroupName(string courtId) => $"court-{courtId}";
}
