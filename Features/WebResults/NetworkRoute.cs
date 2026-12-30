using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace VovinamApi.Services;

// Một đường ra internet qua đúng một card mạng: vừa hỏi địa chỉ web, vừa nối tới web qua card đó.
// Bộ phát Wi-Fi của giải không có internet thường tự trả lời thay mọi địa chỉ web, nên không dùng chung
// cách hỏi địa chỉ của Windows được.
internal sealed record NetworkRoute(IPAddress Local, IPAddress[] NameServers)
{
    private static readonly TimeSpan NameTimeout = TimeSpan.FromSeconds(3);

    internal static IEnumerable<NetworkRoute> All() =>
        from card in NetworkInterface.GetAllNetworkInterfaces()
        where card.OperationalStatus == OperationalStatus.Up && card.NetworkInterfaceType != NetworkInterfaceType.Loopback
        let ip = card.GetIPProperties()
        let gateways = ip.GatewayAddresses.Select(g => g.Address).Where(IsUsable).ToArray()
        let local = ip.UnicastAddresses.Select(a => a.Address).FirstOrDefault(IsUsable)
        where local is not null && gateways.Length > 0
        select new NetworkRoute(local, [.. ip.DnsAddresses.Where(IsUsable).Concat(gateways).Distinct()]);

    private static bool IsUsable(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any);

    internal async ValueTask<Stream> ConnectAsync(DnsEndPoint target, CancellationToken token)
    {
        var addresses = IPAddress.TryParse(target.Host, out var literal) ? [literal] : await ResolveAsync(target.Host, token);
        SocketException? error = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                socket.Bind(new IPEndPoint(Local, 0));
                await socket.ConnectAsync(new IPEndPoint(address, target.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                if (ex is not SocketException failed) throw;
                error = failed;
            }
        }
        throw error ?? new SocketException((int)SocketError.HostNotFound);
    }

    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        var query = NameQuery(host);
        foreach (var server in NameServers)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(NameTimeout);
            try
            {
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Bind(new IPEndPoint(Local, 0));
                await udp.ConnectAsync(new IPEndPoint(server, 53), limit.Token);
                await udp.SendAsync(query, limit.Token);
                var reply = new byte[4096];
                var length = await udp.ReceiveAsync(reply, limit.Token);
                if (length > 12 && reply.AsSpan(0, 2).SequenceEqual(query.AsSpan(0, 2))
                    && Addresses(reply.AsSpan(0, length)) is { Length: > 0 } found) return found;
            }
            catch (Exception ex) when (ex is SocketException or IndexOutOfRangeException or ArgumentOutOfRangeException
                || ex is OperationCanceledException && !token.IsCancellationRequested) { } // Thử máy chủ tên miền kế tiếp.
        }
        return [];
    }

    // Câu hỏi DNS nhỏ nhất: mã ngẫu nhiên, một câu hỏi, xin địa chỉ IPv4 (loại A) của tên miền.
    private static byte[] NameQuery(string host)
    {
        var query = new List<byte>(RandomNumberGenerator.GetBytes(2)) { 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in host.TrimEnd('.').Split('.'))
        {
            query.Add((byte)label.Length);
            query.AddRange(Encoding.ASCII.GetBytes(label));
        }
        query.AddRange([0, 0, 1, 0, 1]);
        return [.. query];
    }

    private static IPAddress[] Addresses(ReadOnlySpan<byte> reply)
    {
        var found = new List<IPAddress>();
        var at = 12;
        for (var n = BinaryPrimitives.ReadUInt16BigEndian(reply[4..]); n > 0; n--) at = SkipName(reply, at) + 4;
        for (var n = BinaryPrimitives.ReadUInt16BigEndian(reply[6..]); n > 0; n--)
        {
            at = SkipName(reply, at);
            var type = BinaryPrimitives.ReadUInt16BigEndian(reply[at..]);
            var size = BinaryPrimitives.ReadUInt16BigEndian(reply[(at + 8)..]);
            if (type == 1 && size == 4) found.Add(new IPAddress(reply.Slice(at + 10, 4)));
            at += 10 + size;
        }
        return [.. found];
    }

    // Tên là các đoạn có độ dài đứng trước, hết bằng số 0 hoặc bằng 2 byte trỏ tới chỗ đã viết.
    private static int SkipName(ReadOnlySpan<byte> reply, int at)
    {
        while (reply[at] is > 0 and < 0xC0) at += reply[at] + 1;
        return at + (reply[at] == 0 ? 1 : 2);
    }
}
