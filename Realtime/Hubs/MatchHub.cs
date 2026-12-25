using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using VovinamApi.Data;
using VovinamApi.Infrastructure;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub : Hub
{
    private readonly LiveCourtStateStore _store;
    private readonly ApplicationDbContext _db;
    private readonly ILogger<MatchHub> _logger;
    private readonly AccountSessions _sessions;

    public MatchHub(LiveCourtStateStore store, ApplicationDbContext db, ILogger<MatchHub> logger,
        AccountSessions sessions)
    {
        _sessions = sessions;
        _store = store;
        _db = db;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        await _sessions.ConnectedAsync(Context, _db);
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _sessions.Disconnected(Context);
        return base.OnDisconnectedAsync(exception);
    }

    public string SyncTournament(string? previousVersion, [FromServices] TournamentResetGate gate)
        => gate.ConfirmConnection(Context, previousVersion);

    public async Task JoinCourt(string courtId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(courtId));

        await _store.WithLiveCourtLockAsync(courtId, () => SendCourtSnapshot(courtId));
    }

    // Tổng kết nội dung là state hiển thị độc lập. Không clear MatchState/
    // QuyenState, không đổi ActiveMode/CourtResting và không đụng auto-next.
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task PublishEventSummary(string courtId, JsonElement summary)
    {
        EnsureAssignedCourt(courtId);
        var node = JsonNode.Parse(summary.GetRawText());
        if (node == null) return;

        var revision = _store.SetEventSummary(courtId, node);
        await Clients.Group(GroupName(courtId))
            .SendAsync("EventSummaryUpdated", courtId, summary, revision);
    }

    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task ClearEventSummary(string courtId)
    {
        EnsureAssignedCourt(courtId);
        if (_store.GetEventSummary(courtId) == null) return;
        var revision = _store.ClearEventSummary(courtId);
        await Clients.Group(GroupName(courtId))
            .SendAsync("EventSummaryCleared", courtId, revision);
    }

    private void EnsureAssignedCourt(string courtId)
    {
        if (!Context.User.CanManageCourt(courtId))
            throw new HubException(CourtAccess.Denied);
    }

    // Tab Bàn thư ký đang mở cho sân này ("doi_khang"/"quyen"/null) — quyết
    // định màn hình trọng tài hiện gì, KHÔNG suy ra từ việc có dữ liệu sống
    // hay không (dữ liệu có thể chưa kịp tạo dù đã chọn đúng tab).
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task SetActiveMode(string courtId, string? mode)
    {
        EnsureAssignedCourt(courtId);
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            if ((mode != "quyen" && _store.GetQuyenState(courtId) != null)
                || (mode != "doi_khang" && _store.GetMatchState(courtId) != null))
                throw new HubException("Sân đang có lượt thi khác.");
            _store.SetActiveMode(courtId, mode);
            await Clients.Group(GroupName(courtId)).SendAsync("ActiveModeUpdated", courtId, mode);
        });
    }

    internal static string GroupName(string courtId) => $"court-{courtId}";
}
