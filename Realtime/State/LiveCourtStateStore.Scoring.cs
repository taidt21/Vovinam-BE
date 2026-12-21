using System.Collections.Concurrent;

namespace VovinamApi.Services;

public partial class LiveCourtStateStore
{
    // ===== Bấm đèn đối kháng =====
    internal sealed record JudgePress(Guid JudgeId, long Assignment, int Points, DateTimeOffset ReceivedAt);
    public sealed record ScoredAction(DateTimeOffset StartedAt, IReadOnlyList<Guid> JudgeIds);

    // Votes chỉ chứa phiếu cho đòn mới. LastScore dùng để nhận diện phiếu đến sau.
    internal sealed record PressWindow(string SessionId, IReadOnlyList<JudgePress> Votes,
        ScoredAction? LastScore = null, bool IsSupplemental = false)
    {
        // Với ba trọng tài riêng biệt, ít nhất hai phiếu +2 mới được tính hai điểm.
        public int Points => Votes.Count < 3 ? 0 : (Votes.Count(vote => vote.Points == 2) >= 2 ? 2 : 1);
    }

    private readonly ConcurrentDictionary<string, PressWindow> _pressWindows = new();

    // Hai bước này chỉ được gọi bên trong khóa sân. Phiếu cũ vẫn nguyên vẹn
    // nếu giao dịch lưu phiếu mới hoặc ghi điểm bị hủy.
    internal PressWindow PreviewPress(string courtId, string color, string sessionId, JudgePress press, PressRules.Snapshot rules)
    {
        var cutoff = press.ReceivedAt - rules.Duration;
        var votes = new List<JudgePress>(3);
        ScoredAction? last = null;
        if (_pressWindows.TryGetValue($"{courtId}::{color}", out var previous) && previous.SessionId == sessionId)
        {
            // Người rời vị trí rồi được xếp lại không được mang theo phiếu đang chờ.
            foreach (var v in previous.Votes)
                if (v.ReceivedAt >= cutoff && v.JudgeId != press.JudgeId &&
                    rules.Find(v.JudgeId, courtId)?.Version == v.Assignment)
                    votes.Add(v);
            if (previous.LastScore is { } scored && scored.StartedAt >= cutoff)
                last = scored;
        }

        // GĐ chưa tham gia đòn vừa chốt chỉ bổ sung đèn lần đầu trong cửa sổ cũ.
        // Giữ nguyên mốc thời gian và các phiếu bấm lại của những người khác.
        if (last != null && !last.JudgeIds.Contains(press.JudgeId))
        {
            var supplemented = last with { JudgeIds = [.. last.JudgeIds, press.JudgeId] };
            return new PressWindow(sessionId, votes, supplemented, IsSupplemental: true);
        }

        votes.Add(press);
        return new PressWindow(sessionId, votes, last);
    }

    internal void CommitPress(string courtId, string color, PressWindow window)
    {
        if (window.Votes.Count >= 3)
        {
            var scored = new ScoredAction(window.Votes.Min(v => v.ReceivedAt),
                window.Votes.Select(v => v.JudgeId).ToArray());
            window = new PressWindow(window.SessionId, [], scored);
        }
        _pressWindows[$"{courtId}::{color}"] = window;
    }
}
