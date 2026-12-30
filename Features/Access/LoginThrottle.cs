namespace VovinamApi.Services;

// Chặn dò mật khẩu. Tính theo máy và tên đăng nhập, để một máy thử sai không khóa người đăng nhập ở máy khác.
public sealed class LoginThrottle
{
    private const int FreeAttempts = 5;
    private const int MaxPerAddress = 40;
    private static readonly TimeSpan Memory = TimeSpan.FromMinutes(15);

    private sealed class Entry
    {
        internal int Failures;
        internal DateTimeOffset Last, BlockedUntil;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    // Trả về số giây phải chờ, 0 nếu được thử. Lần thử được tính là sai cho đến khi Succeeded được gọi,
    // nên gửi nhiều yêu cầu cùng lúc cũng không vượt được giới hạn.
    internal int TryEnter(string address, string username, DateTimeOffset now)
    {
        lock (_entries)
        {
            foreach (var old in _entries.Where(e => now - e.Value.Last > Memory && e.Value.BlockedUntil <= now).Select(e => e.Key).ToList())
                _entries.Remove(old);

            var account = Get(Key(address, username));
            var machine = Get(address);
            var wait = new[] { account.BlockedUntil, machine.BlockedUntil }.Max() - now;
            if (wait > TimeSpan.Zero) return (int)Math.Ceiling(wait.TotalSeconds);
            Count(account, FreeAttempts, now);
            Count(machine, MaxPerAddress, now);
            return 0;
        }
    }

    internal void Succeeded(string address, string username)
    {
        lock (_entries)
        {
            _entries.Remove(Key(address, username));
            if (_entries.TryGetValue(address, out var machine))
            {
                machine.Failures--;
                machine.BlockedUntil = default;
            }
        }
    }

    // Sai quá số lần cho phép thì chờ 30 giây, sau đó mỗi lần sai chờ gấp đôi, tối đa 10 phút.
    private static void Count(Entry entry, int free, DateTimeOffset now)
    {
        entry.Failures++;
        entry.Last = now;
        if (entry.Failures >= free)
            entry.BlockedUntil = now.AddSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Min(entry.Failures - free, 10))));
    }

    private Entry Get(string key)
    {
        if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry();
        return entry;
    }

    private static string Key(string address, string username) => address + "\n" + username.Trim().ToLowerInvariant();
}
