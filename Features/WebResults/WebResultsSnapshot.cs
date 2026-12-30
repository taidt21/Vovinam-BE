using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Models;
using VovinamApi.Services.Results;
using static VovinamApi.Services.Results.StandingsCalculator;

namespace VovinamApi.Services;

// Kết quả hiện tại để đăng lên web: tổng sắp, từng nội dung và từng người thi.
// Trang web ai cũng xem được, nên chỉ có họ tên, đơn vị và kết quả. Không gửi năm sinh, ảnh,
// điểm của từng giám định và lý do một VĐV phải dừng thi.
internal static class WebResultsSnapshot
{
    // Các trường Doan, Do, Xanh là số thứ tự trong danh sách Doan và Nguoi, để không lặp lại tên nhiều lần.
    internal sealed record KetQua(string Giai, HeSo HeSo, string[] Doan, TongSap[] TongSap, NoiDung[] NoiDung);
    internal sealed record HeSo(int Vang, int Bac, int Dong);
    internal sealed record TongSap(int Doan, int Vang, int Bac, int Dong, long Diem);
    // TrangThai: "chua_thi", "dang_thi", "cho_phan_hang", "xong".
    internal sealed record NoiDung(string Ten, string Nhom, string Loai, string TrangThai, int Xong, int Tong,
        NguoiThi[] Nguoi, Tran[]? Tran);
    // TinhTrang: "cho" là chưa thi, "con" là còn thi tiếp hoặc chờ xếp hạng, "xong" là đã có kết quả.
    internal sealed record NguoiThi(string Ten, int Doan, string TinhTrang, string KetQua,
        int? HuyChuong = null, decimal? Diem = null);
    // DoThang là null khi trận không có người thắng.
    internal sealed record Tran(string Vong, int Do, int Xanh, bool? DoThang);

    private sealed record Person(string Name, Guid TeamId);
    private sealed record People(Dictionary<Guid, Person> Athletes, Dictionary<Guid, int> Teams,
        ILookup<(Guid EventId, Guid TeamId), string> Members);

