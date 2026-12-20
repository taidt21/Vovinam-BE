using Microsoft.AspNetCore.SignalR;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    // Lưu nhật ký ngay khi phát sinh để có thể đọc lại sau khi khởi động lại máy chủ.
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

    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task<string> GhiLogDieuChinhDiem(string courtId, string noiDung, string? matchTimeLabel = null)
    {
        EnsureAssignedCourt(courtId);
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
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task XoaLogDieuChinhDiem(string courtId, string id)
    {
        EnsureAssignedCourt(courtId);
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
}
