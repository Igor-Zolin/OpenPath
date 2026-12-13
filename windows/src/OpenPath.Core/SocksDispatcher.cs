using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace OpenPath.Core;

/// <summary>
/// A loopback-only, session-scoped SOCKS5 front: every accepted CONNECT or
/// UDP ASSOCIATE is forwarded to the next healthy backend SOCKS inbound in
/// round-robin order, while each established flow stays pinned to the backend
/// it chose. Both directions require per-session credentials so only the
/// front sing-box spawned for this connection can reach the backends.
/// </summary>
internal sealed class SocksDispatcher : IDisposable
{
    private const byte Version5 = 5;
    private const byte MethodUserPassword = 2;
    private const byte MethodNoAcceptable = 0xFF;
    private const byte CommandConnect = 1;
    private const byte CommandUdpAssociate = 3;
    private static readonly TimeSpan UnhealthyCooldown = TimeSpan.FromSeconds(30);
    private static readonly byte[] UdpAssociateTarget = [1, 0, 0, 0, 0, 0, 0];

    private sealed class Backend(int port)
    {
        public int Port { get; } = port;
        public DateTimeOffset UnhealthyUntil = DateTimeOffset.MinValue;
    }

    private sealed record BackendLink(TcpClient Client, byte Reply, byte[] Bound);

    private readonly object gate = new();
    private readonly List<Backend> backends;
    private readonly byte[] username;
    private readonly byte[] password;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource shutdown = new();
    private readonly HashSet<IDisposable> tracked = [];
    private readonly Action<string>? log;
    private int rotation;

    private SocksDispatcher(IReadOnlyList<int> backendPorts, string user, string pass, Action<string>? log)
    {
        backends = backendPorts.Select(port => new Backend(port)).ToList();
        username = Encoding.UTF8.GetBytes(user);
        password = Encoding.UTF8.GetBytes(pass);
        this.log = log;
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public int Port { get; }
    public TimeSpan BackendConnectTimeout { get; set; } = TimeSpan.FromSeconds(4);
    public TimeSpan ProbeInterval { get; set; } = TimeSpan.FromSeconds(45);
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(6);
    public string ProbeHost { get; set; } = "www.gstatic.com";
    public int ProbePort { get; set; } = 80;

    public static SocksDispatcher Start(IReadOnlyList<int> backendPorts, string user, string pass, Action<string>? log = null)
    {
        var dispatcher = new SocksDispatcher(backendPorts, user, pass, log);
        _ = Task.Run(dispatcher.AcceptLoopAsync);
        _ = Task.Run(dispatcher.ProbeLoopAsync);
        return dispatcher;
    }

    public void Dispose()
    {
        shutdown.Cancel();
        listener.Stop();
        IDisposable[] resources;
        lock (gate)
        {
            resources = tracked.ToArray();
            tracked.Clear();
        }

        foreach (var resource in resources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception)
            {
            }
        }

        shutdown.Dispose();
    }

    private void Track(IDisposable resource)
    {
        lock (gate)
        {
            tracked.Add(resource);
        }
    }

    private void Untrack(IDisposable resource)
    {
        lock (gate)
        {
            tracked.Remove(resource);
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(shutdown.Token);
                Track(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception) when (shutdown.IsCancellationRequested)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var token = shutdown.Token;
            var stream = client.GetStream();
            await NegotiateAsync(stream, token);
            var (command, destination) = await ReadRequestAsync(stream, token);
            switch (command)
            {
                case CommandConnect:
                    await RelayConnectAsync(stream, destination, token);
                    break;
                case CommandUdpAssociate:
                    await RelayUdpAsync(client, stream, token);
                    break;
                default:
                    await ReplyAsync(stream, 0x07, token);
                    break;
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or IOException or SocketException or InvalidDataException or EndOfStreamException))
        {
            log?.Invoke($"balancer dispatcher: {exception.Message}");
        }
        catch (Exception)
        {
        }
        finally
        {
            Untrack(client);
            client.Dispose();
        }
    }

