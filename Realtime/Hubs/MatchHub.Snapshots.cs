using Microsoft.AspNetCore.SignalR;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    private async Task SendCourtSnapshot(string courtId)
    {
        // Thường đã khôi phục từ lúc khởi động. Gọi lại ở đây cho trận vừa được chuyển sang sân này.
        await CourtSnapshots.RestoreAsync(_db, _store, courtId);
        await Clients.Caller.SendAsync("CourtSnapshot", courtId, _store.GetSnapshot(courtId));
    }
}
