using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;

namespace VovinamApi.Services;

// Khóa điểm, xóa điểm và dấu hoàn thành không lưu sân. Sân được xác định theo lượt đang mở.
internal static class QuyenCourtAccess
{
    internal const string Denied = "Lượt này không diễn ra trên sân của bạn. Chỉ thư ký sân đang mở lượt hoặc Admin được thao tác.";

    internal static async Task<bool> IsPerformingOnCourtAsync(this ApplicationDbContext db, string courtId,
        Guid eventId, Guid? athleteId, Guid? teamId)
    {
        var live = await db.QuyenLiveSnapshots.AsNoTracking().FirstOrDefaultAsync(q => q.CourtId == courtId);
        return live?.ReadPerformance(eventId, athleteId, teamId) != null;
    }
}
