using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VovinamApi.Services;

// Máy chủ giải thường nối hai mạng: mạng LAN không có internet và điện thoại phát 4G. Windows có thể chọn
// nhầm mạng LAN. Vì vậy thử lần lượt từng mạng đến khi đúng trang web trả lời, rồi nhớ mạng đó cho lần sau.
internal sealed class WebResultsClient
{
    // Code trống là web đã nhận. Revision là số hiệu web đang giữ, chỉ có khi web báo gói vừa gửi bị cũ.
    // Page là địa chỉ trang kết quả cho mọi người xem.
    internal sealed record Reply(string? Code, string Message, long Revision, string? Page);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8), RequestTimeout = TimeSpan.FromSeconds(25);
    private IPAddress? _lastLocal;

    internal async Task<Reply> SendAsync(Uri url, string body, CancellationToken token)
    {
        var problem = $"Chưa tới được {url.Host}. Kiểm tra internet của máy chủ, ví dụ điện thoại phát 4G còn nối không.";
        // Đường trống là để Windows tự chọn. Đường dùng được lần trước đứng đầu, các đường khác giữ nguyên thứ tự.
        var routes = NetworkRoute.All().Prepend(null).OrderByDescending(r => Equals(r?.Local, _lastLocal)).ToList();
        foreach (var route in routes)
            try
            {
                var (status, text) = await PostAsync(url, body, route, token);
                if (Read(text) is { } reply)
                {
                    _lastLocal = route?.Local;
                    return reply;
                }
                problem = $"Có phản hồi (mã {(int)status}) nhưng không phải từ chức năng nhận kết quả của {url.Host}. " +
                    "Có thể web đã đổi địa chỉ, hosting chặn phần mềm, hoặc mạng đang đòi đăng nhập.";
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || ex is OperationCanceledException && !token.IsCancellationRequested) { }
        return new("khong_toi_duoc", problem, 0, null);
    }

    private static async Task<(HttpStatusCode, string)> PostAsync(Uri url, string body, NetworkRoute? route, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = ConnectTimeout };
        if (route is not null)
        {
            handler.UseProxy = false;
            handler.ConnectCallback = (context, stop) => route.ConnectAsync(context.DnsEndPoint, stop);
        }
        using var http = new HttpClient(handler) { Timeout = RequestTimeout };
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.UserAgent.ParseAdd("VovinamTournament/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        // Trả lời của web chỉ vài trăm byte. Trang chặn hoặc trang đăng nhập có thể dài, không cần đọc hết.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(RequestTimeout);
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        var buffer = new byte[16 * 1024];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token);
        return (response.StatusCode, Encoding.UTF8.GetString(buffer, 0, length));
    }

    // Trống nếu không phải trả lời của WordPress. Trang đăng nhập Wi-Fi hay trang chặn của hosting cũng có thể báo mã 200.
    private static Reply? Read(string text)
    {
        JsonObject? json;
        try { json = JsonNode.Parse(text.Trim('\uFEFF', ' ', '\r', '\n')) as JsonObject; }
        catch (JsonException) { return null; }
        string? Text(string name) => json?[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        if (json?["daNhan"] is JsonValue received && received.TryGetValue(out bool ok) && ok)
            return new(null, "", 0, Text("trang"));
        if (Text("code") is not { } code) return null;
        var message = Text("message") ?? code;
        return new(code, code == "rest_no_route"
                ? "Trang web chưa có chức năng nhận kết quả. Hãy cập nhật giao diện web."
                : code.StartsWith("vs_") ? message : $"Web không nhận kết quả: {message}",
            json?["data"] is JsonObject data && data["soHieu"] is JsonValue held && held.TryGetValue(out long revision) ? revision : 0, null);
    }
}
