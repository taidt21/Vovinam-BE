using System.Text.Json;
using VovinamApi.DTOs;
using VovinamApi.Models;

namespace VovinamApi.Services.Results;

internal static class StandingsCalculator
{
    internal record EventInfo(Guid Id, LoaiNoiDung Loai, int NhomTuoi);
    internal record TeamMedals(Guid TeamId, int Vang, int Bac, int Dong, long Diem);

    internal static (Dictionary<Guid, Medals> DoiKhang, Dictionary<Guid, RankingResult> Quyen,
        IEnumerable<TeamMedals> MedalTally) Calculate(Tournament settings, IEnumerable<EventInfo> events,
        IEnumerable<Match> matches, QuyenData data, IReadOnlyDictionary<Guid, Guid> teams)
    {
        var rankings = data.Rankings(settings.ChoPhepDongHangBaQuyen);
        var byEvent = matches.ToLookup(m => m.EventId);
        var doiKhang = new Dictionary<Guid, Medals>();
        var quyen = new Dictionary<Guid, RankingResult>();
        var tally = new Dictionary<Guid, int[]>();

        void Award(Guid? athlete, Guid? team, int medal)
        {
            if (athlete.HasValue)
            {
                if (!teams.TryGetValue(athlete.Value, out var id)) return;
                team = id;
            }
            if (team is not Guid teamId) return;
            if (!tally.TryGetValue(teamId, out var counts)) tally[teamId] = counts = new int[3];
            counts[medal - 1]++;
        }

        foreach (var ev in events.OrderByDescending(e => e.Loai == LoaiNoiDung.DoiKhang).ThenBy(e => e.NhomTuoi))
        {
            if (ev.Loai == LoaiNoiDung.DoiKhang)
            {
                var medals = CombatMedals(byEvent[ev.Id]);
                if (medals == null) continue;
                doiKhang[ev.Id] = medals;
                Award(medals.Vang, null, 1);
                Award(medals.Bac, null, 2);
                foreach (var id in medals.Dong) Award(id, null, 3);
                continue;
            }
            var result = rankings.GetValueOrDefault(ev.Id, Pending);
            quyen[ev.Id] = result;
            foreach (var row in result.Ranking)
                if (row.HuyChuong is int medal) Award(row.AthleteId, row.TeamId, medal);
        }

        var medalTally = tally.Select(pair => new TeamMedals(
            pair.Key, pair.Value[0], pair.Value[1], pair.Value[2],
            (long)pair.Value[0] * settings.HeSoVang + (long)pair.Value[1] * settings.HeSoBac
                + (long)pair.Value[2] * settings.HeSoDong
        )).OrderByDescending(t => t.Vang).ThenByDescending(t => t.Bac).ThenByDescending(t => t.Dong);
        return (doiKhang, quyen, medalTally);
    }

    internal record Medals(Guid Vang, Guid Bac, Guid[] Dong);
    private static Medals? CombatMedals(IEnumerable<Match> matches)
    {
        static Guid? Other(Match m) => m.AthleteRedId == m.NguoiThangId ? m.AthleteBlueId : m.AthleteRedId;
        var bracket = matches.ToDictionary(m => m.Id);
        var finals = bracket.Values.Where(m => m.NextMatchId == null).ToList();
        if (finals.Count != 1) return null;
        var final = finals[0];
        if (final.NguoiThangId is not Guid winner || Other(final) is not Guid silver) return null;
        foreach (var m in bracket.Values)
        {
            if (m.TrangThai != "da_hoan_thanh" || m.NguoiThangId is not Guid id ||
                (m.AthleteRedId != id && m.AthleteBlueId != id) || m.AthleteRedId == m.AthleteBlueId)
                return null;
            if (m.NextMatchId is not Guid target) continue;
            if (!bracket.TryGetValue(target, out var next)) return null;
            var valid = m.NextMatchSlot switch
            {
                "do" => next.AthleteRedId == id,
                "xanh" => next.AthleteBlueId == id,
                null => next.AthleteRedId == id || next.AthleteBlueId == id,
                _ => false
            };
            if (!valid) return null;
        }
        var bronze = matches.Where(m => m.NextMatchId == final.Id && m.TrangThai == "da_hoan_thanh"
            && m.NguoiThangId.HasValue).Select(Other).OfType<Guid>().ToArray();
        if (bronze.Append(winner).Append(silver).Distinct().Count() != bronze.Length + 2) return null;
        return new(winner, silver, bronze);
    }

