using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Đưa kết quả của một trận lên vòng sau, hoặc rút lại khi sửa kết quả. Gọi trong giao dịch, chưa lưu.
// Trận không có người thắng để lại suất trống. Trận sau chỉ còn một VĐV thì VĐV đó thắng luôn,
// không còn ai thì trận sau cũng không có người thắng, và cứ thế tới chung kết.
internal static class BracketAdvance
{
    internal const string BothOut = "hai_ben_bi_loai";
    internal const string NoOpponent = "khong_co_doi_thu";
    private const string BadLink = "Liên kết sang vòng kế tiếp không hợp lệ.";

    internal static async Task<string?> AdvanceAsync(this ApplicationDbContext db, Match match)
    {
        if (match.NextMatchId is not Guid nextId) return null;
        var next = await db.Matches.FindAsync(nextId);
        if (!IsSuccessor(match, next)) return BadLink;
        var occupant = Slot(match, next);
        if (occupant != match.NguoiThangId)
        {
            if (occupant.HasValue || next.TrangThai != "cho_thi")
                return "Ô thi đấu vòng kế tiếp đã thay đổi. Hãy kiểm tra sơ đồ.";
            SetSlot(match, next, match.NguoiThangId);
        }
        if (next.TrangThai != "cho_thi" || next.AthleteRedId.HasValue && next.AthleteBlueId.HasValue) return null;

        // Suất trống mà trận trước chưa xong thì vẫn phải chờ người thắng của trận đó.
        var feeders = await db.Matches.Where(m => m.NextMatchId == next.Id).ToListAsync();
        bool Known(string slot, Guid? athlete) => athlete.HasValue || feeders.Any(m =>
            m.NextMatchSlot == slot && m.TrangThai == "da_hoan_thanh" && m.NguoiThangId == null);
        if (!Known("do", next.AthleteRedId) || !Known("xanh", next.AthleteBlueId)) return null;

        next.TrangThai = "da_hoan_thanh";
        next.NguoiThangId = next.AthleteRedId ?? next.AthleteBlueId;
        next.LyDoKetThuc = NoOpponent;
        next.CourtId = null;
        return await db.AdvanceAsync(next);
    }

    internal static async Task<string?> RetractAsync(this ApplicationDbContext db, Match match)
    {
        if (match.NextMatchId is not Guid nextId) return null;
        var next = await db.Matches.FindAsync(nextId);
        if (!IsSuccessor(match, next)) return BadLink;
        if (next.LyDoKetThuc == NoOpponent)
        {
            if (await db.RetractAsync(next) is string error) return error;
            next.TrangThai = "cho_thi";
            next.NguoiThangId = null;
            next.LyDoKetThuc = null;
        }
        if (next.TrangThai != "cho_thi")
            return "Vòng kế tiếp đã bắt đầu. Không thể đổi người thi đấu. Hãy xử lý vòng sau trước.";
        var occupant = Slot(match, next);
        if (occupant.HasValue && occupant != match.NguoiThangId)
            return "Suất vào vòng sau đang thuộc một VĐV khác. Hãy kiểm tra sơ đồ.";
        SetSlot(match, next, null);
        return null;
    }

    // Người đang giữ suất mà trận này đưa lên vòng sau.
    internal static async Task<Guid?> NextOccupantAsync(this ApplicationDbContext db, Match match) =>
        await db.Matches.FindAsync(match.NextMatchId) is Match next && IsSuccessor(match, next) ? Slot(match, next) : null;

    private static Guid? Slot(Match match, Match next) =>
        match.NextMatchSlot == "do" ? next.AthleteRedId : next.AthleteBlueId;

    private static void SetSlot(Match match, Match next, Guid? athlete)
    {
        if (match.NextMatchSlot == "do") next.AthleteRedId = athlete;
        else next.AthleteBlueId = athlete;
    }

    private static bool IsSuccessor(Match match, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Match? next) =>
        next != null && next.Id != match.Id && next.EventId == match.EventId
        && match.NextMatchSlot is "do" or "xanh";
}
