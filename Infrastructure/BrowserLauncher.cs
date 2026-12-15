using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace VovinamApi.Infrastructure;

internal static class BrowserLauncher
{
    internal static void OpenBrowserOnStartup(this WebApplication app)
    {
        // Cho phép chạy kiểm thử tự động mà không mở cửa sổ. Mặc định vẫn tự mở.
        if (!app.Configuration.GetValue("LaunchBrowser", true)) return;

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            try
            {
                var urlDauTien = app.Urls.FirstOrDefault();
                var port = urlDauTien != null && Uri.TryCreate(urlDauTien, UriKind.Absolute, out var uri)
                    ? uri.Port
                    : 2004; 
                var host = LayIpLan() ?? "localhost";
                var duongDanMo = $"http://{host}:{port}/";
                Process.Start(new ProcessStartInfo(duongDanMo) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex,
                    "Không tự mở được trình duyệt — vào tay địa chỉ http://localhost:2004/ nếu cần.");
            }
        });
    }

    private static string? LayIpLan()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 65530);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch
        {
            return null;
        }
    }
}
