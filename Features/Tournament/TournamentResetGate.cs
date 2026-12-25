using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.SignalR;
using VovinamApi.Hubs;

namespace VovinamApi.Services;

// Thao tác tự chặn mọi yêu cầu khác bằng BeginReset, nên không được tính là một yêu cầu đang chạy.
[AttributeUsage(AttributeTargets.Method)]
public sealed class RunsAloneAttribute : Attribute;

// Các request và lệnh sân vẫn chạy song song khi giải đang hoạt động.
// Trong lúc reset, đợi thao tác đã nhận và từ chối thao tác mới.
public sealed class TournamentResetGate : IAsyncActionFilter, IHubFilter
{
    private readonly object _sync = new();
    private readonly object _connectionVersionKey = new();
    private string _version = Guid.NewGuid().ToString("N");
    private TaskCompletionSource? _drained;
    private TaskCompletionSource? _finished;
    private int _active;
    private const string ResetMessage = "Giải đang được đặt lại hoặc nhập dữ liệu. Vui lòng thử lại sau.";

    public Task? BeginReset()
    {
        lock (_sync)
        {
            if (_drained is not null) return null;
            _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active == 0) _drained.SetResult();
            return _drained.Task;
        }
    }

    public string AdvanceVersion()
    {
        lock (_sync) return _version = Guid.NewGuid().ToString("N");
    }

    public void EndReset()
    {
        lock (_sync)
        {
            _drained = null;
            _finished!.SetResult();
            _finished = null;
        }
    }

    public string ConfirmConnection(HubCallerContext caller, string? previousVersion)
    {
        lock (_sync)
        {
            if (previousVersion is null || previousVersion == _version)
                caller.Items[_connectionVersionKey] = _version;
            return _version;
        }
    }

    internal bool TryEnter()
    {
        lock (_sync)
        {
            if (_drained is not null) return false;
            _active++;
            return true;
        }
    }

    internal void Leave()
    {
        lock (_sync)
        {
            if (--_active == 0) _drained?.TrySetResult();
        }
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor.EndpointMetadata.OfType<RunsAloneAttribute>().Any())
        {
            await next();
            return;
        }
        if (!TryEnter())
        {
            context.Result = new ObjectResult(ResetMessage) { StatusCode = 503 };
            return;
        }
        try { await next(); }
        finally { Leave(); }
    }

    // Chỉ các lượt bấm đối kháng được đi song song. Giữ thứ tự lệnh điều hành
    // trên từng kết nối như mặc định của SignalR, kể cả khi đồng bộ lại giải.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, SemaphoreSlim> _commands = new();

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (context.HubMethodName == nameof(MatchHub.PressLightForRound))
            return await InvokeForTournamentAsync(context, next);

        var gate = _commands.GetValue(context.Context.Items, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { return await InvokeForTournamentAsync(context, next); }
        finally { gate.Release(); }
    }

    private async ValueTask<object?> InvokeForTournamentAsync(
        HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (context.HubMethodName == nameof(MatchHub.SyncTournament)) return await next(context);
        while (!TryEnter())
        {
            // Nếu reset bị rollback, màn hình vừa nối lại vẫn cần nhận snapshot sân.
            if (context.HubMethodName != nameof(MatchHub.JoinCourt)) throw new HubException(ResetMessage);
            Task finished;
            lock (_sync) finished = _finished?.Task ?? Task.CompletedTask;
            await finished.WaitAsync(context.Context.ConnectionAborted);
        }
        try
        {
            string version;
            bool confirmed;
            lock (_sync)
            {
                version = _version;
                confirmed = context.Context.Items.TryGetValue(_connectionVersionKey, out var seen) && Equals(seen, version);
            }
            if (!confirmed)
            {
                await context.Hub.Clients.Caller.SendAsync("TournamentReset", version);
                throw new HubException("Phiên sân đã thay đổi. Vui lòng tải lại trang.");
            }
            return await next(context);
        }
        finally { Leave(); }
    }
}
