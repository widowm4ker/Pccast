using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PcCast;

public sealed record TvInfo(string Name, string Address, int Port)
{
    public override string ToString() => $"{Name} ({Address})";
}

public static class Discovery
{
    public const int DiscoveryPort = 48899;
    public const int DefaultControlPort = 48900;

    /// <summary>Рассылает широковещательный запрос и собирает ответы ТВ в течение timeoutMs.</summary>
    public static async Task<List<TvInfo>> ScanAsync(int timeoutMs = 1500)
    {
        var found = new Dictionary<string, TvInfo>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        try
        {
            // Windows: не получать SocketException на ICMP «порт недоступен» от узлов без приёмника.
            udp.Client.IOControl(unchecked((int)0x9800000C), new byte[] { 0 }, null);
        }
        catch
        {
        }

        var payload = Encoding.UTF8.GetBytes("PCCAST_DISCOVER");
        foreach (var target in BroadcastAddresses())
        {
            try
            {
                await udp.SendAsync(payload, payload.Length, new IPEndPoint(target, DiscoveryPort));
            }
            catch
            {
            }
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            using var cts = new CancellationTokenSource(remaining);
            try
            {
                var result = await udp.ReceiveAsync(cts.Token);
                using var doc = JsonDocument.Parse(result.Buffer);
                var root = doc.RootElement;
                if (root.TryGetProperty("app", out var app) && app.GetString() == "pccast")
                {
                    var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "ТВ" : "ТВ";
                    var port = root.TryGetProperty("port", out var p) ? p.GetInt32() : DefaultControlPort;
                    var ip = result.RemoteEndPoint.Address.ToString();
                    found[ip] = new TvInfo(name, ip, port);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                // продолжаем слушать
            }
            catch (JsonException)
            {
                // чужой ответ — игнорируем
            }
        }
        return found.Values.ToList();
    }

    private static IEnumerable<IPAddress> BroadcastAddresses()
    {
        var result = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var bc = new byte[4];
                for (var i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                result.Add(new IPAddress(bc));
            }
        }
        return result;
    }
}
