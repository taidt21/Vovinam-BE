using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Hubs;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

internal static class ServiceRegistration
{
    internal static void AddTournamentServices(this WebApplicationBuilder builder)
    {
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDir);
        builder.Logging.AddProvider(new FileLoggerProvider(logDir));

        builder.Services.AddSingleton<TournamentResetGate>();
        builder.Services.AddControllers(options => options.Filters.AddService<TournamentResetGate>());
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();
        builder.Services.AddSignalR(options =>
        {
            // Một điện thoại có thể bấm tiếp trong khi phiếu trước đang chờ ghi.
            options.MaximumParallelInvocationsPerClient = 8;
            options.AddFilter<TournamentResetGate>();
        });
        builder.Services.AddSingleton<PressJournal>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<PressJournal>());
        builder.Services.AddSingleton<LiveCourtStateStore>();
        // Đăng ký sau PressJournal: phiếu còn trên đĩa phải được ghi lại trước khi khôi phục sân.
        builder.Services.AddHostedService<CourtClockService>();
        builder.Services.AddSingleton<WebResultsPublisher>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<WebResultsPublisher>());
        builder.Services.AddSingleton<HubLifetimeManager<MatchHub>, ResultChangeListener>();
        builder.Services.AddSingleton<ManHinhCongKhaiLauncher>();
        builder.Services.AddSingleton<AccountSessions>();
        builder.Services.AddSingleton<LoginThrottle>();

        builder.Services.AddScoped<MatchResultService>();
        builder.Services.AddScoped<QuyenScoreService>();
        builder.Services.AddScoped<ExcelRegistrationImportService>();
        // Tải ảnh VĐV từ URL WordPress về local. Tắt auto-redirect để service
        // tự kiểm tra lại từng URL redirect, tránh redirect vào localhost/private IP.
        builder.Services
            .AddHttpClient<AthleteImageService>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("VovinamTournament/1.0");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
            });

        // Giữ cơ sở dữ liệu cạnh file thực thi, kể cả khi khởi động qua shortcut.
        TournamentDatabase.Prepare();
        builder.Services.AddDbContext<ApplicationDbContext>(TournamentDatabase.Configure);
    }

    internal static void AddPortalCors(this WebApplicationBuilder builder)
    {
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("PortalFrontend", policy =>
                policy.WithOrigins("http://localhost:5173")
                      .AllowAnyHeader()
                      .AllowAnyMethod());
        });
    }
}