    private async Task NegotiateAsync(NetworkStream stream, CancellationToken token)
    {
        var head = await ReadExactlyAsync(stream, 2, token);
        if (head[0] != Version5)
        {
            throw new InvalidDataException("SOCKS5 greeting expected.");
        }

        var methods = await ReadExactlyAsync(stream, head[1], token);
        if (!methods.Contains(MethodUserPassword))
        {
            await stream.WriteAsync(new byte[] { Version5, MethodNoAcceptable }, token);
            throw new InvalidDataException("Client did not offer username/password authentication.");
        }

        await stream.WriteAsync(new byte[] { Version5, MethodUserPassword }, token);
        var authHead = await ReadExactlyAsync(stream, 2, token);
        if (authHead[0] != 1)
        {
            throw new InvalidDataException("SOCKS5 authentication expected.");
        }

        var user = await ReadExactlyAsync(stream, authHead[1], token);
        var passLength = await ReadExactlyAsync(stream, 1, token);
        var pass = await ReadExactlyAsync(stream, passLength[0], token);
        var authenticated = user.Length == username.Length && pass.Length == password.Length &&
            CryptographicOperations.FixedTimeEquals(user, username) &&
            CryptographicOperations.FixedTimeEquals(pass, password);
        await stream.WriteAsync(new byte[] { 1, (byte)(authenticated ? 0 : 1) }, token);
        if (!authenticated)
        {
            throw new InvalidDataException("Client authentication failed.");
        }
    }

    private async Task<(byte Command, byte[] Destination)> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var head = await ReadExactlyAsync(stream, 4, token);
        if (head[0] != Version5 || head[2] != 0)
        {
            throw new InvalidDataException("SOCKS5 request expected.");
        }

