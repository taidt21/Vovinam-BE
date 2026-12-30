using VovinamApi.Infrastructure;
using VovinamApi.Hubs;

Console.OutputEncoding = System.Text.Encoding.UTF8;
FileStream owner;
try { owner = TournamentDatabase.AcquireOwner(); }
catch (IOException ex)
{
    Console.Error.WriteLine(ex.Message);
    Environment.ExitCode = 1;
    return;
}
using var databaseLock = owner;
if (args is ["--backup"])
{
    Environment.ExitCode = TournamentBackup.Run();
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.AddLocalSettings();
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
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = file => VovinamApi.Services.ImageFiles.ProtectUploads(file.Context) });
app.UseCors("PortalFrontend");
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHub<MatchHub>("/hubs/match");
app.MapFallbackToFile("index.html");

app.OpenBrowserOnStartup();
app.Run();
