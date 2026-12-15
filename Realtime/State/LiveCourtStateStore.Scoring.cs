using System.Collections.Concurrent;

namespace VovinamApi.Services;

public partial class LiveCourtStateStore
{
    // ===== Bấm đèn đối kháng =====
    public sealed record JudgePress(Guid JudgeId, int Points, DateTimeOffset ReceivedAt);

    public sealed record PressWindow(string SessionId, IReadOnlyList<JudgePress> Votes)
    {
        // Với ba trọng tài riêng biệt, ít nhất hai phiếu +2 mới được tính hai điểm.
        public int Points => Votes.Count < 3 ? 0 : (Votes.Count(vote => vote.Points == 2) >= 2 ? 2 : 1);
    }

    private readonly ConcurrentDictionary<string, PressWindow> _pressWindows = new();

    // Hai bước này chỉ được gọi bên trong khóa sân. Phiếu cũ vẫn nguyên vẹn
    // nếu giao dịch lưu phiếu mới hoặc ghi điểm bị hủy.
    public PressWindow PreviewPress(string courtId, string color, string sessionId, JudgePress press, DateTimeOffset cutoff)
    {
        var votes = new List<JudgePress>(3);
        if (_pressWindows.TryGetValue($"{courtId}::{color}", out var previous) && previous.SessionId == sessionId)
            votes.AddRange(previous.Votes.Where(v => v.ReceivedAt >= cutoff && v.JudgeId != press.JudgeId));
        votes.Add(press);
        return new PressWindow(sessionId, votes);
    }

    public void CommitPress(string courtId, string color, PressWindow window)
    {
        var key = $"{courtId}::{color}";
        if (window.Points > 0) _pressWindows.TryRemove(key, out _);
        else _pressWindows[key] = window;
    }
}
