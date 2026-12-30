using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.DTOs;
using VovinamApi.Hubs;
using VovinamApi.Models;
using VovinamApi.Services.Results;

namespace VovinamApi.Services;

public sealed class QuyenScoreService(ApplicationDbContext db, IHubContext<MatchHub> hub, LiveCourtStateStore courts)
{
    internal async Task<IEnumerable<QuyenJudgeScoreDto>> GetAll()
    {
        var scores = await db.QuyenJudgeScores.AsNoTracking().ToListAsync();
        return ResultMappings.LatestScores(scores);
    }

    internal sealed record LockedScore(Guid EventId, Guid? AthleteId, Guid? TeamId, string GiamKhaoId, decimal Diem);
    internal sealed record PublicScore(string GiamKhaoId, decimal? Diem);
    internal sealed record PublicView(bool Locked, IEnumerable<PublicScore> Scores);
    internal sealed record JudgeView(bool Locked, QuyenJudgeScoreDto? Score);

    internal async Task<IEnumerable<LockedScore>> GetLockedResults()
    {
        var scores = await db.QuyenJudgeScores.AsNoTracking()
            .Where(s => db.QuyenScoreLocks.Any(l => l.EventId == s.EventId
                && l.AthleteId == s.AthleteId && l.TeamId == s.TeamId))
            .ToListAsync();
        return ResultMappings.LatestScores(scores).Select(s => new LockedScore(
            s.EventId, s.AthleteId, s.TeamId, s.GiamKhaoId, s.Diem));
    }