    internal record QuyenData(List<PerformanceOrder> Orders, List<QuyenLuotHoanThanh> Turns, List<QuyenJudgeScoreDto> Scores)
    {
        public Dictionary<Guid, RankingResult> Rankings(bool twoBronzes)
        {
            var completed = Turns.ToLookup(t => (t.EventId, t.AthleteId, t.TeamId));
            var points = Scores.ToLookup(s => (s.EventId, s.AthleteId, s.TeamId));
            return Orders.GroupBy(o => o.EventId).ToDictionary(g => g.Key, g => Rank(g.OrderBy(o => o.ThuTu)
                .ThenBy(o => o.Id).Select(o =>
                {
                    var key = (o.EventId, o.AthleteId, o.TeamId);
                    return new Turn(o, completed[key].FirstOrDefault(), points[key].OrderBy(p => p.Id).ToArray());
                }), twoBronzes));
        }
    }

    private record Turn(PerformanceOrder Order, QuyenLuotHoanThanh? Done, QuyenJudgeScoreDto[] Scores);
    internal record Row(Guid? AthleteId, Guid? TeamId, decimal Diem, int Hang, int? HuyChuong);
    internal record Tie(string Signature, int FirstPlace, decimal Diem, Guid[] OrderIds);
    internal record RankingResult(bool HoanThanh, bool ChoPhanHang, Row[] Ranking, List<Tie> Ties);
    private static readonly RankingResult Pending = new(false, false, [], []);

    private static RankingResult Rank(IEnumerable<Turn> entries, bool twoBronzes)
    {
        int? Medal(int place) => place switch { 1 => 1, 2 => 2, 3 => 3, 4 when twoBronzes => 3, _ => null };
        var scored = new List<(Turn Entry, decimal Total, decimal Best)>();
        foreach (var item in entries)
        {
            var reason = item.Done?.LyDo;
            if (reason is "quen_bai" or "dung_bai" or "roi_vu_khi" or "chan_thuong" or "loi_may") continue;
            if (reason != "hoan_thanh" || item.Scores.Length != 5) return Pending;
            var p = item.Scores.Select(s => s.Diem).Order().ToArray();
            scored.Add((item, p[1] + p[2] + p[3], p[4]));
        }

        var ties = new List<Tie>();
        var rows = new List<Row>();
        foreach (var group in scored.OrderByDescending(x => x.Total).ThenByDescending(x => x.Best)
            .GroupBy(x => (x.Total, x.Best)))
        {
            var items = group.Select(x => x.Entry).ToList();
            var start = rows.Count + 1;
            var needsDecision = Medal(start) != Medal(start + items.Count - 1);
            if (needsDecision)
            {
                // Không dùng lại quyết định khi đổi phiếu, thi lại, đổi suất HC hoặc bốc thăm lại.
                var evidence = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    start,
                    twoBronzes,
                    turns = items.Select(x =>
                    new { x.Order.Id, turn = x.Done!.Id, scores = x.Scores.Select(s => new { s.Id, s.Diem, s.CapNhatLuc }) })
                });
                var signature = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(evidence));
                items.Sort((x, y) => Nullable.Compare(x.Order.TiePlace, y.Order.TiePlace));
                if (items.Where((x, i) => x.Order.TieSignature != signature || x.Order.TiePlace != start + i).Any())
                    ties.Add(new(signature, start, group.Key.Total, group.Select(x => x.Entry.Order.Id).ToArray()));
            }
            foreach (var item in items)
            {
                var place = needsDecision ? rows.Count + 1 : start;
                rows.Add(new(item.Order.AthleteId, item.Order.TeamId, group.Key.Total, place, Medal(place)));
            }
        }
        return ties.Count > 0 ? new(false, true, [], ties) : new(true, false, rows.ToArray(), []);
    }
}