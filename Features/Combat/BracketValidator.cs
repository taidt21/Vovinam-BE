using VovinamApi.DTOs;

namespace VovinamApi.Controllers;

internal static class BracketValidator
{
    internal static string? Validate(IReadOnlyList<MatchUpsertDto> matches)
    {
        // Kiểm tra liên kết trước khi thay kết quả bốc thăm hiện có.
        var nextById = new Dictionary<Guid, Guid?>();
        foreach (var match in matches)
            if (!nextById.TryAdd(match.Id, match.NextMatchId))
                return "Sơ đồ có mã trận trùng nhau.";

        var slots = new HashSet<(Guid, string)>();
        foreach (var match in matches)
        {
            if (match.NextMatchId is not Guid next) continue;
            if (match.NextMatchSlot is not ("do" or "xanh"))
                return "Trận nguồn cần chỉ định góc đỏ hoặc xanh của trận tiếp theo.";
            if (!slots.Add((next, match.NextMatchSlot)))
                return "Hai trận nguồn cùng trỏ vào một góc của trận tiếp theo.";
        }

        var checkedIds = new HashSet<Guid>();
        foreach (var match in matches)
        {
            if (checkedIds.Contains(match.Id)) continue;
            var path = new HashSet<Guid>();
            Guid? next = match.Id;
            while (next is Guid id && !checkedIds.Contains(id))
            {
                if (!path.Add(id))
                    return "Sơ đồ có liên kết vòng.";
                if (!nextById.TryGetValue(id, out next))
                    return "Không tìm thấy trận tiếp theo trong nội dung này.";
            }
            checkedIds.UnionWith(path);
        }
        return null;
    }
}