    internal static async Task<(Guid TournamentId, KetQua Results)?> ReadAsync(ApplicationDbContext db, CancellationToken ct)
    {
        // Cùng một phiên bản dữ liệu cho mọi bảng, không giành khóa ghi với các sân đang chấm.
        await using var tx = await db.BeginSnapshotAsync();
        var settings = await db.Tournaments.AsNoTracking().OrderBy(t => t.Id).FirstOrDefaultAsync(ct);
        if (settings is null) return null;
        var events = await db.Events.AsNoTracking().ToListAsync(ct);
        var matches = await db.Matches.AsNoTracking().ToListAsync(ct);
        var quyen = await db.ReadQuyenAsync(null, ct);
        var athletes = await db.Athletes.AsNoTracking().ToDictionaryAsync(a => a.Id, a => new Person(a.HoTen, a.TeamId), ct);
        var teams = await db.Teams.AsNoTracking().Select(t => new { t.Id, t.Ten }).ToListAsync(ct);
        var members = await db.Registrations.AsNoTracking().Where(r => r.Event!.HinhThucThi == HinhThucThi.Doi)
            .Select(r => new { r.EventId, r.AthleteId }).ToListAsync(ct);
        await tx.CommitAsync(ct);

        var (medals, rankings, tally) = Calculate(settings, events.Select(e => new EventInfo(e.Id, e.Loai, e.NhomTuoi)),
            matches, quyen, athletes.ToDictionary(a => a.Key, a => a.Value.TeamId));
        var byName = StringComparer.Create(new CultureInfo("vi-VN"), true);
        teams = [.. teams.OrderBy(t => t.Ten, byName)];
        var people = new People(athletes, teams.Select((t, i) => (t.Id, i)).ToDictionary(t => t.Id, t => t.i),
            members.Select(m => (m.EventId, Person: athletes[m.AthleteId])).OrderBy(m => m.Person.Name, byName)
                .ToLookup(m => (m.EventId, m.Person.TeamId), m => m.Person.Name));

        // Quyền đứng trước đối kháng trong mỗi nhóm tuổi, giống báo cáo xuất ra Word và PDF.
        var results = events.OrderBy(e => e.NhomTuoi).ThenBy(e => e.Loai).ThenBy(e => e.Ten, byName)
            .ThenBy(e => e.HinhThucThi).ThenBy(e => e.GioiTinh).ThenBy(e => e.HangCan).ThenBy(e => e.Id)
            .Select(e => e.Loai == LoaiNoiDung.DoiKhang
                ? DoiKhang(e, matches.Where(m => m.EventId == e.Id).ToDictionary(m => m.Id), medals.GetValueOrDefault(e.Id), people)
                : Quyen(e, quyen, rankings.GetValueOrDefault(e.Id), people))
            .Where(e => e.Tong > 0);
        return (settings.Id, new KetQua(
            string.Join(' ', settings.Ten.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            new(settings.HeSoVang, settings.HeSoBac, settings.HeSoDong),
            [.. teams.Select(t => t.Ten)],
            [.. tally.Select(t => new TongSap(people.Teams[t.TeamId], t.Vang, t.Bac, t.Dong, t.Diem))],
            [.. results]));
    }

    private static NoiDung Result(CompetitionEvent e, bool finished, bool tied, int done, int total,
        NguoiThi[] people, Tran[]? matches) => new(
        EventNames.Full(e), e.NhomTuoi == 0 ? "Nhóm tuổi hỗn hợp" : $"Nhóm tuổi {e.NhomTuoi}",
        e.Loai == LoaiNoiDung.DoiKhang ? "doi_khang" : "quyen",
        finished ? "xong" : tied ? "cho_phan_hang" : done > 0 ? "dang_thi" : "chua_thi",
        done, total, people, matches);

    private static string MedalName(int medal) =>
        medal switch { 1 => "Huy chương vàng", 2 => "Huy chương bạc", _ => "Huy chương đồng" };

    private static NoiDung DoiKhang(CompetitionEvent e, Dictionary<Guid, Match> bracket, Medals? medals, People people)
    {
        var ids = bracket.Values.OrderBy(m => m.Id).SelectMany(m => new[] { m.AthleteRedId, m.AthleteBlueId })
            .OfType<Guid>().Distinct().ToList();
        var entrants = ids.Select(id =>
        {
            NguoiThi Is(string state, string text, int? medal = null) =>
                new(people.Athletes[id].Name, people.Teams[people.Athletes[id].TeamId], state, text, medal);

            int? medal = medals is null ? null
                : id == medals.Vang ? 1 : medals.Bac.Contains(id) ? 2 : medals.Dong.Contains(id) ? 3 : null;
            if (medal is int m) return Is("xong", MedalName(m), m);

            // Các trận của một người nối tiếp nhau trên sơ đồ, trận gần chung kết nhất cho biết đang ở đâu.
            var own = bracket.Values.Where(m => m.AthleteRedId == id || m.AthleteBlueId == id).ToList();
            var last = own.MinBy(m => Distance(m, bracket))!;
            var round = last.Vong == "" ? "vòng đấu" : char.ToLowerInvariant(last.Vong[0]) + last.Vong[1..];
            if (last.TrangThai != "da_hoan_thanh")
                return own.Count > 1 ? Is("con", $"Vào {round}") : Is("cho", $"Chờ thi {round}");
            return last.NguoiThangId == id ? Is("con", $"Thắng {round}") : Is("xong", $"Dừng ở {round}");
        }).ToArray();

        var finished = bracket.Values.Where(m => m.TrangThai == "da_hoan_thanh").ToList();
        var matches = finished.Where(m => m.AthleteRedId.HasValue && m.AthleteBlueId.HasValue)
            .OrderBy(m => Distance(m, bracket)).ThenBy(m => m.Id)
            .Select(m => new Tran(m.Vong, ids.IndexOf(m.AthleteRedId!.Value), ids.IndexOf(m.AthleteBlueId!.Value),
                m.NguoiThangId is Guid winner ? winner == m.AthleteRedId : null)).ToArray();
        return Result(e, medals is not null, false, finished.Count, bracket.Count, entrants, matches);
    }

    // Số trận từ trận này tới chung kết. Vẫn dừng nếu dữ liệu hỏng làm sơ đồ nối thành vòng tròn.
    private static int Distance(Match match, Dictionary<Guid, Match> bracket)
    {
        var steps = 0;
        for (; steps < bracket.Count && match.NextMatchId is Guid id && bracket.TryGetValue(id, out var next); steps++)
            match = next;
        return steps;
    }

    private static NoiDung Quyen(CompetitionEvent e, QuyenData data, RankingResult? ranking, People people)
    {
        var turns = data.Turns.Where(t => t.EventId == e.Id).ToLookup(t => (t.AthleteId, t.TeamId));
        var scores = data.Scores.Where(s => s.EventId == e.Id).ToLookup(s => (s.AthleteId, s.TeamId), s => s.Diem);
        var ranked = ranking?.Ranking.ToDictionary(r => (r.AthleteId, r.TeamId)) ?? [];
        var orders = data.Orders.Where(o => o.EventId == e.Id).OrderBy(o => o.ThuTu).ThenBy(o => o.Id).ToList();
        var entrants = orders.Select(o =>
        {
            var key = (o.AthleteId, o.TeamId);
            var (name, team) = o.AthleteId is Guid id ? people.Athletes[id] : new(Members(o, people), o.TeamId!.Value);
            NguoiThi Is(string state, string text, int? medal = null, decimal? score = null) =>
                new(name, people.Teams[team], state, text, medal, score);

            if (ranked.TryGetValue(key, out var row))
                return Is("xong", row.HuyChuong is int medal ? MedalName(medal) : "Đã xếp hạng", row.HuyChuong, row.Diem);
            if (turns[key].FirstOrDefault() is not { } turn) return Is("cho", "Chưa thi");
            if (turn.LyDo != "hoan_thanh") return Is("xong", "Không xếp hạng");
            var points = scores[key].Order().ToArray();
            return Is("con", "Chờ xếp hạng", score: points.Length == 5 ? Total(points) : null);
        }).ToArray();
        return Result(e, ranking?.HoanThanh == true, ranking?.ChoPhanHang == true,
            orders.Count(o => turns.Contains((o.AthleteId, o.TeamId))), orders.Count, entrants, null);
    }

    // Danh sách lưu kèm lượt thi nếu có, còn lại lấy theo đăng ký như trang Kết quả.
    private static string Members(PerformanceOrder order, People people)
    {
        IEnumerable<string?> names = people.Members[(order.EventId, order.TeamId!.Value)];
        if (order.RosterJson is string json && JsonSerializer.Deserialize<JsonElement?>(json) is { } roster)
            names = roster.EnumerateArray().Select(m => m.GetProperty("hoTen").GetString());
        var text = string.Join(", ", names);
        return text == "" ? "Chưa có danh sách VĐV" : text;
    }
}
