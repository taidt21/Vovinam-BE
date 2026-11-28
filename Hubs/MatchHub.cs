using Microsoft.AspNetCore.SignalR;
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

        _db.MatchLogEntries.Add(new MatchLogEntryRecord
        {
            Id = Guid.Parse(entry.Id),
            MatchId = matchId,
            Luc = entry.Luc,
            NoiDung = entry.NoiDung,
            MatchTimeLabel = entry.MatchTimeLabel,
            GiamDinhId = entry.GiamDinhId,
        });
        await _db.SaveChangesAsync();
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
                    if (node != null) _store.SetMatchState(courtId, node);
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

    public async Task PublishMatchState(string courtId, JsonElement matchState)
    {
        var node = JsonNode.Parse(matchState.GetRawText());
        if (node == null) return;

        await _store.WithCourtLockAsync(courtId, async () =>
        {
            _store.SetMatchState(courtId, node);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("MatchStateUpdated", courtId, matchState);

            try
            {
                await LuuSnapshotAsync(node);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lưu snapshot thất bại cho sân {CourtId} (PublishMatchState)", courtId);
            }
        });
    }

    // Bàn thư ký cộng/trừ điểm tay (khác hẳn PressLight — đó là trọng
    // tài bấm đèn, đồng thuận tự động). Điểm số thật vẫn do FRONTEND tự
    // tính rồi gửi qua PublishMatchState như trước (MatchState là 1 khối
    // JSON chung, không tách riêng field điểm ở backend) — hub method
    // này CHỈ lo phần ghi log, dùng lại đúng LogEntry/LogEntryAdded đã
    // có sẵn cho đèn giám định, để Nhật ký trận đấu hiện đủ MỌI thay đổi
    // điểm ở cùng 1 chỗ, không tách rời nhau.
    //
    // Trả về Id của dòng log vừa tạo — frontend giữ lại Id này (kèm
    // theo mức điểm) trong ngăn xếp hoàn tác của từng bên, để lúc hoàn
    // tác gọi đúng XoaLogDieuChinhDiem xoá lại ĐÚNG dòng này, không phải
    // đoán/xoá đại dòng cuối.
    //
    // matchTimeLabel do CLIENT tự tính sẵn gửi lên (đáng tin hơn hẳn để
    // backend tự đoán lại — client luôn có sẵn state đầy đủ ngay lúc
    // đó, backend thì có thể đang thiếu, VD vừa restart) — xem đúng
    // AddLog để biết cơ chế dự phòng nếu client không gửi.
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

            _store.ClearMatchState(courtId);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("MatchStateCleared", courtId);

            if (matchIdToDelete != null && xoaLuuTru)
            {
                try
                {
                    var snapshot = await _db.MatchLiveSnapshots.FindAsync(matchIdToDelete);
                    if (snapshot != null)
                    {
                        _db.MatchLiveSnapshots.Remove(snapshot);
                        await _db.SaveChangesAsync();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Xoá snapshot thất bại cho trận {MatchId} tại sân {CourtId} (ClearMatchState)", matchIdToDelete, courtId);
                }
            }
        });
    }
    public async Task PublishQuyenState(string courtId, JsonElement quyenState)
    {
        var node = JsonNode.Parse(quyenState.GetRawText());
        if (node == null) return;

        await _store.WithCourtLockAsync(courtId, async () =>
        {
            _store.SetQuyenState(courtId, node);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("QuyenStateUpdated", courtId, quyenState);

            try
            {
                await LuuQuyenSnapshotAsync(node);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lưu snapshot quyền thất bại cho sân {CourtId} (PublishQuyenState)", courtId);
            }
        });
    }

    public async Task ClearQuyenState(string courtId)
    {
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            _store.ClearQuyenState(courtId);
            await Clients.OthersInGroup(GroupName(courtId)).SendAsync("QuyenStateCleared", courtId);

            try
            {
                var snapshot = await _db.QuyenLiveSnapshots.FindAsync(courtId);
                if (snapshot != null)
                {
                    _db.QuyenLiveSnapshots.Remove(snapshot);
                    await _db.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Xoá snapshot quyền thất bại cho sân {CourtId} (ClearQuyenState)", courtId);
            }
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
            _store.SetDangNghiDoiKhang(courtId, dangNghi);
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
            _store.SetDangNghiQuyen(courtId, dangNghi);
            if (dangNghi)
            {
                await ClearQuyenState(courtId);
                await Clients.Caller.SendAsync("QuyenStateCleared", courtId);
            }
        }
        await Clients.Group(GroupName(courtId)).SendAsync("CourtRestingUpdated", courtId, mode, dangNghi);
    }
    // mau: "do" | "xanh". diem: 1 hoặc 2 — đúng 4 nút trên màn trọng tài.
    // tenTrongTai: tên hiển thị (backend không có bảng trọng tài riêng,
    // lấy thẳng tên từ chính thiết bị gửi lên để ghi log dễ đọc).
    // matchTimeLabel: do CLIENT tự tính sẵn gửi lên — xem đúng comment ở
    // GhiLogDieuChinhDiem giải thích lý do không để backend tự đoán lại.
    public async Task PressLight(string courtId, string giamDinhId, string tenTrongTai, string mau, int diem, string? matchTimeLabel = null)
    {
        if (mau != "do" && mau != "xanh") return;
        if (diem != 1 && diem != 2) return;

        // Chặn dự bị bấm điểm — CHỈ tin đúng danh sách CSDL ngay lúc này
        // (không tin thiết bị tự khai mình đang active), vì màn chấm điểm
        // sắp tới sẽ không còn tự đá dự bị về màn chọn lại nữa (họ ở lại
        // đúng màn chấm, chỉ hiện thêm banner "đang dự bị") — không có chốt
        // chặn Ở ĐÂY thì 1 dự bị lỡ tay bấm nhầm sẽ được tính điểm thật.
        if (!Guid.TryParse(giamDinhId, out var giamDinhGuid))
        {
            return;
        }
        var dangActive = await _db.TrongTais.AnyAsync(t =>
            t.Id == giamDinhGuid && t.CourtId == courtId && t.ThuTuGiamDinh != null);
        if (!dangActive)
        {
            await Clients.Caller.SendAsync("PressRejected", "Bạn đang là dự bị (chưa được xếp vị trí giám định) — không thể chấm điểm lúc này.");
            return;
        }

        // Đọc nhanh để kiểm tra trạng thái — CHƯA khoá, chỉ để lọc sớm,
        // tránh tính toán đồng thuận vô ích khi trận rõ ràng chưa/không
        // còn đang thi. Đọc lại LẦN NỮA, ĐÃ khoá, ngay trước khi thật sự
        // ghi điểm bên dưới — xem lý do ở đúng chỗ đó.
        var matchStateChoNhanh = _store.GetMatchState(courtId);
        var trangThai = matchStateChoNhanh?["trangThai"]?.GetValue<string>();
        if (trangThai != "dang_thi")
        {
            await Clients.Caller.SendAsync("PressRejected", "Trận chưa bắt đầu hoặc đang tạm dừng — không tính điểm lúc này.");
            return;
        }

        var remaining = _store.ComputeRemainingSeconds(courtId);
        if (remaining != null && remaining <= 0)
        {
            await Clients.Caller.SendAsync("PressRejected", "Đã hết giờ hiệp đấu — chờ thư ký xác nhận hiệp mới.");
            return;
        }

        var luc = DateTimeOffset.UtcNow;
        var mauLabel = mau == "do" ? "Đỏ" : "Xanh";

        var pressLog = _store.AddLog(courtId, $"{tenTrongTai} bấm {mauLabel} +{diem}", giamDinhId, matchTimeLabel);
        await Clients.OthersInGroup(GroupName(courtId)).SendAsync("LightPressed", courtId, giamDinhId, tenTrongTai, mau, diem, luc);
        await Clients.Group(GroupName(courtId)).SendAsync("LogEntryAdded", courtId, pressLog);

        try
        {
            await LuuLogEntryAsync(courtId, pressLog);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lưu nhật ký thất bại cho sân {CourtId} (PressLight - bấm đèn)", courtId);
        }

        // Đọc cửa sổ đồng thuận hiện hành từ Thiết lập giải mỗi lần bấm —
        // để BTC đổi giữa chừng giải là có hiệu lực ngay từ pha kế tiếp,
        // không cần restart hay đợi cache nào hết hạn.
        var tournament = await _db.Tournaments
            .OrderBy(t => t.Id)
            .FirstOrDefaultAsync();
        var cuaSoGiay = tournament?.CuaSoDongThuanGiay ?? 1.5;

        var result = _store.RegisterPressAndCheckConsensus(courtId, mau, diem, giamDinhId, luc, cuaSoGiay);
        if (result == null) return;

        var (diemThat, soLuong) = result.Value;

        await _store.WithCourtLockAsync(courtId, async () =>
        {
            // Đọc lại state NGAY LÚC NÀY (đã khoá), KHÔNG dùng biến đọc từ
            // trước đó ở trên (matchStateChoNhanh) — quãng thời gian giữa
            // 2 lần đọc có 2 lượt await (kiểm tra dự bị + query cửa sổ
            // đồng thuận), đủ để BTK vừa lúc đó gọi PublishMatchState
            // (điều chỉnh tay/tạm dừng...) chen vào. Nếu vẫn dùng bản đọc
            // cũ, ghi đè lại sẽ làm MẤT đúng thay đổi đó của BTK — dù cực
            // hiếm khi trùng đúng khoảnh khắc, vẫn là lỗi thật, không nên
            // để ngỏ khi đang xử lý điểm số một giải đấu thật.
            var matchState = _store.GetMatchState(courtId);
            if (matchState == null) return;

            var scoreKey = mau == "do" ? "diemChinhThucDo" : "diemChinhThucXanh";
            var current = matchState[scoreKey]?.GetValue<int>() ?? 0;
            matchState[scoreKey] = current + diemThat;
            matchState["capNhatLuc"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _store.SetMatchState(courtId, matchState);

            var scoreLog = _store.AddLog(courtId, $"✓ GHI ĐIỂM: {mauLabel} +{diemThat} ({soLuong}/5 trọng tài đồng thuận)", matchTimeLabel: matchTimeLabel);

            await Clients.Group(GroupName(courtId)).SendAsync("MatchStateUpdated", courtId, matchState);
            await Clients.Group(GroupName(courtId)).SendAsync("ConsensusScored", courtId, mau, diemThat, soLuong, luc);
            await Clients.Group(GroupName(courtId)).SendAsync("LogEntryAdded", courtId, scoreLog);

            try
            {
                await LuuSnapshotAsync(matchState);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lưu snapshot thất bại cho sân {CourtId} sau khi ghi điểm (PressLight)", courtId);
            }

            try
            {
                await LuuLogEntryAsync(courtId, scoreLog);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lưu nhật ký thất bại cho sân {CourtId} (PressLight - ghi điểm)", courtId);
            }
        });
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