    internal async Task<PublicView> GetPublic(Guid eventId, Guid? athleteId, Guid? teamId)
    {
        // Cùng một snapshot để trạng thái khóa khớp với các phiếu trả về.
        await using var tx = await db.BeginSnapshotAsync();
        var locked = await db.QuyenScoreLocks.AnyAsync(l =>
            l.EventId == eventId && l.AthleteId == athleteId && l.TeamId == teamId);
        var rows = await db.QuyenJudgeScores.AsNoTracking()
            .Where(s => s.EventId == eventId && s.AthleteId == athleteId && s.TeamId == teamId)
            .OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id)
            .Select(s => new PublicScore(s.GiamKhaoId, locked ? (decimal?)s.Diem : null))
            .ToListAsync();
        await tx.CommitAsync();
        return new PublicView(locked, rows.Where(s => !string.IsNullOrWhiteSpace(s.GiamKhaoId))
            .DistinctBy(s => s.GiamKhaoId));
    }

    internal async Task<JudgeView> GetJudge(Guid eventId, Guid? athleteId,
        Guid? teamId, string giamKhaoId)
    {
        // Đọc khóa và phiếu của đúng giám định tại cùng một thời điểm.
        await using var tx = await db.BeginSnapshotAsync();
        var locked = await db.QuyenScoreLocks.AnyAsync(l =>
            l.EventId == eventId && l.AthleteId == athleteId && l.TeamId == teamId);
        var score = await db.QuyenJudgeScores.AsNoTracking().Where(s => s.EventId == eventId
            && s.AthleteId == athleteId && s.TeamId == teamId && s.GiamKhaoId == giamKhaoId)
            .OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id).FirstOrDefaultAsync();
        await tx.CommitAsync();
        return new JudgeView(locked, score == null ? null : ResultMappings.ToDto(score));
    }

    private Task NotifyChanged(Guid eventId, Guid? athleteId, Guid? teamId, string kind = "score", string? giamKhaoId = null) =>
        hub.Clients.All.SendAsync("QuyenScoresChanged", new { eventId, athleteId, teamId, kind, giamKhaoId });

    internal async Task<CommandResult<QuyenJudgeScoreDto>> Upsert(QuyenJudgeScoreUpsertDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.GiamKhaoId))
            return CommandResult<QuyenJudgeScoreDto>.Invalid("Thiếu mã giám định.");
        await using var tx = await db.BeginCompetitionChangeAsync();
        if (string.IsNullOrWhiteSpace(dto.CourtId)) return CommandResult<QuyenJudgeScoreDto>.Invalid("Thiếu mã sân của lượt thi.");
        var snapshot = await db.QuyenLiveSnapshots.FindAsync(dto.CourtId);
        var live = snapshot?.ReadPerformance(dto.EventId, dto.AthleteId, dto.TeamId);
        var error = QuyenScoreRules.CheckTurn(live, dto, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (error != null) return CommandResult<QuyenJudgeScoreDto>.Conflict(error);
        var daKhoa = await db.QuyenScoreLocks.AnyAsync(l =>
            l.EventId == dto.EventId && l.AthleteId == dto.AthleteId && l.TeamId == dto.TeamId);
        if (daKhoa)
            return CommandResult<QuyenJudgeScoreDto>.Conflict("Điểm của lượt này đã bị Bàn thư ký khoá, không thể gửi/sửa thêm.");

        var existing = await db.QuyenJudgeScores.Where(s =>
            s.EventId == dto.EventId &&
            s.AthleteId == dto.AthleteId &&
            s.TeamId == dto.TeamId &&
            s.GiamKhaoId == dto.GiamKhaoId)
            .OrderByDescending(s => s.CapNhatLuc).ThenByDescending(s => s.Id).FirstOrDefaultAsync();

        if (existing != null)
        {
            existing.Diem = dto.Diem;
            existing.TenGiamKhao = dto.TenGiamKhao;
            existing.ChiTietJson = dto.ChiTietJson;
            existing.CapNhatLuc = DateTime.UtcNow;
        }
        else
        {
            existing = new QuyenJudgeScore
            {
                Id = Guid.NewGuid(),
                EventId = dto.EventId,
                AthleteId = dto.AthleteId,
                TeamId = dto.TeamId,
                GiamKhaoId = dto.GiamKhaoId,
                TenGiamKhao = dto.TenGiamKhao,
                Diem = dto.Diem,
                ChiTietJson = dto.ChiTietJson,
                CapNhatLuc = DateTime.UtcNow,
            };
            db.QuyenJudgeScores.Add(existing);
        }

        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await NotifyChanged(dto.EventId, dto.AthleteId, dto.TeamId, giamKhaoId: dto.GiamKhaoId);
        return CommandResult<QuyenJudgeScoreDto>.Success(ResultMappings.ToDto(existing));
    }

    internal async Task<IEnumerable<QuyenScoreLockDto>> GetLocks()
    {
        var locks = await db.QuyenScoreLocks.ToListAsync();
        return locks.Select(l => new QuyenScoreLockDto
        {
            EventId = l.EventId,
            AthleteId = l.AthleteId,
            TeamId = l.TeamId,
        });
    }

    internal async Task<CommandResult<bool>> Lock(QuyenScoreLockDto dto)
    {
        await using var tx = await db.BeginCompetitionChangeAsync();
        var removed = 0;
        var existing = await db.QuyenScoreLocks.FirstOrDefaultAsync(l =>
            l.EventId == dto.EventId && l.AthleteId == dto.AthleteId && l.TeamId == dto.TeamId);
        if (existing == null)
        {
            var scores = await db.QuyenJudgeScores.Where(s => s.EventId == dto.EventId
                && s.AthleteId == dto.AthleteId && s.TeamId == dto.TeamId).ToListAsync();
            var turns = await db.QuyenLiveSnapshots.AsNoTracking().ToListAsync();
            var turn = turns.Find(q => q.ReadPerformance(dto.EventId, dto.AthleteId, dto.TeamId) != null);
            if (turn != null)
            {
                // Chỉ tính 5 người đang ngồi vị trí 1-5. Phiếu của người đã được thay chỉ bị bỏ
                // khi đã đủ 5 phiếu, nên xếp nhầm người vẫn đổi lại được mà không mất điểm.
                var panel = courts.Rules.Current.Judges.Where(j => j.Value.Court == turn.CourtId)
                    .ToDictionary(j => j.Key, j => j.Value.Position);
                var valid = scores.Where(s => Guid.TryParse(s.GiamKhaoId, out var id)
                    && panel.GetValueOrDefault(id) is >= 1 and <= 5).ToList();
                var scored = valid.Select(s => panel[Guid.Parse(s.GiamKhaoId)]).ToHashSet();
                var missing = Enumerable.Range(1, 5).Where(position => !scored.Contains(position)).ToList();
                if (missing.Count > 0)
                    return CommandResult<bool>.Conflict("Chưa đủ điểm của 5 giám định đang ngồi sân. " +
                        $"Còn thiếu Giám định {string.Join(", ", missing)}.");
                var extra = scores.Except(valid).ToList();
                db.QuyenJudgeScores.RemoveRange(extra);
                removed = extra.Count;
            }
            else if (scores.Where(s => !string.IsNullOrWhiteSpace(s.GiamKhaoId))
                         .Select(s => s.GiamKhaoId).Distinct().Count() != 5)
                return CommandResult<bool>.Conflict("Cần đủ điểm của đúng 5 giám định để khoá.");
            db.QuyenScoreLocks.Add(new QuyenScoreLock
            {
                Id = Guid.NewGuid(),
                EventId = dto.EventId,
                AthleteId = dto.AthleteId,
                TeamId = dto.TeamId,
                KhoaLuc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await tx.CommitAsync();
        if (removed > 0) await NotifyChanged(dto.EventId, dto.AthleteId, dto.TeamId);
        if (existing == null) await NotifyChanged(dto.EventId, dto.AthleteId, dto.TeamId, "lock");
        return CommandResult<bool>.Success(existing == null);
    }

    // Lượt đã xác nhận xong mà mất khóa thì VĐV biến mất khỏi bảng xếp hạng nhưng lịch vẫn ghi là xong.
    // Vì vậy mở khóa cũng bỏ luôn dấu hoàn thành, và chỉ được làm khi lượt còn trên sân để chốt lại.
    internal async Task<CommandResult<bool>> Unlock(
        Guid eventId, Guid? athleteId, Guid? teamId)
    {
        await using var tx = await db.BeginCompetitionChangeAsync();
        var done = await db.QuyenLuotHoanThanhs.FirstOrDefaultAsync(x => x.EventId == eventId
            && x.AthleteId == athleteId && x.TeamId == teamId && x.LyDo == "hoan_thanh");
        if (done != null)
        {
            var turns = await db.QuyenLiveSnapshots.AsNoTracking().ToListAsync();
            if (!turns.Any(q => q.ReadPerformance(eventId, athleteId, teamId) != null))
                return CommandResult<bool>.Conflict("Lượt này đã hoàn thành và không còn trên sân nên không mở khóa điểm được.");
            db.QuyenLuotHoanThanhs.Remove(done);
            await db.SaveChangesAsync();
        }
        var removed = await db.QuyenScoreLocks.Where(l => l.EventId == eventId
            && l.AthleteId == athleteId && l.TeamId == teamId).ExecuteDeleteAsync();
        await tx.CommitAsync();
        if (done != null)
        {
            // Bảng tổng kết đang chiếu không còn đúng.
            foreach (var (courtId, revision) in courts.ClearSummariesForEvent(eventId))
                await hub.Clients.Group(MatchHub.GroupName(courtId)).SendAsync("EventSummaryCleared", courtId, revision);
            await hub.Clients.All.SendAsync("QuyenTurnsChanged");
        }
        if (removed > 0) await NotifyChanged(eventId, athleteId, teamId, "lock");
        return CommandResult<bool>.Success(removed > 0);
    }

    internal async Task<CommandResult<bool>> DeleteForPerformance(
        Guid eventId, Guid? athleteId, Guid? teamId)
    {
        await using var tx = await db.BeginCompetitionChangeAsync();
        if (await db.QuyenLuotHoanThanhs.AnyAsync(x => x.EventId == eventId && x.AthleteId == athleteId && x.TeamId == teamId)
            || await db.QuyenScoreLocks.AnyAsync(x => x.EventId == eventId && x.AthleteId == athleteId && x.TeamId == teamId))
            return CommandResult<bool>.Conflict("Lượt này đã khóa điểm hoặc đã hoàn thành. Dùng \"Cho thi lại từ đầu\" nếu muốn chấm lại.");
        var scores = await db.QuyenJudgeScores.Where(s =>
            s.EventId == eventId && s.AthleteId == athleteId && s.TeamId == teamId).ToListAsync();
        db.QuyenJudgeScores.RemoveRange(scores);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        if (scores.Count > 0) await NotifyChanged(eventId, athleteId, teamId);
        return CommandResult<bool>.Success(scores.Count > 0);
    }
}