        var endpoint = await ReadEndpointAsync(stream, head[3], token);
        return (head[1], endpoint);
    }

    private static async Task<byte[]> ReadEndpointAsync(NetworkStream stream, byte type, CancellationToken token)
    {
        byte[] address = type switch
        {
            1 => await ReadExactlyAsync(stream, 4, token),
            4 => await ReadExactlyAsync(stream, 16, token),
            3 => await ReadDomainAsync(stream, token),
            _ => throw new InvalidDataException("Unsupported SOCKS5 address type.")
        };
        var port = await ReadExactlyAsync(stream, 2, token);
        var endpoint = new byte[1 + address.Length + 2];
        endpoint[0] = type;
        address.CopyTo(endpoint, 1);
        port.CopyTo(endpoint, 1 + address.Length);
        return endpoint;
    }

    private static async Task<byte[]> ReadDomainAsync(NetworkStream stream, CancellationToken token)
    {
        var length = (await ReadExactlyAsync(stream, 1, token))[0];
        var domain = await ReadExactlyAsync(stream, length, token);
        var address = new byte[1 + domain.Length];
        address[0] = (byte)domain.Length;
        domain.CopyTo(address, 1);
        return address;
    }

    private static async Task ReplyAsync(NetworkStream stream, byte reply, CancellationToken token) =>
        await stream.WriteAsync(new byte[] { Version5, reply, 0, 1, 0, 0, 0, 0, 0, 0 }, token);

    private static async Task ReplyAsync(NetworkStream stream, byte reply, IPEndPoint bound, CancellationToken token)
    {
        var endpoint = EncodeEndPoint(bound.Address, bound.Port);
        var response = new byte[3 + endpoint.Length];
        response[0] = Version5;
        response[1] = reply;
        endpoint.CopyTo(response, 3);
        await stream.WriteAsync(response, token);
    }

    private IEnumerable<Backend> Rotation()
    {
        lock (gate)
        {
            var live = backends.ToArray();
            if (live.Length == 0)
            {
                return [];
            }

            var now = DateTimeOffset.UtcNow;
            var healthy = live.Where(backend => backend.UnhealthyUntil <= now).ToArray();
            var pool = healthy.Length > 0 ? healthy : live;
            var start = (int)((uint)rotation++ % (uint)pool.Length);
            return Enumerable.Range(0, pool.Length).Select(i => pool[(start + i) % pool.Length]).ToArray();
        }
    }

    private void MarkHealthy(Backend backend)
    {
        lock (gate)
        {
            backend.UnhealthyUntil = DateTimeOffset.MinValue;
        }
    }

    private void MarkUnhealthy(Backend backend)
    {
        lock (gate)
        {
            backend.UnhealthyUntil = DateTimeOffset.UtcNow + UnhealthyCooldown;
        }
    }

    private async Task<BackendLink?> OpenBackendAsync(byte command, byte[] destination, CancellationToken token)
    {
        foreach (var backend in Rotation())
        {
            BackendLink? link = null;
            try
            {
                link = await DialBackendAsync(backend, command, destination, BackendConnectTimeout, token);
                if (link.Reply == 0)
                {
                    MarkHealthy(backend);
                    return link;
                }

                MarkUnhealthy(backend);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                MarkUnhealthy(backend);
            }

            if (link is not null)
            {
                Untrack(link.Client);
                link.Client.Dispose();
            }
        }

        return null;
    }

    private async Task<BackendLink> DialBackendAsync(Backend backend, byte command, byte[] destination, TimeSpan timeout, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        Track(client);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeout);
            await client.ConnectAsync(IPAddress.Loopback, backend.Port, limit.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { Version5, 1, MethodUserPassword }, token);
            var pick = await ReadExactlyAsync(stream, 2, token);
            if (pick[0] != Version5 || pick[1] != MethodUserPassword)
            {
                throw new InvalidDataException("Backend did not select username/password authentication.");
            }

            await stream.WriteAsync(BuildAuthRequest(), token);
            var status = await ReadExactlyAsync(stream, 2, token);
            if (status[0] != 1 || status[1] != 0)
            {
                throw new InvalidDataException("Backend rejected the session credentials.");
            }

            var request = new byte[3 + destination.Length];
            request[0] = Version5;
            request[1] = command;
            destination.CopyTo(request, 3);
            await stream.WriteAsync(request, token);
            var reply = await ReadExactlyAsync(stream, 4, token);
            if (reply[0] != Version5)
            {
                throw new InvalidDataException("Malformed backend reply.");
            }

            var bound = await ReadEndpointAsync(stream, reply[3], token);
            return new BackendLink(client, reply[1], bound);
        }
        catch
        {
            Untrack(client);
            client.Dispose();
            throw;
        }
    }

    private byte[] BuildAuthRequest()
    {
        var request = new byte[3 + username.Length + password.Length];
        request[0] = 1;
        request[1] = (byte)username.Length;
        username.CopyTo(request, 2);
        request[2 + username.Length] = (byte)password.Length;
        password.CopyTo(request, 3 + username.Length);
        return request;
    }

    private async Task RelayConnectAsync(NetworkStream clientStream, byte[] destination, CancellationToken token)
    {
        var link = await OpenBackendAsync(CommandConnect, destination, token);
        if (link is null)
        {
            await ReplyAsync(clientStream, 0x05, token);
            return;
        }

        try
        {
            await ReplyAsync(clientStream, 0x00, token);
            var backendStream = link.Client.GetStream();
            var outgoing = CopySilentlyAsync(clientStream, backendStream, token);
            var incoming = CopySilentlyAsync(backendStream, clientStream, token);
            await Task.WhenAny(outgoing, incoming);
        }
        finally
        {
            Untrack(link.Client);
            link.Client.Dispose();
        }
    }

    private async Task RelayUdpAsync(TcpClient client, NetworkStream clientStream, CancellationToken token)
    {
        var link = await OpenBackendAsync(CommandUdpAssociate, UdpAssociateTarget, token);
        if (link is null)
        {
            await ReplyAsync(clientStream, 0x05, token);
            return;
        }

        using var clientUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var backendUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Track(clientUdp);
        Track(backendUdp);
        try
        {
            var peerAddress = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            backendUdp.Connect(ParseEndPoint(link.Bound));
            var clientEndPoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)clientUdp.Client.LocalEndPoint!).Port);
            await ReplyAsync(clientStream, 0x00, clientEndPoint, token);
            IPEndPoint? datagramSource = null;
            var controlClosed = WaitForCloseAsync(clientStream, token);
            var backendClosed = WaitForCloseAsync(link.Client.GetStream(), token);
            var clientToBackend = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var datagram = await clientUdp.ReceiveAsync(token);
                        if (!datagram.RemoteEndPoint.Address.Equals(peerAddress))
                        {
                            continue;
                        }

                        datagramSource ??= datagram.RemoteEndPoint;
                        if (datagram.Buffer.Length < 6 || datagram.Buffer[2] != 0)
                        {
                            continue; // SOCKS UDP fragments are not relayed.
                        }

                        await backendUdp.SendAsync(datagram.Buffer, token);
                    }
                }
                catch (Exception)
                {
                }
            });
            var backendToClient = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var datagram = await backendUdp.ReceiveAsync(token);
                        if (datagramSource is { } source)
                        {
                            await clientUdp.SendAsync(datagram.Buffer, source, token);
                        }
                    }
                }
                catch (Exception)
                {
                }
            });
            await Task.WhenAny(controlClosed, backendClosed, clientToBackend, backendToClient);
        }
        finally
        {
            Untrack(clientUdp);
            Untrack(backendUdp);
            Untrack(link.Client);
            link.Client.Dispose();
        }
    }

    private static async Task WaitForCloseAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[16];
        try
        {
            while (await stream.ReadAsync(buffer, token) > 0)
            {
            }
        }
        catch (Exception)
        {
        }
    }

    private async Task ProbeLoopAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(ProbeInterval, shutdown.Token);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                return;
            }

            Backend[] targets;
            lock (gate)
            {
                targets = backends.ToArray();
            }

            await Task.WhenAll(targets.Select(ProbeAsync));
        }
    }

    private async Task ProbeAsync(Backend backend)
    {
        if (shutdown.IsCancellationRequested)
        {
            return;
        }

        BackendLink? link = null;
        try
        {
            link = await DialBackendAsync(backend, CommandConnect, EncodeEndPoint(ProbeHost, ProbePort), ProbeTimeout, shutdown.Token);
            if (link.Reply != 0)
            {
                throw new InvalidDataException($"probe refused (0x{link.Reply:X2})");
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            limit.CancelAfter(ProbeTimeout);
            var stream = link.Client.GetStream();
            var request = Encoding.ASCII.GetBytes($"GET /generate_204 HTTP/1.1\r\nHost: {ProbeHost}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(request, limit.Token);
            var line = await ReadAsciiLineAsync(stream, limit.Token);
            if (!line.StartsWith("HTTP/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("probe reply was not HTTP");
            }

            MarkHealthy(backend);
        }
        catch (Exception) when (!shutdown.IsCancellationRequested)
        {
            MarkUnhealthy(backend);
        }
        finally
        {
            if (link is not null)
            {
                Untrack(link.Client);
                link.Client.Dispose();
            }
        }
    }

    private static async Task<string> ReadAsciiLineAsync(NetworkStream stream, CancellationToken token)
    {
        var builder = new StringBuilder();
        var buffer = new byte[1];
        while (builder.Length < 512)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0)
            {
                break;
            }

            var character = (char)buffer[0];
            if (character == '\n')
            {
                break;
            }

            builder.Append(character);
        }

        return builder.ToString().TrimEnd('\r');
    }

    private static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token);
        return buffer;
    }

    private static async Task CopySilentlyAsync(Stream source, Stream destination, CancellationToken token)
    {
        try
        {
            await source.CopyToAsync(destination, token);
        }
        catch (Exception)
        {
        }
    }

    private static byte[] EncodeEndPoint(string host, int port)
    {
        if (!IPAddress.TryParse(host, out var address))
        {
            var name = Encoding.UTF8.GetBytes(host);
            if (name.Length > 255)
            {
                throw new ArgumentException("Host name is too long for a SOCKS5 request.", nameof(host));
            }

            var domainEndpoint = new byte[name.Length + 4];
            domainEndpoint[0] = 3;
            domainEndpoint[1] = (byte)name.Length;
            name.CopyTo(domainEndpoint, 2);
            WritePort(domainEndpoint, name.Length + 2, port);
            return domainEndpoint;
        }

        return EncodeEndPoint(address, port);
    }

    private static byte[] EncodeEndPoint(IPAddress address, int port)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork && address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            throw new ArgumentException("Only IPv4/IPv6 endpoints are supported.", nameof(address));
        }

        var bytes = address.GetAddressBytes();
        var endpoint = new byte[3 + bytes.Length];
        endpoint[0] = (byte)(bytes.Length == 4 ? 1 : 4);
        bytes.CopyTo(endpoint, 1);
        WritePort(endpoint, 1 + bytes.Length, port);
        return endpoint;
    }

    private static IPEndPoint ParseEndPoint(byte[] endpoint)
    {
        var port = endpoint[^2] << 8 | endpoint[^1];
        var address = endpoint[0] switch
        {
            1 when endpoint.Length == 7 => new IPAddress(endpoint.AsSpan(1, 4).ToArray()),
            4 when endpoint.Length == 19 => new IPAddress(endpoint.AsSpan(1, 16).ToArray()),
            3 => IPAddress.Loopback, // Backends bind loopback; a domain BND is treated as such.
            _ => throw new InvalidDataException("Unsupported SOCKS5 bound address.")
        };
        return new IPEndPoint(address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ? IPAddress.Loopback : address, port);
    }

    private static void WritePort(byte[] buffer, int offset, int port)
    {
        buffer[offset] = (byte)(port >> 8);
        buffer[offset + 1] = (byte)port;
    }
}
