using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VovinamApi.Services;

// Thiết bị đang giữ từng tên giám định, lưu cạnh cơ sở dữ liệu để vẫn đúng sau khi khởi động lại.
// Chỉ lưu mã băm. Nếu mất tệp này, giám định chọn lại tên, điểm không bị ảnh hưởng.
internal static class JudgeDeviceFile
{
    internal const string Header = "X-Judge-Device";
    private static readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "judge-devices.json");

    internal static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static Dictionary<Guid, string> Read()
    {
        try
        {
            return File.Exists(Path)
                ? JsonSerializer.Deserialize<Dictionary<Guid, string>>(File.ReadAllText(Path)) ?? []
                : [];
        }
        catch (JsonException) { return []; }
    }

    internal static void Write(IReadOnlyDictionary<Guid, string> devices)
    {
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(devices));
        File.Move(temp, Path, true);
    }
}
