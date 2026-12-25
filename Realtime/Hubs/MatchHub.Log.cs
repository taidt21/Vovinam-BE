using Microsoft.AspNetCore.SignalR;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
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
}
