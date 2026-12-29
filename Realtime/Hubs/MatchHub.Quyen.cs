using Microsoft.AspNetCore.SignalR;
using VovinamApi.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;
using VovinamApi.Services;

namespace VovinamApi.Hubs;

public partial class MatchHub
{
    // Đối chiếu cả lượt và phiên bản mà máy thư ký đang nhìn thấy.
    private static bool SameTurn(JsonNode? live, JsonNode? expected) =>
        live != null && expected != null && (long?)live["capNhatLuc"] is long version
        && version == (long?)expected["capNhatLuc"]
        && (string?)live["eventId"] == (string?)expected["eventId"]
        && (string?)live["athleteId"] == (string?)expected["athleteId"]
        && (string?)live["teamId"] == (string?)expected["teamId"]
        && (string?)live["orderId"] == (string?)expected["orderId"];

    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task PublishQuyenState(string courtId, JsonElement quyenState)
    {
        var receivedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        EnsureAssignedCourt(courtId);
        if (JsonNode.Parse(quyenState.GetRawText()) is not JsonObject node)
            throw new HubException("Thiếu dữ liệu lượt thi.");
        var expected = node["expected"];
        node.Remove("expected");

        await _store.WithCourtLockAsync(courtId, async () =>
        {
            if (_store.GetMatchState(courtId) != null || (string?)node["courtId"] != courtId)
                throw new HubException("Trạng thái sân đã thay đổi.");
            await using var tx = await _db.BeginCompetitionChangeAsync();
            if (!Guid.TryParse((string?)node["eventId"], out var eventId))
                throw new HubException("Thiếu nội dung thi.");
            Guid? athlete = Guid.TryParse((string?)node["athleteId"], out var a) ? a : null;
            Guid? team = Guid.TryParse((string?)node["teamId"], out var t) ? t : null;
            var order = await _db.PerformanceOrders.FirstOrDefaultAsync(o =>
                o.EventId == eventId && o.AthleteId == athlete && o.TeamId == team);
            if (order == null || (node["orderId"] != null &&
                (!Guid.TryParse((string?)node["orderId"], out var orderId) || orderId != order.Id)))
                throw new HubException("Thứ tự thi đã thay đổi. Hãy tải lại danh sách.");
            var current = await _db.QuyenLiveSnapshots.FindAsync(courtId);
            var live = current == null ? null : JsonNode.Parse(current.StateJson);
            var before = (string?)live?["trangThai"];
            var after = (string?)node["trangThai"];
            var opening = after == "cho_bat_dau";
            if (live == null ? expected != null : !SameTurn(live, expected))
                throw new HubException("Máy khác đã thay đổi lượt thi. Vui lòng kiểm tra lại sân.");

            if (opening)
            {
                await EnsureCourtExistsAsync(courtId);
                if (live != null && (before != "cho_bat_dau" || live["replayOf"] != null))
                    throw new HubException("Hãy hoàn tất lượt hiện tại trước khi đổi lượt.");
                if (await _db.QuyenLuotHoanThanhs.AnyAsync(x => x.EventId == eventId
                    && x.AthleteId == athlete && x.TeamId == team))
                    throw new HubException("Lượt thi đã hoàn tất.");
                var others = await _db.QuyenLiveSnapshots.AsNoTracking().Where(q => q.CourtId != courtId).ToListAsync();
                if (others.Any(q => q.ReadPerformance(eventId, athlete, team) != null))
                    throw new HubException("Lượt này đang ở sân khác.");
                if (await _db.Matches.AnyAsync(m => m.CourtId == courtId && m.TrangThai == "dang_thi"))
                    throw new HubException("Sân đang có trận đối kháng.");
            }
            else
            {
                var allowed = (before, after) switch
                {
                    ("cho_bat_dau", "dang_thi" or "da_ket_thuc") => true,
                    ("dang_thi", "tam_dung" or "da_ket_thuc") => true,
                    ("tam_dung", "dang_thi" or "da_ket_thuc") => true,
                    _ => false
                };
                if (!allowed || current?.ReadPerformance(eventId, athlete, team) == null
                    || (long?)node["replayOf"] != (long?)live?["replayOf"])
                    throw new HubException("Trạng thái lượt thi đã thay đổi.");
            }

            if (opening || after == "dang_thi")
            {
                var performers = await AthleteAvailability.PerformersAsync(_db, eventId, athlete, team);
                if (await AthleteAvailability.FindConflictAsync(_db, courtId, performers) is string conflict)
                    throw new HubException(conflict);
            }

            QuyenClock.Apply(node, live, receivedAt);
            node["orderId"] = order.Id.ToString();
            node["capNhatLuc"] = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ((long?)live?["capNhatLuc"] ?? 0) + 1);
            if (team.HasValue && order.RosterJson == null && !opening)
            {
                var roster = await _db.Athletes.Where(x => x.TeamId == team &&
                    x.Registrations.Any(r => r.EventId == eventId)).OrderBy(x => x.HoTen).ThenBy(x => x.Id)
                    .Select(x => new { hoTen = x.HoTen, namSinh = x.NamSinh }).ToListAsync();
                order.RosterJson = JsonSerializer.Serialize(roster);
            }
            await CourtSnapshots.SaveQuyenAsync(_db, node);
            await tx.CommitAsync();
            _store.SetQuyenState(courtId, node);
            var group = Clients.Group(GroupName(courtId));
            _store.SetActiveMode(courtId, "quyen");
            _store.SetDangNghiQuyen(courtId, false);
            await group.SendAsync("QuyenStateUpdated", courtId, node);
            if (opening)
            {
                await group.SendAsync("ActiveModeUpdated", courtId, "quyen");
                await group.SendAsync("CourtRestingUpdated", courtId, "quyen", false);
            }
        });
    }

    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Admin,BanThuKy")]
    public async Task RestWaitingQuyen(string courtId, JsonElement expected)
    {
        EnsureAssignedCourt(courtId);
        await _store.WithCourtLockAsync(courtId, async () =>
        {
            var snapshot = await _db.QuyenLiveSnapshots.FindAsync(courtId);
            var live = snapshot == null ? null : JsonNode.Parse(snapshot.StateJson);
            if (snapshot == null || (string?)live?["trangThai"] != "cho_bat_dau"
                || !SameTurn(live, JsonNode.Parse(expected.GetRawText())))
                throw new HubException("Lượt chờ đã thay đổi hoặc đã bắt đầu.");
            _db.QuyenLiveSnapshots.Remove(snapshot);
            await _db.SaveChangesAsync();
            _store.SetDangNghiQuyen(courtId, true);
            _store.ClearQuyenState(courtId);
            var group = Clients.Group(GroupName(courtId));
            await group.SendAsync("CourtRestingUpdated", courtId, "quyen", true);
            await group.SendAsync("QuyenStateCleared", courtId);
        });
    }
}
