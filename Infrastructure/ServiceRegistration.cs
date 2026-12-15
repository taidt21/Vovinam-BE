using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using VovinamApi.Data;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

internal static class ServiceRegistration
{
    internal static void AddTournamentServices(this WebApplicationBuilder builder)
    {
        var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDir);
        var logFilePath = Path.Combine(logDir, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        builder.Logging.AddProvider(new FileLoggerProvider(logFilePath));

        builder.Services.AddSingleton<TournamentResetGate>();
        builder.Services.AddControllers(options => options.Filters.AddService<TournamentResetGate>());
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();
        builder.Services.AddSignalR(options => options.AddFilter<TournamentResetGate>());
        builder.Services.AddSingleton<LiveCourtStateStore>();
        builder.Services.AddSingleton<ManHinhCongKhaiLauncher>();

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
        var dbPath = Path.Combine(AppContext.BaseDirectory, "vovinam.db");
        builder.Services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={dbPath}"));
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
