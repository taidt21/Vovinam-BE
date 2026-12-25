using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using VovinamApi.Data;
using VovinamApi.Services;

namespace VovinamApi.Infrastructure;

internal static class ApplicationStartup
{
    internal static void InitializeDatabase(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<TournamentDatabase>();
        if (storage.Firebird)
            TournamentDatabase.Upgrade(db, app.Logger);
        else
        {
            db.Database.Migrate();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        }
        ScoreIndexes.Ensure(db, app.Logger);
        app.Logger.LogInformation("Dữ liệu giải {Provider}", storage.Firebird ? "Firebird Embedded 5.0" : "SQLite");
        scope.ServiceProvider.GetRequiredService<LiveCourtStateStore>().Rules.Initialize(db);
    }

    internal static void UseTournamentExceptionHandler(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            try
            {
                await next();
            }
            catch (Exception ex)
            {
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("GlobalExceptionHandler");
                logger.LogError(ex, "Lỗi chưa lường trước tại {Path}", context.Request.Path);
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = 500;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new
                    {
                        message = "Có lỗi xảy ra ở server — đã ghi vào logs/, xem lại file mới nhất để biết chi tiết.",
                    }));
                }
            }
        });
    }
}
