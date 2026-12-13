using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using OpenPath.Core;

internal static class BalancingTests
{
    private const string FrontSource = """
        {
          "log": { "level": "info" },
          "dns": { "servers": [{ "tag": "dns", "type": "local" }] },
          "inbounds": [{ "type": "tun", "tag": "tun-in", "stack": "mixed" }],
          "outbounds": [
            { "type": "vless", "tag": "proxy", "server": "a.example.com", "server_port": 443, "uuid": "u" },
            { "type": "direct", "tag": "direct" }
          ],
          "route": { "rules": [{ "ip_is_private": true, "outbound": "direct" }], "final": "proxy" }
        }
        """;

    public static async Task RunAsync()
    {
        CheckFrontConfig();
        CheckHubConfig();
        CheckPeerDedupe();
        await CheckDispatcherAsync();
    }

    private static void CheckFrontConfig()
    {
        var front = SingBoxBalancer.ParseConfig(SingBoxBalancer.CreateFrontConfigJson(FrontSource, 45678, "user", "pass"));
        var outbounds = front["outbounds"]!.AsArray();
        Assert(outbounds.Count == 2, "Front config must preserve every outbound.");
        var proxy = outbounds[0]!.AsObject();
        Assert(proxy["type"]!.GetValue<string>() == "socks", "Front proxy outbound must become SOCKS.");
        Assert(proxy["tag"]!.GetValue<string>() == "proxy", "Front proxy tag must be preserved for route rules.");
        Assert(proxy["server"]!.GetValue<string>() == "127.0.0.1", "Front proxy must target the loopback dispatcher.");
        Assert(proxy["server_port"]!.GetValue<int>() == 45678, "Front proxy must point at the dispatcher port.");
        Assert(proxy["username"]!.GetValue<string>() == "user" && proxy["password"]!.GetValue<string>() == "pass",
            "Front proxy must authenticate to the dispatcher.");
        Assert(front["inbounds"]!.AsArray().Single()!["type"]!.GetValue<string>() == "tun",
            "Front inbound must be preserved.");
        Assert(front["route"]!["final"]!.GetValue<string>() == "proxy",
            "Front route final must keep routing via the proxy tag.");
        Assert(front["route"]!["rules"]!.AsArray().Count == 1, "Front exclusion rules must be preserved.");
        Assert(front["dns"]!["servers"]!.AsArray().Count == 1, "Front DNS settings must be preserved.");
        Assert(SingBoxBalancer.HasInbound(FrontSource, "tun"), "TUN inbound detection failed.");
        Assert(!SingBoxBalancer.HasInbound(FrontSource, "mixed"), "Mixed inbound detection gave a false positive.");
        Console.WriteLine("PASS: balanced front config keeps routing/DNS and points the proxy outbound at the dispatcher");
    }

