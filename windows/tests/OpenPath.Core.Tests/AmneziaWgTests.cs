using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using OpenPath.Core;

internal static class AmneziaWgTests
{
    public static void Run()
    {
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var config = $"[Interface]\nPrivateKey = {key}\nAddress = 192.0.2.2/32\nJc = 4\nI1 =\nHeaderProtectionKey = {key}\n" +
            $"[Peer]\nPublicKey = {key}\nEndpoint = 192.0.2.1:443\nAllowedIPs = 198.51.100.0/24\n";
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            description = "Test",
            containers = new[] { new { awg = new { last_config = JsonSerializer.Serialize(new { config }) } } }
        });
        using var compressed = new MemoryStream();
        compressed.Write(new byte[4]);
        using (var writer = new ZLibStream(compressed, CompressionLevel.Optimal, true)) writer.Write(json);
        var bytes = compressed.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(bytes, json.Length);
        static string Link(byte[] value) => "vpn://" + Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        foreach (var data in new[] { bytes, json })
        {
            var parsed = AmneziaWgConfig.Parse(Link(data));
            if (parsed.Config != config || parsed.Name != "Test") throw new Exception("AmneziaWG key round-trip failed.");
        }
        var dnsTemplate = config.Replace("Jc = 4", "DNS = $PRIMARY_DNS, $SECONDARY_DNS\nJc = 4");
        var dnsKey = JsonSerializer.SerializeToUtf8Bytes(new
        {
            dns1 = "192.0.2.53", containers = new[] { new { awg = new { last_config = new { config = dnsTemplate } } } }
        });
        if (!AmneziaWgConfig.Parse(Link(dnsKey)).Config.Contains("DNS = 192.0.2.53\n"))
            throw new Exception("AmneziaWG DNS substitution failed.");
        if (AmneziaWgConfig.Parse("# OpenPath-Name: Local\r\n" + config).Name != "Local")
            throw new Exception("Lost local AmneziaWG profile name.");
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 0x00200000);
        foreach (var bad in new[] { Link(bytes), Link("{}"u8.ToArray()), config.Replace("Jc = 4", "PostUp = script"), "[Peer]" })
        {
            try { AmneziaWgConfig.Parse(bad); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Invalid or unsupported AmneziaWG configuration accepted.");
        }
        Console.WriteLine("PASS: native and shared AmneziaWG configs, optional fields, size limits and unsupported keys");
    }
}
