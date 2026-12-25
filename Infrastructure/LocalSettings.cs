using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration.Json;

namespace VovinamApi.Infrastructure;

// Khóa JWT và tài khoản quản trị nằm trong appsettings.Local.json ngay trên máy chạy giải.
// Tệp này không vào git và không đi kèm bản phát hành. Thiếu giá trị nào thì tự sinh giá trị đó.
internal static class LocalSettings
{
    private const string FileName = "appsettings.Local.json";

    internal static void AddLocalSettings(this WebApplicationBuilder builder)
    {
        var root = builder.Environment.ContentRootPath;
        if (!File.Exists(Path.Combine(root, "appsettings.json"))) root = AppContext.BaseDirectory;
        var path = Path.Combine(root, FileName);
        EnsureSecrets(path, builder.Configuration);

        // Đè lên các tệp appsettings, để khóa JWT cũ còn sót ở bản đã cài không còn tác dụng.
        // Biến môi trường và tham số dòng lệnh vẫn được ưu tiên hơn.
        var source = new JsonConfigurationSource { Path = path, Optional = false };
        source.ResolveFileProvider();
        IList<IConfigurationSource> sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        var last = sources.ToList().FindLastIndex(s =>
            s is JsonConfigurationSource { Path: string name } && name.StartsWith("appsettings"));
        sources.Insert(last + 1, source);
    }

    private static void EnsureSecrets(string path, IConfiguration config)
    {
        var settings = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new InvalidDataException($"{path} không đúng định dạng JSON.")
            : new JsonObject();
        var changed = false;

        if (settings["Jwt"] is not JsonObject jwt) settings["Jwt"] = jwt = new JsonObject();
        if (string.IsNullOrWhiteSpace((string?)jwt["Key"]))
        {
            jwt["Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
            changed = true;
        }

        var admin = settings["AdminAuth"] as JsonObject;
        if (string.IsNullOrEmpty(config["AdminAuth:Password"]) && string.IsNullOrEmpty((string?)admin?["Password"]))
        {
            if (admin is null) settings["AdminAuth"] = admin = new JsonObject();
            if (string.IsNullOrWhiteSpace((string?)admin["Username"])) admin["Username"] = "admin";
            admin["Password"] = RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 10);
            changed = true;
            Console.WriteLine($"Đã tạo mật khẩu quản trị. Mở tệp {path} để xem hoặc đổi.");
        }

        if (changed)
            File.WriteAllText(path, settings.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
    }
}
