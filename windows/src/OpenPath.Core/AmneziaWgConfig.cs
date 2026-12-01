using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace OpenPath.Core;

public sealed record AmneziaWgConfig(string Name, string Config)
{
    public override string ToString() => Name;

    public const int MaxBytes = 1024 * 1024;

    public static AmneziaWgConfig Parse(string value, string name = "AmneziaWG")
    {
        value = value.Trim().TrimStart('\uFEFF');
        if (value.Length > 2 * MaxBytes) throw new InvalidDataException("AmneziaWG configuration is too large.");
        if (!value.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase))
            return FromText(value, name);

        try
        {
            var encoded = value[6..].Replace(@"\_", "_").TrimEnd('=').Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
            if (bytes.Length >= 6 && bytes[0] == 0 && bytes[4] == 0x78)
            {
                var size = BinaryPrimitives.ReadUInt32BigEndian(bytes);
                if (size > MaxBytes) throw new InvalidDataException("AmneziaWG configuration is too large.");
                using var stream = new ZLibStream(new MemoryStream(bytes, 4, bytes.Length - 4), CompressionMode.Decompress);
                bytes = new byte[size];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) throw new InvalidDataException("Invalid Amnezia key length.");
            }
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            if (root.TryGetProperty("description", out var title) && title.ValueKind == JsonValueKind.String)
                name = title.GetString() ?? name;
            if (root.TryGetProperty("containers", out var containers))
            {
                foreach (var container in containers.EnumerateArray())
                {
                    foreach (var field in container.EnumerateObject())
                    {
                        if (!field.Name.StartsWith("awg", StringComparison.OrdinalIgnoreCase) ||
                            field.Value.ValueKind != JsonValueKind.Object || !field.Value.TryGetProperty("last_config", out var last))
                            continue;
                        using var settings = JsonDocument.Parse(last.ValueKind == JsonValueKind.String ? last.GetString()! : last.GetRawText());
                        if (settings.RootElement.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.String)
                            return FromText(config.GetString()!, name, root);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or EndOfStreamException)
        {
            throw new InvalidDataException("Invalid Amnezia connection key.");
        }
        throw new InvalidDataException("This key has no embedded AmneziaWG tunnel configuration. Import the exported AmneziaWG .conf file.");
    }

    private static AmneziaWgConfig FromText(string value, string name, JsonElement? settings = null)
    {
        if (Encoding.UTF8.GetByteCount(value) > MaxBytes || value.Contains('\0'))
            throw new InvalidDataException("Invalid AmneziaWG configuration.");
        const string namePrefix = "# OpenPath-Name: ";
        if (value.StartsWith(namePrefix, StringComparison.Ordinal))
            name = value.Split(['\r', '\n'], 2)[0][namePrefix.Length..];
        var lines = new List<string>();
        var section = "";
        bool privateKey = false, publicKey = false, endpoint = false;
        foreach (var raw in value.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Split('#', 2)[0].Trim();
            if (line.Length == 0) continue;
            if (line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase) || line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase))
                section = line.ToLowerInvariant();
            else
            {
                var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair.Length != 2 || !AllowedDirective(section, pair[0].ToLowerInvariant()))
                    throw new InvalidDataException("Unsupported directive in AmneziaWG configuration.");
                if (pair[0].Equals("DNS", StringComparison.OrdinalIgnoreCase) && pair[1].Contains('$'))
                {
                    var servers = new List<string>();
                    foreach (var item in pair[1].Split(',', StringSplitOptions.TrimEntries))
                    {
                        if (item is not ("$PRIMARY_DNS" or "$SECONDARY_DNS")) { servers.Add(item); continue; }
                        var field = item == "$PRIMARY_DNS" ? "dns1" : "dns2";
                        if (settings is { } root && root.TryGetProperty(field, out var dns) &&
                            dns.ValueKind == JsonValueKind.String && System.Net.IPAddress.TryParse(dns.GetString(), out var address))
                            servers.Add(address.ToString());
                        else if (item == "$PRIMARY_DNS")
                            throw new InvalidDataException("Missing DNS address. Import the exported AmneziaWG .conf file.");
                    }
                    line = "DNS = " + string.Join(", ", servers);
                }
                privateKey |= section == "[interface]" && pair[0].Equals("PrivateKey", StringComparison.OrdinalIgnoreCase) && pair[1].Length > 0;
                publicKey |= section == "[peer]" && pair[0].Equals("PublicKey", StringComparison.OrdinalIgnoreCase) && pair[1].Length > 0;
                endpoint |= section == "[peer]" && pair[0].Equals("Endpoint", StringComparison.OrdinalIgnoreCase) && pair[1].Length > 0;
            }
            lines.Add(line);
        }
        if (!privateKey || !publicKey || !endpoint)
            throw new InvalidDataException("AmneziaWG requires an interface private key and a peer with a public key and endpoint.");
        return new(string.IsNullOrWhiteSpace(name) ? "AmneziaWG" : name, string.Join("\n", lines) + "\n");
    }

    private static bool AllowedDirective(string section, string key) => section switch
    {
        "[interface]" => key is "privatekey" or "address" or "dns" or "mtu" or "listenport" or "table"
            or "jc" or "jmin" or "jmax" or "s1" or "s2" or "s3" or "s4" or "h1" or "h2" or "h3" or "h4"
            or "i1" or "i2" or "i3" or "i4" or "i5" or "headerprotectionkey" or "contentpaddingaddition"
            or "rekeyaftertime" or "rekeytimeout" or "rejectaftertime" or "keepalivetimeout" or "maxhandshakeattempts"
            or "randomtrailers" or "disablecookies",
        "[peer]" => key is "publickey" or "presharedkey" or "endpoint" or "allowedips" or "persistentkeepalive",
        _ => false
    };
}
