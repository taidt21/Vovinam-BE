using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;

namespace VovinamApi.Services;

// Mọi thay đổi ảnh hưởng đến kết quả đều được báo cho tất cả màn hình qua đây, nên chỉ cần nghe ở một chỗ.
public sealed class ResultChangeListener(ILogger<DefaultHubLifetimeManager<MatchHub>> logger, WebResultsPublisher publisher)
    : DefaultHubLifetimeManager<MatchHub>(logger)
{
    private static readonly HashSet<string> Watched =
    [
        "MatchesChanged", "PerformanceOrdersChanged", "QuyenScoresChanged", "QuyenTurnsChanged",
        "AthletesChanged", "TeamsChanged", "EventsChanged", "TournamentChanged", "TournamentReset",
    ];

    public override Task SendAllAsync(string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        if (Watched.Contains(methodName)) publisher.Changed();
        return base.SendAllAsync(methodName, args, cancellationToken);
    }
}
