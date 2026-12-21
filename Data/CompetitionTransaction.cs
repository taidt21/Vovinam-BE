using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;

namespace VovinamApi.Data;

// Các thao tác sửa sơ đồ, chốt trận và khóa quyền đọc nhiều bảng trước khi ghi.
// Hai sân có thể cùng điền vào một trận kế tiếp. Thứ tự phải được giữ từ trước
// lần đọc đầu tiên. Không giữ khóa này khi phát SignalR hoặc lưu phiếu đối kháng.
internal static class CompetitionTransaction
{
    private static readonly SemaphoreSlim Changes = new(1, 1);

    internal static Task<IDbContextTransaction> BeginSnapshotAsync(this ApplicationDbContext db) =>
        db.Database.IsSqlite() ? db.Database.BeginTransactionAsync()
            : db.Database.BeginTransactionAsync(IsolationLevel.Snapshot);

    internal static async Task<Change> BeginCompetitionChangeAsync(this ApplicationDbContext db,
        CancellationToken token = default)
    {
        var gate = db.Database.IsSqlite() ? null : Changes;
        if (gate != null) await gate.WaitAsync(token);
        try { return new Change(await db.Database.BeginTransactionAsync(token), gate); }
        catch { gate?.Release(); throw; }
    }

    internal sealed class Change(IDbContextTransaction tx, SemaphoreSlim? gate) : IAsyncDisposable
    {
        private SemaphoreSlim? _held = gate;
        private void Release() => Interlocked.Exchange(ref _held, null)?.Release();

        internal async Task CommitAsync(CancellationToken token = default)
        {
            await tx.CommitAsync(token);
            Release();
        }

        internal async Task RollbackAsync(CancellationToken token = default)
        {
            await tx.RollbackAsync(token);
            Release();
        }

        public async ValueTask DisposeAsync()
        {
            try { await tx.DisposeAsync(); }
            finally { Release(); }
        }
    }
}
