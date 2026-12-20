namespace VovinamApi.Infrastructure;

// Logger tối giản, tự ghi text ra file — không dùng thư viện ngoài
// (Serilog/NLog...) để khỏi phải thêm gói mới chỉ vì mỗi việc ghi log.
// Chỉ ghi từ Warning trở lên, tránh log Information dồn dập làm đầy ổ
// đĩa qua nhiều ngày thi đấu.
sealed class FileLoggerProvider(string logDir) : ILoggerProvider
{
    private readonly object _writeLock = new();

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, logDir, _writeLock);

    public void Dispose() { }

    private sealed class FileLogger(string category, string logDir, object writeLock) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var now = DateTimeOffset.Now;
            var line = $"{now:yyyy-MM-dd HH:mm:ss} [{logLevel}] {category}: {formatter(state, exception)}";
            if (exception != null) line += Environment.NewLine + exception;
            lock (writeLock)
            {
                try
                {
                    File.AppendAllText(Path.Combine(logDir, $"app-{now:yyyy-MM-dd}.log"), line + Environment.NewLine);
                }
                catch
                {
                    // Đừng để lỗi ghi log (ổ đĩa đầy, mất quyền ghi...) làm sập
                    // cả app — mất log còn hơn mất luôn phần mềm đang chạy dở.
                }
            }
        }
    }
}