    private static void CheckHubConfig()
    {
        var peerA = (JsonObject)JsonNode.Parse(
            """{"type":"vless","tag":"proxy","server":"a.example.com","server_port":443,"uuid":"a"}""")!;
        var peerB = (JsonObject)JsonNode.Parse(
            """{"type":"vless","tag":"proxy","server":"b.example.com","server_port":444,"uuid":"b"}""")!;
        var hub = SingBoxBalancer.ParseConfig(SingBoxBalancer.CreateHubConfigJson([peerA, peerB], [41001, 41002], "u", "p"));
        var inbounds = hub["inbounds"]!.AsArray();
        Assert(inbounds.Count == 2, "Hub config must expose one SOCKS inbound per server.");
        var inbound = inbounds[0]!.AsObject();
        Assert(inbound["type"]!.GetValue<string>() == "socks", "Hub inbounds must be SOCKS.");
        Assert(inbound["listen"]!.GetValue<string>() == "127.0.0.1", "Hub inbounds must be loopback only.");
        Assert(inbound["listen_port"]!.GetValue<int>() == 41001, "Hub inbound port mismatch.");
        var user = inbound["users"]!.AsArray().Single()!.AsObject();
        Assert(user["username"]!.GetValue<string>() == "u" && user["password"]!.GetValue<string>() == "p",
            "Hub inbounds must require the session credentials.");
        var outbounds = hub["outbounds"]!.AsArray().OfType<JsonObject>().ToArray();
        Assert(outbounds.Length == 3, "Hub must carry both VLESS outbounds plus direct.");
        Assert(outbounds[0]["tag"]!.GetValue<string>() == "balance-out-0" &&
            outbounds[0]["server"]!.GetValue<string>() == "a.example.com", "First hub outbound must keep server A.");
        Assert(outbounds[1]["tag"]!.GetValue<string>() == "balance-out-1" &&
            outbounds[1]["server"]!.GetValue<string>() == "b.example.com", "Second hub outbound must keep server B.");
        Assert(outbounds[0]["domain_resolver"]!.GetValue<string>() == "local",
            "Hub outbounds must resolve server domains locally.");
        var rules = hub["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToArray();
        Assert(rules.Length == 2, "Hub must route every inbound to its own outbound.");
        Assert(rules[0]["inbound"]!.AsArray().Single()!.GetValue<string>() == "balance-in-0" &&
            rules[0]["outbound"]!.GetValue<string>() == "balance-out-0", "Hub inbound-to-outbound mapping is wrong.");
        Assert(rules[1]["inbound"]!.AsArray().Single()!.GetValue<string>() == "balance-in-1" &&
            rules[1]["outbound"]!.GetValue<string>() == "balance-out-1", "Hub inbound-to-outbound mapping is wrong.");
        Assert(hub["route"]!["final"]!.GetValue<string>() == "balance-out-0", "Hub route final mismatch.");
        Assert(hub["route"]!["auto_detect_interface"]!.GetValue<bool>(),
            "Hub outbound sockets must bypass the front TUN.");
        Console.WriteLine("PASS: balancer hub maps each authenticated SOCKS inbound to its own server");
    }

    private static void CheckPeerDedupe()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ssh-env-balance-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var first = Path.Combine(directory, "a.json");
            var second = Path.Combine(directory, "b.json");
            var third = Path.Combine(directory, "c.json");
            File.WriteAllText(first, FrontSource);
            File.WriteAllText(second, FrontSource);
            File.WriteAllText(third, FrontSource.Replace("a.example.com", "b.example.com"));
            var peerA = SingBoxBalancer.ReadPeerOutbound(first);
            var peerB = SingBoxBalancer.ReadPeerOutbound(second);
            var peerC = SingBoxBalancer.ReadPeerOutbound(third);
            Assert(peerA is not null && peerB is not null && peerC is not null, "Peer extraction failed.");
            Assert(peerA.Key == peerB.Key, "Identical servers must share a dedupe key.");
            Assert(peerA.Key != peerC.Key, "Different servers must have different dedupe keys.");
            Assert(peerC.Description == "b.example.com:443", "Peer description mismatch.");
            File.WriteAllText(Path.Combine(directory, "broken.json"), "not json");
            Assert(SingBoxBalancer.ReadPeerOutbound(Path.Combine(directory, "broken.json")) is null,
                "An unreadable config must be skipped, not crash balancing.");
            Console.WriteLine("PASS: peer extraction dedupes identical servers and skips unreadable configs");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task CheckDispatcherAsync()
    {
        const string user = "u1";
        const string pass = "s3cret";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var backendA = new FakeBackend(0x41, user, pass);
        using var backendB = new FakeBackend(0x42, user, pass);
        using var dispatcher = SocksDispatcher.Start([backendA.Port, backendB.Port], user, pass);
        dispatcher.ProbeInterval = Timeout.InfiniteTimeSpan;

        var first = await ConnectViaDispatcherAsync(dispatcher.Port, user, pass, token);
        var second = await ConnectViaDispatcherAsync(dispatcher.Port, user, pass, token);
        var third = await ConnectViaDispatcherAsync(dispatcher.Port, user, pass, token);
        Assert(first.Marker == 0x41 && second.Marker == 0x42 && third.Marker == 0x41,
            "New flows must rotate across backends in round-robin order.");
        Assert(backendA.LastDestination is not null && DecodeDestination(backendA.LastDestination) == "example.com:443",
            "The requested domain and port must be forwarded verbatim to the backend.");
        var payload = "ping"u8.ToArray();
        await first.Stream.WriteAsync(payload, token);
        Assert((await ReadExactlyAsync(first.Stream, payload.Length, token)).SequenceEqual(payload),
            "An established flow must stay pinned to its backend.");
        first.Client.Dispose();
        second.Client.Dispose();
        third.Client.Dispose();
        Console.WriteLine("PASS: dispatcher rotates new flows and keeps established flows pinned");

        var (control, udp, udpPort) = await AssociateViaDispatcherAsync(dispatcher.Port, user, pass, token);
        var datagram = BuildUdpDatagram("example.com", 53, "dns-query"u8.ToArray());
        await udp.SendAsync(datagram, new IPEndPoint(IPAddress.Loopback, udpPort), token);
        var response = await udp.ReceiveAsync(token);
        Assert(response.Buffer.SequenceEqual(datagram), "UDP datagrams must round-trip through the chosen backend.");
        udp.Dispose();
        control.Dispose();
        Console.WriteLine("PASS: UDP associate relays datagrams through a backend");

        backendA.Stop();
        var next = await ConnectViaDispatcherAsync(dispatcher.Port, user, pass, token);
        Assert(next.Marker == 0x42, "A dead backend must be skipped.");
        next.Client.Dispose();
        Console.WriteLine("PASS: dispatcher skips a backend that stopped accepting connections");

        var rejected = new TcpClient();
        await rejected.ConnectAsync(IPAddress.Loopback, dispatcher.Port, token);
        var rejectedStream = rejected.GetStream();
        await rejectedStream.WriteAsync(new byte[] { 5, 1, 2 }, token);
        await ReadExactlyAsync(rejectedStream, 2, token);
        await rejectedStream.WriteAsync(BuildAuth(user, "wrong"), token);
        var status = await ReadExactlyAsync(rejectedStream, 2, token);
        Assert(status[1] == 1, "Invalid credentials must be rejected.");
        rejected.Dispose();
        Console.WriteLine("PASS: unauthenticated clients are rejected");
    }

    private static async Task<(TcpClient Client, NetworkStream Stream, byte Marker)> ConnectViaDispatcherAsync(
        int port, string user, string pass, CancellationToken token)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 2 }, token);
        Assert((await ReadExactlyAsync(stream, 2, token)).SequenceEqual(new byte[] { 5, 2 }),
            "Dispatcher must require username/password authentication.");
        await stream.WriteAsync(BuildAuth(user, pass), token);
        Assert((await ReadExactlyAsync(stream, 2, token)).SequenceEqual(new byte[] { 1, 0 }),
            "Valid credentials were rejected.");
        await stream.WriteAsync(BuildRequest(1, "example.com", 443), token);
        var reply = await ReadExactlyAsync(stream, 4, token);
        Assert(reply[1] == 0, $"CONNECT was refused (0x{reply[1]:X2}).");
        await ReadEndpointAsync(stream, reply[3], token);
        var marker = await ReadExactlyAsync(stream, 1, token);
        return (client, stream, marker[0]);
    }

    private static async Task<(TcpClient Control, UdpClient Udp, int Port)> AssociateViaDispatcherAsync(
        int port, string user, string pass, CancellationToken token)
    {
        var control = new TcpClient();
        await control.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = control.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 2 }, token);
        await ReadExactlyAsync(stream, 2, token);
        await stream.WriteAsync(BuildAuth(user, pass), token);
        await ReadExactlyAsync(stream, 2, token);
        await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
        var reply = await ReadExactlyAsync(stream, 4, token);
        Assert(reply[1] == 0, "UDP ASSOCIATE was refused.");
        var bound = await ReadEndpointAsync(stream, reply[3], token);
        return (control, new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)), bound[^2] << 8 | bound[^1]);
    }

    private static byte[] BuildAuth(string user, string pass)
    {
        var name = Encoding.UTF8.GetBytes(user);
        var secret = Encoding.UTF8.GetBytes(pass);
        var request = new byte[3 + name.Length + secret.Length];
        request[0] = 1;
        request[1] = (byte)name.Length;
        name.CopyTo(request, 2);
        request[2 + name.Length] = (byte)secret.Length;
        secret.CopyTo(request, 3 + name.Length);
        return request;
    }

    private static byte[] BuildRequest(byte command, string host, int port)
    {
        var name = Encoding.UTF8.GetBytes(host);
        var request = new byte[7 + name.Length];
        request[0] = 5;
        request[1] = command;
        request[3] = 3;
        request[4] = (byte)name.Length;
        name.CopyTo(request, 5);
        request[5 + name.Length] = (byte)(port >> 8);
        request[6 + name.Length] = (byte)port;
        return request;
    }

    private static byte[] BuildUdpDatagram(string host, int port, byte[] payload)
    {
        // SOCKS5 UDP header: RSV(2) FRAG ATYP DST.ADDR DST.PORT DATA — FRAG must be 0.
        var request = BuildRequest(0, host, port); // [VER CMD RSV ATYP DST.ADDR DST.PORT]
        var datagram = new byte[request.Length + payload.Length];
        request.AsSpan(3).CopyTo(datagram.AsSpan(3));
        payload.CopyTo(datagram, request.Length);
        return datagram;
    }

    private static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int count, CancellationToken token = default)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token);
        return buffer;
    }

    private static async Task<byte[]> ReadEndpointAsync(NetworkStream stream, byte type, CancellationToken token = default)
    {
        if (type == 3)
        {
            var length = (await ReadExactlyAsync(stream, 1, token))[0];
            var domainEndpoint = await ReadExactlyAsync(stream, length + 2, token);
            var endpoint = new byte[domainEndpoint.Length + 1];
            endpoint[0] = length;
            domainEndpoint.CopyTo(endpoint, 1);
            return endpoint;
        }

        var count = type switch
        {
            1 => 4,
            4 => 16,
            _ => throw new InvalidDataException("Unsupported address type.")
        };
        return await ReadExactlyAsync(stream, count + 2, token);
    }

    private static string DecodeDestination(byte[] endpoint)
    {
        var host = Encoding.UTF8.GetString(endpoint, 1, endpoint[0]);
        var port = endpoint[^2] << 8 | endpoint[^1];
        return $"{host}:{port}";
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FakeBackend : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly List<TcpClient> clients = [];
        private readonly byte marker;
        private readonly string user;
        private readonly string pass;
        private volatile bool stopped;

        public byte[]? LastDestination;

        public FakeBackend(byte marker, string user, string pass)
        {
            this.marker = marker;
            this.user = user;
            this.pass = pass;
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
            _ = Task.Run(UdpLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!stopped)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception)
                {
                    return;
                }

                lock (clients)
                {
                    clients.Add(client);
                }

                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var head = await ReadExactlyAsync(stream, 2);
                await ReadExactlyAsync(stream, head[1]);
                await stream.WriteAsync(new byte[] { 5, 2 });
                var authHead = await ReadExactlyAsync(stream, 2);
                var name = await ReadExactlyAsync(stream, authHead[1]);
                var secretLength = await ReadExactlyAsync(stream, 1);
                var secret = await ReadExactlyAsync(stream, secretLength[0]);
                var authenticated = Encoding.UTF8.GetString(name) == user && Encoding.UTF8.GetString(secret) == pass;
                await stream.WriteAsync(new byte[] { 1, (byte)(authenticated ? 0 : 1) });
                if (!authenticated)
                {
                    client.Dispose();
                    return;
                }

                var request = await ReadExactlyAsync(stream, 4);
                LastDestination = await ReadEndpointAsync(stream, request[3]);
                switch (request[1])
                {
                    case 1:
                        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
                        await stream.WriteAsync(new byte[] { marker });
                        int count;
                        while ((count = await stream.ReadAsync(buffer)) > 0)
                        {
                            await stream.WriteAsync(buffer.AsMemory(0, count));
                        }

                        break;
                    case 3:
                        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, (byte)(port >> 8), (byte)port });
                        while (await stream.ReadAsync(buffer) > 0)
                        {
                        }

                        break;
                    default:
                        await stream.WriteAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 });
                        break;
                }
            }
            catch (Exception)
            {
            }
        }

        private async Task UdpLoopAsync()
        {
            while (!stopped)
            {
                UdpReceiveResult datagram;
                try
                {
                    datagram = await udp.ReceiveAsync();
                }
                catch (Exception)
                {
                    return;
                }

                try
                {
                    await udp.SendAsync(datagram.Buffer, datagram.RemoteEndPoint);
                }
                catch (Exception)
                {
                }
            }
        }

        public void Stop()
        {
            stopped = true;
            listener.Stop();
            lock (clients)
            {
                foreach (var client in clients)
                {
                    client.Dispose();
                }
            }
        }

        public void Dispose()
        {
            Stop();
            udp.Dispose();
        }
    }
}
