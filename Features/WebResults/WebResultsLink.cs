using System.Text.Json;

namespace VovinamApi.Services;

// Nơi nhận kết quả trên web. Lưu cạnh cơ sở dữ liệu, không nằm trong tệp dữ liệu giải tải về.
internal sealed record WebResultsLink(Uri Url, string Key)
{
    // Giải đang được gửi, trống là đã tắt. Đặt lại giải hoặc nhập giải khác thì mã giải đổi, nên phần mềm
    // không tự đưa dữ liệu của giải khác đè lên kết quả đang hiện trên web.
    public Guid? TournamentId { get; init; }
    // Đổi mỗi lần bật, để web chỉ nhận từ máy được bật sau cùng.
    public Guid Source { get; init; }
    // Web chưa trả lời lần nào kể từ lúc bật.
    public bool TakeOver { get; init; }
    public string Machine { get; init; } = Environment.MachineName;

    private static readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "web-results.json");

    // Mã kết nối gồm địa chỉ nhận kết quả và khóa ký: "https://vidu.vn/wp-json/vectorsport/v1/ket-qua#khoa".
    internal static WebResultsLink? Parse(string? code) =>
        Uri.TryCreate(code?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Fragment.Length > 20
            ? new(new Uri(uri.GetLeftPart(UriPartial.Query)), uri.Fragment[1..])
            : null;

    internal static WebResultsLink? Read()
    {
        // Tệp hỏng thì coi như chưa kết nối, BTC dán lại mã. Không được để phần mềm không mở lên vì tệp này.
        try
        {
            var link = File.Exists(Path) ? JsonSerializer.Deserialize<WebResultsLink>(File.ReadAllText(Path)) : null;
            // Chép cả thư mục sang máy dự phòng thì máy đó phải được bật riêng, nếu không sẽ đưa kết quả cũ đè lên web.
            return link is null || link.Machine == Environment.MachineName ? link
                : link with { TournamentId = null, Machine = Environment.MachineName };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    internal void Write()
    {
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, Path, true);
    }
}
