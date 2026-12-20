using VovinamApi.Infrastructure;
using VovinamApi.Hubs;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args is ["--backup"])
{
    Environment.ExitCode = TournamentBackup.Run();
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.AddTournamentServices();
builder.AddTournamentAuthentication();
builder.AddPortalCors();

var app = builder.Build();
app.InitializeDatabase();
app.UseTournamentExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseCors("PortalFrontend");
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHub<MatchHub>("/hubs/match");
app.MapFallbackToFile("index.html");

app.OpenBrowserOnStartup();
app.Run();
