using System.Text.Json;
using System.Text.Json.Serialization;

namespace VovinamApi.Infrastructure;

// Giữ nguyên định dạng JSON. Đọc từng ảnh vào tệp tạm, chỉ giữ vị trí và độ dài trong RAM.
internal sealed class TournamentArchiveFile
{
    internal const long MaxBytes = 8L * 1024 * 1024 * 1024;
    internal const int MaxImageBytes = 5 * 1024 * 1024;
    public string? DinhDang { get; init; }
    public int PhienBan { get; init; }
    public DateTimeOffset? XuatLuc { get; init; }
    public Dictionary<string, JsonElement[]>? DuLieu { get; init; }
    public Dictionary<string, ImageLocation>? Anh { get; init; }
    public int? SoAnh { get; init; }

    internal static FileStream TemporaryFile() => new(
        Path.Combine(Path.GetTempPath(), $"vovinam-{Guid.NewGuid():N}.tmp"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
        FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);

    internal static async Task<TournamentArchiveFile> ParseAsync(Stream input, Stream images, CancellationToken token)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new ImageReader(images) },
        };
        var file = await JsonSerializer.DeserializeAsync<TournamentArchiveFile>(input, options, token)
            ?? throw new JsonException();
        if (file.SoAnh is int expected && expected != (file.Anh?.Count ?? 0))
            throw new InvalidDataException("Số ảnh trong tệp không khớp với lần xuất. Hãy kiểm tra bản sao lưu.");
        await images.FlushAsync(token);
        return file;
    }

    internal readonly record struct ImageLocation(long Offset, int Length);

    private sealed class ImageReader(Stream images) : JsonConverter<ImageLocation>
    {
        public override ImageLocation Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || !reader.TryGetBytesFromBase64(out var bytes)
                || bytes.Length is 0 or > MaxImageBytes)
                throw new InvalidDataException("Tệp có ảnh bị hỏng hoặc vượt quá 5 MiB.");

            var location = new ImageLocation(images.Position, bytes.Length);
            images.Write(bytes);
            return location;
        }

        public override void Write(Utf8JsonWriter writer, ImageLocation value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }
}
