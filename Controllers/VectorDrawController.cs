using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Models;
using VovinamApi.Services;

namespace VovinamApi.Controllers;

[ApiController, Authorize(Roles="Admin"), Route("api/import/vector-draw")]
public sealed class VectorDrawController(ApplicationDbContext db, IHubContext<MatchHub> hub,
    ILogger<VectorDrawController> logger) : ControllerBase
{
    private static Guid Key(Guid tournament, params object[] parts) =>
        new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { tournament, parts })).AsSpan(0,16));
    private static string Hash(object data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    [HttpPost("{actionName}"), RequestSizeLimit(21 * 1024 * 1024)]
    public async Task<IActionResult> Import(string actionName, IFormFile file, [FromForm] Guid tournamentId,
        [FromForm] string? previewToken)
    {
        if (actionName is not ("preview" or "commit")) return NotFound();
        if (file.Length == 0 || file.Length > 20*1024*1024 || !Path.GetExtension(file.FileName).Equals(".xlsx",StringComparison.OrdinalIgnoreCase))
            return BadRequest("Chọn tệp .xlsx tối đa 20 MB.");
        using var bytes = new MemoryStream();
        await file.CopyToAsync(bytes);
        var fileHash = Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
        bytes.Position = 0;
        VectorDrawWorkbook d;
        try { d = VectorDrawWorkbook.Read(bytes); }
        catch (Exception ex) when (ex is not OutOfMemoryException && ex is not OperationCanceledException)
        { logger.LogInformation(ex,"Workbook VECTOR_DRAW_V1 không đọc được"); return BadRequest("Không đọc được cấu trúc workbook .xlsx."); }

        await using var tx = await db.Database.BeginTransactionAsync();
        if (!await db.Tournaments.AnyAsync(t=>t.Id==tournamentId)) return Conflict("Giải đã thay đổi. Mở lại màn hình import.");
        var teams = await db.Teams.ToListAsync();
        var events = await db.Events.ToListAsync();
        var orders = await db.PerformanceOrders.ToListAsync();
        var athletes = await db.Athletes.ToListAsync();
        var regs = await db.Registrations.ToListAsync();
        var busy = (await db.QuyenJudgeScores.Select(x=>x.EventId).Union(db.QuyenScoreLocks.Select(x=>x.EventId))
            .Union(db.QuyenLuotHoanThanhs.Select(x=>x.EventId)).Union(db.QuyenResults.Select(x=>x.EventId)).ToListAsync()).ToHashSet();
        var activeTurns = new List<QuyenLiveSnapshot>();
        foreach (var snapshot in await db.QuyenLiveSnapshots.AsNoTracking().ToListAsync())
        {
            using var state = JsonDocument.Parse(snapshot.StateJson);
            activeTurns.Add(snapshot);
            if (state.RootElement.TryGetProperty("eventId",out var e) && e.TryGetGuid(out var id)) busy.Add(id);
        }
        async Task<bool> Locked(Guid eventId, Guid? athleteId, Guid? teamId) =>
            activeTurns.Any(s=>s.ReadPerformance(eventId,athleteId,teamId)!=null)
            || await db.QuyenJudgeScores.AnyAsync(x=>x.EventId==eventId && x.AthleteId==athleteId && x.TeamId==teamId)
            || await db.QuyenScoreLocks.AnyAsync(x=>x.EventId==eventId && x.AthleteId==athleteId && x.TeamId==teamId)
            || await db.QuyenResults.AnyAsync(x=>x.EventId==eventId && x.AthleteId==athleteId && x.TeamId==teamId)
            || await db.QuyenLuotHoanThanhs.AnyAsync(x=>x.EventId==eventId && x.AthleteId==athleteId && x.TeamId==teamId);

        var mappings = await db.Database.SqlQuery<UnitMapping>($"SELECT Code, TeamId FROM VectorDrawUnits WHERE TournamentId={tournamentId}").ToListAsync();
        var unitIds = new Dictionary<string,Guid>();
        var newMappings = new List<UnitMapping>();
        foreach (var dup in d.Units.Values.GroupBy(u=>u.Name,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()>1))
            d.Errors.Add($"DON_VI: nhiều mã cùng tên {dup.Key}; cần đối chiếu trước khi lưu.");
        foreach (var u in d.Units.Values)
        {
            var mapping = mappings.SingleOrDefault(x=>x.Code==u.Code);
            var found = teams.Where(t=>string.Equals(t.Ten.Trim(),u.Name,StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count>1 || (mapping!=null && found.All(t=>t.Id!=mapping.TeamId)))
            { d.Errors.Add($"DON_VI {u.Code}: mã hoặc tên đơn vị xung đột với dữ liệu giải."); continue; }
            var team = found.FirstOrDefault();
            if (team==null) { team=new Team {Id=Key(tournamentId,"unit",u.Code),Ten=u.Name}; teams.Add(team); db.Teams.Add(team); }
            unitIds[u.Code]=team.Id;
            if (mapping==null) newMappings.Add(new(){Code=u.Code,TeamId=team.Id});
        }
        var previous = new Dictionary<string,string>();
        var removed = new List<string>();
        var status = new Dictionary<string,string>();
        var changes = new List<string>();
        var current = new List<string>();
        // Resolve all identities before modifying orders: unit + registered group + normalized name.
        // Birth year is deliberately not read or used. Preserve the event group.
        var inputMembers = d.Turns.Values.Where(t=>unitIds.ContainsKey(t.UnitCode))
            .SelectMany(t=>t.Members.Select(m=>new { Turn=t, Member=m, Unit=unitIds[t.UnitCode], Event=d.Events[t.EventCode] }))
            .ToList();
        var legacyIds = inputMembers.Select(x=>Key(tournamentId,"member",x.Turn.Code,x.Member.Position)).ToHashSet();
        var sourceOrderIds = inputMembers.Select(x=>Key(tournamentId,"turn",x.Turn.Code)).ToHashSet();
        var resolved = new Dictionary<(Guid Unit,int Group,string Name),Guid>();
        var duplicatesToRemove = new HashSet<Guid>();
        var registrationCleanup = new HashSet<(Guid Athlete,Guid Event)>();
        Guid[] OrderMembers(PerformanceOrder o) => JsonSerializer.Deserialize<Guid[]>(o.MemberIdsJson??"[]")!;
        bool Uses(PerformanceOrder o, Guid aid) => o.AthleteId==aid || OrderMembers(o).Contains(aid);
        async Task<bool> HasProtectedData(Guid aid) =>
            activeTurns.Any(s=>s.StateJson.Contains(aid.ToString(),StringComparison.OrdinalIgnoreCase))
            || await db.Matches.AnyAsync(x=>x.AthleteRedId==aid || x.AthleteBlueId==aid)
            || await db.QuyenJudgeScores.AnyAsync(x=>x.AthleteId==aid)
            || await db.QuyenScoreLocks.AnyAsync(x=>x.AthleteId==aid)
            || await db.QuyenLuotHoanThanhs.AnyAsync(x=>x.AthleteId==aid)
            || await db.QuyenResults.AnyAsync(x=>x.AthleteId==aid);
        foreach (var g in inputMembers.GroupBy(x=>(x.Unit,Group:x.Event.GroupKey,Name:VectorDrawWorkbook.NormalizeName(x.Member.Name))))
        {
            var first=g.First();
            var candidates=athletes.Where(a=>a.TeamId==g.Key.Unit && a.NhomTuoi==g.Key.Group && VectorDrawWorkbook.NormalizeName(a.HoTen)==g.Key.Name)
                .OrderBy(a=>legacyIds.Contains(a.Id)).ThenBy(a=>a.Id).ToList();
            var nonLegacy=candidates.Where(a=>!legacyIds.Contains(a.Id)).ToList();
            var label=$"{d.Units[first.Turn.UnitCode].Name} / nhóm {d.Groups[g.Key.Group].Name} / {first.Member.Name}";
            current.Add(Hash(new {g.Key,Candidates=candidates.Select(a=>new {a.Id,a.HoTen,a.TeamId,a.GioiTinh,a.NhomTuoi,a.DrawGroupName,a.AnhDaiDien,
                Registrations=regs.Where(r=>r.AthleteId==a.Id).Select(r=>r.EventId).OrderBy(v=>v),
                Orders=orders.Where(o=>Uses(o,a.Id)).Select(o=>o.Id).OrderBy(v=>v)})}));
            if (nonLegacy.Count>1)
            { d.Errors.Add($"{label}: có nhiều hồ sơ ngoài import cũ; cần đối chiếu ID trước khi gộp."); continue; }
            var genders=g.Select(x=>x.Event.Gender).Where(x=>x!="hỗn hợp")
                .Select(x=>x=="nam"?GioiTinh.Nam:GioiTinh.Nu)
                .Concat(candidates.Select(a=>a.GioiTinh).Where(x=>x!=GioiTinh.ChuaXacDinh)).Distinct().ToArray();
            if (genders.Length>1)
            { d.Errors.Add($"{label}: xung đột giới tính Nam/Nữ, cần xác minh trước khi gộp."); continue; }
            var athlete=candidates.FirstOrDefault();
            if (athlete==null)
            {
                var aid=Key(tournamentId,"athlete-by-group-v1",g.Key.Unit,g.Key.Group,g.Key.Name);
                if (athletes.Any(a=>a.Id==aid))
                { d.Errors.Add($"{label}: ID hồ sơ xung đột; cần đối chiếu trước khi nhập."); continue; }
                athlete=new Athlete{Id=aid,TeamId=g.Key.Unit,HoTen=first.Member.Name,
                    NhomTuoi=first.Event.GroupKey,DrawGroupName=d.Groups[first.Event.GroupKey].Name,GioiTinh=GioiTinh.ChuaXacDinh};
                athletes.Add(athlete);db.Athletes.Add(athlete);changes.Add($"athlete:{aid}");
            }
            if (genders.Length==1 && athlete.GioiTinh==GioiTinh.ChuaXacDinh)
            { athlete.GioiTinh=genders[0];changes.Add($"athlete:{athlete.Id}"); }
            if (string.IsNullOrWhiteSpace(athlete.DrawGroupName))
            { athlete.DrawGroupName=d.Groups[g.Key.Group].Name;changes.Add($"athlete:{athlete.Id}"); }
            resolved[g.Key]=athlete.Id;
            foreach (var duplicate in candidates.Skip(1))
            {
                // Only collapse profiles proven to originate from the old per-slot import.
                // Never migrate scored/locked/live identities or unrelated registrations silently.
                var references=orders.Where(o=>Uses(o,duplicate.Id)).ToList();
                if (!legacyIds.Contains(duplicate.Id) || references.Any(o=>!sourceOrderIds.Contains(o.Id))
                    || regs.Any(r=>r.AthleteId==duplicate.Id && !references.Any(o=>o.EventId==r.EventId))
                    || await HasProtectedData(duplicate.Id)
                    || (!string.IsNullOrEmpty(duplicate.AnhDaiDien) && duplicate.AnhDaiDien!=athlete.AnhDaiDien))
                { d.Errors.Add($"{label}: hồ sơ trùng {duplicate.Id} có dữ liệu cần giữ; không tự động gộp."); continue; }
                duplicatesToRemove.Add(duplicate.Id);
            }
        }
        if (duplicatesToRemove.Count>0)
            d.Warnings.Add($"Sẽ gộp {duplicatesToRemove.Count} hồ sơ trùng từ import cũ nếu mọi lượt liên quan đều an toàn.");
        foreach (var ev in d.Events.Values)
        {
            var id = Key(tournamentId,"event",ev.Code);
            var groupName = d.Groups[ev.GroupKey].Name;
            var gender = ev.Gender switch {"nam"=>GioiTinhNoiDung.Nam,"nữ"=>GioiTinhNoiDung.Nu,_=>GioiTinhNoiDung.HonHop};
            var form = ev.Team ? HinhThucThi.Doi : HinhThucThi.CaNhan;
            var entity = events.FirstOrDefault(x=>x.Id==id);
            entity ??= events.FirstOrDefault(x => x.DrawEventCode == ev.Code);
            if (entity == null)
            {
                var matches = events.Where(x=>x.DrawEventCode==null && x.Loai==LoaiNoiDung.Quyen && x.NhomTuoi==ev.GroupKey && x.Ten==ev.Name
                    && x.GioiTinh==gender && x.HinhThucThi==form).ToList();
                if (matches.Count > 1 || matches.Any(x=>regs.Any(reg=>reg.EventId==x.Id)
                    || orders.Any(o=>o.EventId==x.Id) || busy.Contains(x.Id)))
                { d.Errors.Add($"{ev.Code}: nội dung trùng với dữ liệu đã đăng ký, đã xếp lịch hoặc đã thi. Hãy đối chiếu trước khi nhập."); continue; }
                entity=matches.SingleOrDefault();
            }
            if (entity==null) {entity=new CompetitionEvent{Id=id}; db.Events.Add(entity);events.Add(entity);}
            id=entity.Id;
            bool eventChanged = entity.Ten!=ev.Name || entity.GioiTinh!=gender || entity.HinhThucThi!=form ||
                entity.NhomTuoi!=ev.GroupKey || entity.DrawGroupName!=groupName || entity.DrawEventCode!=ev.Code;
            if (eventChanged && busy.Contains(id)) d.Errors.Add($"{ev.Code}: nội dung đang thi, đã chấm hoặc đã khóa.");
            if (eventChanged) changes.Add(ev.Code);
            current.Add(Hash(new {id,entity.Ten,entity.GioiTinh,entity.HinhThucThi,entity.NhomTuoi,entity.DrawGroupName}));
            entity.Ten=ev.Name; entity.Loai=LoaiNoiDung.Quyen; entity.GioiTinh=gender; entity.HinhThucThi=form;
            entity.NhomTuoi=ev.GroupKey; entity.DrawGroupName=groupName; entity.DrawEventCode=ev.Code;
            var incoming = d.Turns.Values.Where(t=>t.EventCode==ev.Code).ToList();
            var existing = orders.Where(x=>x.EventId==id).ToList();
            if (existing.Any(x=>x.DrawCode==null))
                d.Errors.Add($"{ev.Code}: nội dung có lượt do BTC lập riêng. Không thể thay bằng kết quả import.");
            foreach (var old in existing.Where(x=>x.DrawCode!=null && !incoming.Any(t=>t.Code==x.DrawCode)))
            {
                if (busy.Contains(id) && await Locked(id,old.AthleteId,old.TeamId))
                { d.Errors.Add($"{old.DrawCode}: không thể bỏ lượt đang thi, đã chấm hoặc đã khóa."); continue; }
                var ids=JsonSerializer.Deserialize<Guid[]>(old.MemberIdsJson??"[]")!;
                removed.Add($"{ev.Code} · STT {old.ThuTu} · {old.DrawCode} · {string.Join(", ",ids.Select(aid=>athletes.FirstOrDefault(a=>a.Id==aid)?.HoTen))}");
                current.Add(Hash(new {old.Id,old.ThuTu,old.DrawSignature}));
                changes.Add(old.DrawCode!);
                db.PerformanceOrders.Remove(old);
                orders.Remove(old);
                foreach(var aid in ids) registrationCleanup.Add((aid,id));
            }
            foreach (var turn in incoming)
            {
                if (!unitIds.TryGetValue(turn.UnitCode,out var unit) || turn.Members.Count==0) continue;
                var orderId=Key(tournamentId,"turn",turn.Code);
                var order=orders.FirstOrDefault(x=>x.Id==orderId);
                if (order!=null && order.EventId!=id) {d.Errors.Add($"{turn.Code}: mã lượt đã thuộc nội dung khác.");continue;}
                if (turn.Members.Any(m=>!resolved.ContainsKey((unit,ev.GroupKey,VectorDrawWorkbook.NormalizeName(m.Name))))) continue;
                var members=turn.Members.Select(m=>resolved[(unit,ev.GroupKey,VectorDrawWorkbook.NormalizeName(m.Name))]).ToArray();
                var signature=Hash(new {ev.Code,ev.Name,ev.GroupKey,ev.Team,ev.Gender,ev.Count,groupName,turn.UnitCode,turn.Position,Members=turn.Members.Select(m=>new{m.Position,m.Name})});
                current.Add(Hash(new {orderId, signature=order?.DrawSignature, position=order?.ThuTu}));
                var oldMembers=JsonSerializer.Deserialize<Guid[]>(order?.MemberIdsJson??"[]")!;
                var rosterMatches = oldMembers.SequenceEqual(members) && turn.Members.Select((m,i) =>
                    athletes.Any(a=>a.Id==members[i] && a.TeamId==unit && a.NhomTuoi==ev.GroupKey && VectorDrawWorkbook.NormalizeName(a.HoTen)==VectorDrawWorkbook.NormalizeName(m.Name))
                    && regs.Any(r=>r.AthleteId==members[i] && r.EventId==id)).All(value=>value);
                current.Add(Hash(oldMembers.Select(aid=>new {aid, Name=athletes.FirstOrDefault(a=>a.Id==aid)?.HoTen,
                    Unit=athletes.FirstOrDefault(a=>a.Id==aid)?.TeamId, Group=athletes.FirstOrDefault(a=>a.Id==aid)?.NhomTuoi, Registered=regs.Any(r=>r.AthleteId==aid && r.EventId==id)})));
                var action=order==null?"Thêm":order.DrawSignature!=signature || order.ThuTu!=turn.Position || !rosterMatches?"Cập nhật":"Đã nhập";
                status[turn.Code]=action;
                if (order != null && action != "Đã nhập")
                {
                    var oldNames = oldMembers.Select(aid=>athletes.FirstOrDefault(a=>a.Id==aid)?.HoTen ?? "—");
                    var oldTeam = order.TeamId ?? athletes.FirstOrDefault(a=>a.Id==order.AthleteId)?.TeamId;
                    previous[turn.Code] = $"STT {order.ThuTu} · {teams.FirstOrDefault(t=>t.Id==oldTeam)?.Ten} · {string.Join(", ",oldNames)}";
                }
                if (action=="Đã nhập") continue;
                if (busy.Contains(id) && ((order!=null && await Locked(id,order.AthleteId,order.TeamId))
                    || await Locked(id,members[0],ev.Team?unit:null)))
                { d.Errors.Add($"{turn.Code}: lượt đang thi, đã có kết quả hoặc khóa điểm."); continue; }
                changes.Add(turn.Code);
                if (order==null) { order=new PerformanceOrder{Id=orderId,EventId=id};db.PerformanceOrders.Add(order);orders.Add(order); }
                order.DrawCode=turn.Code;order.ThuTu=turn.Position;order.DrawSignature=signature;
                order.MemberIdsJson=JsonSerializer.Serialize(members);
                // Thành viên đầu tiên là khóa phụ ổn định của lượt; TeamId vẫn là đoàn thực để thống kê.
                order.AthleteId=members[0];order.TeamId=ev.Team?unit:null;
                foreach (var old in oldMembers.Except(members)) registrationCleanup.Add((old,id));
                foreach (var aid in members.Distinct())
                {
                    if (regs.Any(x=>x.AthleteId==aid && x.EventId==id)) continue;
                    var reg=new Registration{Id=Guid.NewGuid(),AthleteId=aid,EventId=id};
                    regs.Add(reg);db.Registrations.Add(reg);
                }
            }
        }
        // Cleanup only after all orders have been processed: shared profiles may be reused.
        foreach (var (aid,eventId) in registrationCleanup)
        {
            if (orders.Any(o=>o.EventId==eventId && Uses(o,aid))) continue;
            var reg=regs.FirstOrDefault(r=>r.AthleteId==aid && r.EventId==eventId);
            if (reg!=null) { regs.Remove(reg);db.Registrations.Remove(reg); }
        }
        foreach (var aid in duplicatesToRemove)
        {
            if (orders.Any(o=>Uses(o,aid)) || regs.Any(r=>r.AthleteId==aid) || await HasProtectedData(aid))
            { d.Errors.Add($"Hồ sơ trùng {aid} còn liên kết thi đấu; không thể gộp an toàn."); continue; }
            var duplicate=athletes.Single(a=>a.Id==aid);
            db.Athletes.Remove(duplicate);athletes.Remove(duplicate);changes.Add($"merge:{aid}");
        }
        // Corrected source rows may leave a legacy slot profile with its old name.
        // Remove only known import-created profiles with no surviving references or photo.
        foreach (var aid in registrationCleanup.Select(x=>x.Athlete).Distinct().Where(legacyIds.Contains))
        {
            var stale=athletes.FirstOrDefault(a=>a.Id==aid);
            if (stale==null || resolved.Values.Contains(aid) || orders.Any(o=>Uses(o,aid)) || regs.Any(r=>r.AthleteId==aid)) continue;
            if (!string.IsNullOrEmpty(stale.AnhDaiDien) || await HasProtectedData(aid))
            { d.Warnings.Add($"Giữ hồ sơ cũ {stale.HoTen} ({aid}) vì có dữ liệu riêng cần bảo toàn."); continue; }
            db.Athletes.Remove(stale);athletes.Remove(stale);changes.Add($"remove-legacy:{aid}");
            d.Warnings.Add($"Sẽ bỏ hồ sơ import cũ không còn đăng ký: {stale.HoTen} ({aid}).");
        }
        var token=Hash(new {version="athlete-by-group-v1",tournamentId,fileHash,current,unitIds});
        if (actionName=="preview") return Ok(new {token,d.Errors,d.Warnings,groups=d.Groups.Values,units=d.Units.Values,
            athleteCount=d.AthleteCount,events=d.Events.Values,turns=d.Turns.Values.OrderBy(x=>x.EventCode).ThenBy(x=>x.Position),status,previous,removed,d.Schedule,d.Notes});
        if (d.Errors.Count>0) return Conflict(string.Join("\n",d.Errors));
        if (token!=previewToken) return Conflict("Dữ liệu hoặc file đã thay đổi. Hãy xem trước lại.");
        if (changes.Count==0 && newMappings.Count==0) return Ok(new {message="File đã nhập. Không tạo thêm dữ liệu."});
        await db.SaveChangesAsync();
        foreach(var m in newMappings)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VectorDrawUnits(TournamentId,Code,TeamId) VALUES({tournamentId},{m.Code},{m.TeamId})");
        var manifest=JsonSerializer.Serialize(d); var source="EXCEL_IMPORT";var fileName=Path.GetFileName(file.FileName);
        var user=User.Identity?.Name??"Admin";var time=DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VectorDrawAudit(TournamentId,Source,FileName,FileHash,ImportedAt,Operator,Manifest) VALUES({tournamentId},{source},{fileName},{fileHash},{time},{user},{manifest})");
        await tx.CommitAsync();
        try {foreach(var topic in new[]{"TeamsChanged","AthletesChanged","EventsChanged","PerformanceOrdersChanged"}) await hub.Clients.All.SendAsync(topic);}
        catch(Exception ex) {logger.LogWarning(ex,"Đã nhập bốc thăm; chưa gửi được thông báo.");}
        return Ok(new {message="Đã lưu kết quả bốc thăm."});
    }
    public sealed class UnitMapping { public string Code {get;set;}=""; public Guid TeamId {get;set;} }
}
