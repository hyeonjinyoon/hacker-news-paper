using System.Net;
using System.Net.Sockets;

namespace HnPaper.Web.Services;

public static class PublicNetwork
{
    public sealed class RefusedException(string host)
        : IOException($"Refused to connect to {host}: it isn't a public internet address.");

    private static readonly TimeSpan PerAddressTimeout = TimeSpan.FromSeconds(8);

    public static bool IsRefusal(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is RefusedException)
                return true;
        }
        return false;
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] switch
            {
                0 or 10 or 127 => false,
                100 => (b[1] & 0xC0) != 64,
                169 => b[1] != 254,
                172 => (b[1] & 0xF0) != 16,
                192 => b[1] != 168 && !(b[1] == 0 && b[2] is 0 or 2),
                198 => (b[1] & 0xFE) != 18 && !(b[1] == 51 && b[2] == 100),
                203 => !(b[1] == 0 && b[2] == 113),
                >= 224 => false,
                _ => true,
            };
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0)
            return IsPublic(new IPAddress(b.AsSpan(12, 4)));

        return (b[0] & 0xE0) == 0x20
            && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8);
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);

    public static async Task<bool> IsPublicHostAsync(string host, CancellationToken ct)
    {
        try
        {
            return (await ResolveAsync(host, ct)).Any(IsPublic);
        }
        catch (SocketException)
        {
            return true;
        }
    }

    public static async Task<Socket> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var allowed = (await ResolveAsync(host, ct)).Where(IsPublic).ToArray();
        if (allowed.Length == 0)
            throw new RefusedException(host);

        Exception? last = null;
        foreach (var address in allowed)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(PerAddressTimeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
                return socket;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                last = e;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new IOException($"Couldn't connect to {host}:{port}", last);
    }

    public static async ValueTask<Stream> ConnectCallback(SocketsHttpConnectionContext context, CancellationToken ct) =>
        new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct), ownsSocket: true);
}

public sealed class PublicOnlyProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    public PublicOnlyProxy()
    {
        _listener.Start();
        Server = $"socks5://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptAsync();
    }

    public string Server { get; }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var ct = _stop.Token;
        using var connection = client;
        try
        {
            var browser = client.GetStream();

            var head = new byte[2];
            await browser.ReadExactlyAsync(head, ct);
            if (head[0] != 5)
                return;
            await browser.ReadExactlyAsync(new byte[head[1]], ct);
            await browser.WriteAsync(new byte[] { 5, 0 }, ct);

            var request = new byte[4];
            await browser.ReadExactlyAsync(request, ct);
            string host;
            switch (request[3])
            {
                case 1 or 4:
                    var raw = new byte[request[3] == 1 ? 4 : 16];
                    await browser.ReadExactlyAsync(raw, ct);
                    host = new IPAddress(raw).ToString();
                    break;
                case 3:
                    var length = new byte[1];
                    await browser.ReadExactlyAsync(length, ct);
                    var name = new byte[length[0]];
                    await browser.ReadExactlyAsync(name, ct);
                    host = System.Text.Encoding.ASCII.GetString(name);
                    break;
                default:
                    await ReplyAsync(8);
                    return;
            }
            var port = new byte[2];
            await browser.ReadExactlyAsync(port, ct);
            if (request[1] != 1)
            {
                await ReplyAsync(7);
                return;
            }

            Socket socket;
            try
            {
                socket = await PublicNetwork.ConnectAsync(host, (port[0] << 8) | port[1], ct);
            }
            catch (PublicNetwork.RefusedException)
            {
                await ReplyAsync(2);
                return;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await ReplyAsync(4);
                return;
            }

            using var site = new NetworkStream(socket, ownsSocket: true);
            await ReplyAsync(0);
            await Task.WhenAll(PumpAsync(browser, site, socket), PumpAsync(site, browser, client.Client));

            Task ReplyAsync(byte code) => browser.WriteAsync(new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }, ct).AsTask();

            async Task PumpAsync(Stream from, Stream to, Socket toSocket)
            {
                await from.CopyToAsync(to, ct);
                toSocket.Shutdown(SocketShutdown.Send);
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
