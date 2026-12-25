using System.Collections.Concurrent;

namespace VovinamApi.Services;

public partial class LiveCourtStateStore
{
    // ===== Bấm đèn đối kháng =====
    internal sealed record JudgePress(Guid JudgeId, long Assignment, int Points, DateTimeOffset ReceivedAt);

    // Đòn đã ghi điểm. Còn trong cửa sổ đồng thuận thì phiếu đến sau vẫn có thể đổi mức điểm.
    internal sealed record ScoredAction(DateTimeOffset StartedAt, IReadOnlyList<JudgePress> Votes, int Points)
    {
        internal bool Accepts(Guid judgeId, DateTimeOffset at, TimeSpan duration) =>
            Votes.Count < 5 && StartedAt >= at - duration && Votes.All(vote => vote.JudgeId != judgeId);
    }

    // Mức nào nhiều phiếu hơn thì lấy mức đó. Bằng phiếu (2-2) thì giữ mức đã ghi.
    internal static int Majority(IReadOnlyList<JudgePress> votes, int current)
    {
        var two = votes.Count(vote => vote.Points == 2);
        var one = votes.Count - two;
        return two == one ? current : two > one ? 2 : 1;
    }

    // Votes chỉ chứa phiếu cho đòn mới. LastScore dùng để nhận diện phiếu đến sau.
    // Correction là số điểm phải cộng thêm (hoặc trừ đi) khi phiếu bổ sung đổi mức của đòn đã ghi.
    internal sealed record PressWindow(string SessionId, IReadOnlyList<JudgePress> Votes,
        ScoredAction? LastScore = null, bool IsSupplemental = false, int Correction = 0)
    {
        // Đủ ba trọng tài riêng biệt là ghi điểm ngay, theo mức có nhiều phiếu hơn.
        public int Points => Votes.Count < 3 ? 0 : Majority(Votes, 0);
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
        if (last != null && last.Accepts(press.JudgeId, press.ReceivedAt, rules.Duration))
        {
            JudgePress[] all = [.. last.Votes, press];
            var points = Majority(all, last.Points);
            return new PressWindow(sessionId, votes, last with { Votes = all, Points = points },
                IsSupplemental: true, Correction: points - last.Points);
        }

        votes.Add(press);
        return new PressWindow(sessionId, votes, last);
    }

    internal void CommitPress(string courtId, string color, PressWindow window)
    {
        if (window.Votes.Count >= 3)
        {
            var scored = new ScoredAction(window.Votes.Min(v => v.ReceivedAt), window.Votes, window.Points);
            window = new PressWindow(window.SessionId, [], scored);
        }
        _pressWindows[$"{courtId}::{color}"] = window;
    }

    // Đòn vừa ghi làm trận tự kết thúc thì chỉ còn nhận phiếu bổ sung cho chính đòn đó.
    internal bool CanSupplement(string courtId, string color, string sessionId, Guid judgeId, DateTimeOffset at) =>
        _pressWindows.TryGetValue($"{courtId}::{color}", out var window) && window.SessionId == sessionId
        && window.LastScore?.Accepts(judgeId, at, Rules.Current.Duration) == true;
}
