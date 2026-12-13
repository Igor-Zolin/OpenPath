using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenPath.Core;

/// <summary>
/// Rewrites sing-box configurations for per-subscription round-robin balancing.
/// Upstream sing-box has no per-connection balancing outbound, so the selected
/// profile keeps its own inbound, routing, DNS and exclusion rules while the
/// routed proxy outbound is pointed at a local SOCKS dispatcher. A second
/// sing-box process exposes every server as an authenticated loopback SOCKS
/// inbound pinned to that server's own outbound, so each new flow picks the
/// next server while established flows stay on the one they chose.
/// </summary>
public static class SingBoxBalancer
{
    public sealed record Peer(JsonObject Outbound, string Key)
    {
        public string Description => $"{GetString(Outbound["server"])}:{Outbound["server_port"]?.ToJsonString()}";
    }

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static JsonObject ParseConfig(string source)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(source, documentOptions: ParseOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Could not parse sing-box config: {exception.Message}", exception);
        }

        return parsed as JsonObject
            ?? throw new InvalidOperationException("sing-box config root must be a JSON object.");
    }

    /// <summary>Finds the VLESS outbound a config routes through (tag "proxy" or the first VLESS) plus a dedupe key.</summary>
    public static Peer? ReadPeerOutbound(string configPath)
    {
        JsonObject config;
        try
        {
            config = ParseConfig(File.ReadAllText(configPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }

        return FindPeerOutbound(config);
    }

    internal static Peer? FindPeerOutbound(JsonObject config)
    {
        if (config["outbounds"] is not JsonArray outbounds)
        {
            return null;
        }

        var outbound = outbounds.OfType<JsonObject>()
            .Where(candidate => string.Equals(GetString(candidate["type"]), "vless", StringComparison.OrdinalIgnoreCase))
            .OrderBy(candidate => GetString(candidate["tag"]) == "proxy" ? 0 : 1)
            .FirstOrDefault();
        if (outbound is null)
        {
            return null;
        }

        var key = (JsonObject)outbound.DeepClone();
        key.Remove("tag");
        return new Peer(outbound, key.ToJsonString());
    }

    public static bool HasInbound(string source, string type)
    {
        var config = ParseConfig(source);
        return config["inbounds"] is JsonArray inbounds &&
            inbounds.OfType<JsonObject>().Any(inbound =>
                string.Equals(GetString(inbound["type"]), type, StringComparison.OrdinalIgnoreCase));
    }

    public static int? ReadInboundListenPort(string source)
    {
        var config = ParseConfig(source);
        return config["inbounds"] is JsonArray inbounds
            ? inbounds.OfType<JsonObject>()
                .Select(inbound => inbound["listen_port"])
                .OfType<JsonValue>()
                .Select(port => port.TryGetValue<int>(out var value) ? value : (int?)null)
                .FirstOrDefault(port => port is > 0)
            : null;
    }

    /// <summary>
    /// Points the outbound that routes proxied traffic (tag "proxy" or the first VLESS)
    /// at the local dispatcher. Every other part of the config — inbounds, route rules,
    /// DNS, direct/fragmentation rules — is preserved.
    /// </summary>
    public static string CreateFrontConfigJson(string source, int dispatcherPort, string username, string password)
    {
        var config = ParseConfig(source);
        if (config["outbounds"] is not JsonArray outbounds || outbounds.Count == 0)
        {
            throw new InvalidOperationException("The front config has no outbounds to balance.");
        }

        var index = FindOutboundIndex(outbounds, outbound => GetString(outbound["tag"]) == "proxy");
        if (index < 0)
        {
            index = FindOutboundIndex(outbounds, outbound =>
                string.Equals(GetString(outbound["type"]), "vless", StringComparison.OrdinalIgnoreCase));
        }

        if (index < 0)
        {
            throw new InvalidOperationException("The front config has no VLESS outbound to balance.");
        }

        var tag = GetString((outbounds[index] as JsonObject)?["tag"]) ?? "proxy";
        outbounds[index] = new JsonObject
        {
            ["type"] = "socks",
            ["tag"] = tag,
            ["server"] = "127.0.0.1",
            ["server_port"] = dispatcherPort,
            ["version"] = "5",
            ["username"] = username,
            ["password"] = password
        };
        return config.ToJsonString(WriteOptions);
    }

    /// <summary>
    /// Builds the backend sing-box config: one authenticated loopback SOCKS inbound per
    /// server, each routed to that server's own outbound. Outbound sockets bind the
    /// physical interface (auto_detect_interface) so backend traffic is not recaptured
    /// by the front TUN.
    /// </summary>
    public static string CreateHubConfigJson(IReadOnlyList<JsonNode> serverOutbounds, IReadOnlyList<int> ports, string username, string password)
    {
        if (serverOutbounds.Count != ports.Count || ports.Count == 0)
        {
            throw new ArgumentException("Every balanced server needs an outbound and a SOCKS port.");
        }

        var inbounds = new JsonArray();
        var outbounds = new JsonArray();
        var rules = new JsonArray();
        for (var i = 0; i < ports.Count; i++)
        {
            var inboundTag = $"balance-in-{i}";
            var outboundTag = $"balance-out-{i}";
            inbounds.Add(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = inboundTag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = ports[i],
                ["users"] = new JsonArray(new JsonObject
                {
                    ["username"] = username,
                    ["password"] = password
                })
            });
            var outbound = serverOutbounds[i].DeepClone().AsObject();
            outbound["tag"] = outboundTag;
            outbound["domain_resolver"] = "local";
            outbounds.Add(outbound);
            rules.Add(new JsonObject
            {
                ["inbound"] = new JsonArray(inboundTag),
                ["outbound"] = outboundTag
            });
        }

        outbounds.Add(new JsonObject { ["type"] = "direct", ["tag"] = "direct" });
        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "error", ["timestamp"] = true },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray(new JsonObject { ["type"] = "local", ["tag"] = "local" })
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["route"] = new JsonObject
            {
                ["rules"] = rules,
                ["final"] = "balance-out-0",
                ["default_domain_resolver"] = "local",
                ["auto_detect_interface"] = true
            }
        };
        return config.ToJsonString(WriteOptions);
    }

    private static int FindOutboundIndex(JsonArray outbounds, Func<JsonObject, bool> match)
    {
        for (var i = 0; i < outbounds.Count; i++)
        {
            if (outbounds[i] is JsonObject outbound && match(outbound))
            {
                return i;
            }
        }

        return -1;
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
