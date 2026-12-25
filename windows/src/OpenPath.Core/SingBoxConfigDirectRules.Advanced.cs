using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace OpenPath.Core;

public static partial class SingBoxConfigDirectRules
{
    private const string RoutingOutboundTag = "openpath-route";

    private static readonly string[] AddressFieldTypes = ["domain", "domain_suffix", "domain_keyword", "domain_regex", "ip_cidr"];
    private static readonly string[] RuleSetFieldTypes = ["domain_rule_set", "ip_rule_set"];
    private static readonly string[] DomainRuleSetFieldTypes = ["domain_rule_set"];
    private static readonly string[] ProcessFieldTypes = ["process_name"];
    private static readonly string[] PortFieldTypes = ["port", "port_range"];
    private static readonly string[] NetworkFieldTypes = ["network"];
    private static readonly string[] DestinationConditionTypes = ["domain", "domain_suffix", "domain_keyword", "domain_regex", "ip_cidr", "preset"];

    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("::1/128"), IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("fe80::/10"), IPNetwork.Parse("ff00::/8")
    ];

    private static void AddAdvancedRouting(
        JsonObject config,
        JsonObject route,
        JsonArray routeRules,
        IReadOnlyList<SingBoxRoutingRule> rules,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? targets,
        Dictionary<string, string> ruleSetTags,
        JsonObject? firstDirectRule,
        IReadOnlyList<SingBoxDirectRule>? selection)
    {
        string? directTag = null;
        string? proxyTag = null;
        var targetTags = new Dictionary<string, string>(StringComparer.Ordinal);
        var routeEntries = new List<JsonObject>();
        var dnsEntries = new List<(JsonObject Matcher, bool Local)>();
        var needsSniff = false;

        // Append selection after explicit rules, outside the user rule count limit.
        if (selection is not null)
        {
            var selected = Normalize(selection);
            if (selected.Any(item => item.Type == "strict_route"))
                throw new ArgumentException("strict-route is not a traffic condition.");

            if (selected.Count > 0)
            {
                rules = [.. rules, new SingBoxRoutingRule("selection", "Tunnel selection", true,
                    SingBoxRoutingMatch.Any, selected, SingBoxRoutingAction.Proxy)];
            }
        }

        foreach (var rule in rules)
        {
            var conditions = ExpandPresets(route, rule.Conditions, ruleSetTags);
            var entry = CreateAdvancedMatcher(rule, conditions);
            switch (rule.Action)
            {
                case SingBoxRoutingAction.Direct:
                    entry["action"] = "route";
                    entry["outbound"] = directTag ??= FindOrAddDirectOutbound(config);
                    break;
                case SingBoxRoutingAction.Proxy:
                    proxyTag ??= FindDefaultOutboundTag(config, route);
                    entry = SkipsPrivateDestinations(rule) ? ExcludePrivateDestinations(entry) : entry;
                    entry["action"] = "route";
                    entry["outbound"] = proxyTag;
                    break;
                case SingBoxRoutingAction.Outbound:
                    var targetKey = rule.Target ?? string.Empty;
                    if (!targetTags.TryGetValue(targetKey, out var targetTag))
                    {
                        targetTag = AddRoutingTargetOutbounds(config, route, rule, targets);
                        targetTags.Add(targetKey, targetTag);
                    }

                    entry = SkipsPrivateDestinations(rule) ? ExcludePrivateDestinations(entry) : entry;
                    entry["action"] = "route";
                    entry["outbound"] = targetTag;
                    break;
                default:
                    entry["action"] = "reject";
                    break;
            }

            routeEntries.Add(entry);
            needsSniff |= conditions.Any(condition => IsDomainRule(condition) || condition.Type == "domain_rule_set");
            if (rule.Action != SingBoxRoutingAction.Block)
            {
                if (selection is not null && (rule.Match == SingBoxRoutingMatch.Any ||
                    conditions.All(condition => condition.Type == "process_name")))
                {
                    var processes = new JsonObject();
                    if (AddMatchFields(processes, conditions, ProcessFieldTypes))
                        dnsEntries.Add((processes, rule.Action == SingBoxRoutingAction.Direct));
                }

                foreach (var matcher in CreateAdvancedDnsMatchers(conditions))
                {
                    dnsEntries.Add((matcher, rule.Action == SingBoxRoutingAction.Direct));
                }
            }
        }

        if (selection is not null)
        {
            // Resolve the original proxy tag before changing the fallback. Cover custom profile rules too.
            directTag ??= FindOrAddDirectOutbound(config);
            route["final"] = directTag;
            routeEntries.Add(new JsonObject
            {
                ["network"] = new JsonArray("tcp", "udp", "icmp"),
                ["action"] = "route",
                ["outbound"] = directTag
            });
        }

        if (needsSniff && !routeRules.OfType<JsonObject>().Any(existing => HasAction(existing, "sniff")))
        {
            routeRules.Insert(0, new JsonObject { ["action"] = "sniff" });
        }

        var insertionIndex = firstDirectRule is null ? -1 : routeRules.IndexOf(firstDirectRule);
        if (insertionIndex < 0)
        {
            insertionIndex = IndexAfterPreparationRules(routeRules);
        }

        foreach (var routeEntry in routeEntries)
        {
            routeRules.Insert(insertionIndex++, routeEntry);
        }

        AddAdvancedDnsRules(config, routeRules, dnsEntries, selection is not null);
    }

    private static JsonObject CreateAdvancedMatcher(SingBoxRoutingRule rule, IReadOnlyList<SingBoxDirectRule> conditions)
    {
        JsonObject? Part(params string[][] typeGroups)
        {
            var part = new JsonObject();
            return AddMatchFields(part, conditions, typeGroups.SelectMany(types => types)) ? part : null;
        }

        var address = Part(AddressFieldTypes);
        var ruleSets = Part(RuleSetFieldTypes);
        JsonObject? matcher;
        if (rule.Match == SingBoxRoutingMatch.Any)
        {
            var alternatives = new[] { address, ruleSets, Part(ProcessFieldTypes), Part(PortFieldTypes), Part(NetworkFieldTypes) }
                .OfType<JsonObject>()
                .ToArray();
            matcher = alternatives.Length switch
            {
                0 => null,
                1 => alternatives[0],
                _ => CreateLogicalRule("or", alternatives)
            };
        }
        else if (address is not null && ruleSets is not null)
        {
            var destination = CreateLogicalRule("or", address, ruleSets);
            var remaining = Part(ProcessFieldTypes, PortFieldTypes, NetworkFieldTypes);
            matcher = remaining is null ? destination : CreateLogicalRule("and", destination, remaining);
        }
        else
        {
            matcher = Part(AddressFieldTypes, RuleSetFieldTypes, ProcessFieldTypes, PortFieldTypes, NetworkFieldTypes);
        }

        return matcher ?? throw new InvalidOperationException($"Routing rule '{rule.Name}' has no usable conditions.");
    }

    private static bool AddMatchFields(JsonObject target, IReadOnlyList<SingBoxDirectRule> conditions, IEnumerable<string> types)
    {
        var added = false;
        foreach (var type in types)
        {
            foreach (var condition in conditions.Where(condition => string.Equals(condition.Type, type, StringComparison.Ordinal)))
            {
                var field = IsPresetRuleSet(condition) ? "rule_set" : type;
                if (target[field] is not JsonArray values)
                {
                    values = new JsonArray();
                    target[field] = values;
                }

                values.Add(type == "port"
                    ? JsonValue.Create(int.Parse(condition.Value, CultureInfo.InvariantCulture))
                    : JsonValue.Create(condition.Value));
                added = true;
            }
        }

        return added;
    }

    private static JsonObject CreateLogicalRule(string mode, params JsonObject[] rules)
    {
        return new JsonObject
        {
            ["type"] = "logical",
            ["mode"] = mode,
            ["rules"] = new JsonArray(rules.Select(rule => (JsonNode?)rule).ToArray())
        };
    }

    private static JsonObject ExcludePrivateDestinations(JsonObject matcher)
    {
        var publicOnly = new JsonObject
        {
            ["ip_is_private"] = true,
            ["invert"] = true
        };
        if (GetString(matcher["type"]) == "logical" && GetString(matcher["mode"]) == "and" && matcher["rules"] is JsonArray rules)
        {
            rules.Add(publicOnly);
            return matcher;
        }

        return CreateLogicalRule("and", matcher, publicOnly);
    }

    private static IEnumerable<JsonObject> CreateAdvancedDnsMatchers(IReadOnlyList<SingBoxDirectRule> conditions)
    {
        var domains = new JsonObject();
        if (AddMatchFields(domains, conditions, DomainRuleTypes))
        {
            yield return domains;
        }

        var ruleSets = new JsonObject();
        if (AddMatchFields(ruleSets, conditions, DomainRuleSetFieldTypes))
        {
            yield return ruleSets;
        }
    }

    private static void AddAdvancedDnsRules(JsonObject config, JsonArray routeRules, List<(JsonObject Matcher, bool Local)> entries, bool directByDefault)
    {
        if ((!directByDefault && entries.Count == 0) || !routeRules.OfType<JsonObject>().Any(rule => HasAction(rule, "hijack-dns")))
        {
            return;
        }

        var existingDns = config["dns"] as JsonObject;
        var remoteServer = GetString(existingDns?["final"])
            ?? GetString((existingDns?["servers"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["tag"]);
        var hasLaterDnsRules = existingDns?["rules"] is JsonArray { Count: > 0 };
        var lastLocal = entries.FindLastIndex(entry => entry.Local);
        var selected = entries
            .Where((entry, index) => entry.Local || (remoteServer is not null && (directByDefault || hasLaterDnsRules || index < lastLocal)))
            .ToArray();
        if (!directByDefault && selected.Length == 0)
        {
            return;
        }

        var dns = GetOrCreateObject(config, "dns");
        if (directByDefault || selected.Any(entry => entry.Local))
        {
            EnsureLocalDnsServer(GetOrCreateArray(dns, "servers"));
        }

        if (directByDefault)
        {
            dns["final"] = "local";
        }

        var dnsRules = GetOrCreateArray(dns, "rules");
        var insertionIndex = 0;
        foreach (var (matcher, local) in selected)
        {
            matcher["action"] = "route";
            matcher["server"] = local ? "local" : remoteServer;
            dnsRules.Insert(insertionIndex++, matcher);
        }
    }

    private static string FindDefaultOutboundTag(JsonObject config, JsonObject route)
    {
        var final = GetString(route["final"]);
        if (!string.IsNullOrWhiteSpace(final))
        {
            return final;
        }

        var first = GetString((config["outbounds"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["tag"]);
        return !string.IsNullOrWhiteSpace(first)
            ? first
            : throw new InvalidOperationException("The sing-box config does not name the outbound used by the 'current tunnel' routing action.");
    }

    private static string FindOrAddDirectOutbound(JsonObject config)
    {
        var outbounds = GetOrCreateArray(config, "outbounds");
        var existing = outbounds.OfType<JsonObject>()
            .Where(outbound => string.Equals(GetString(outbound["type"]), "direct", StringComparison.OrdinalIgnoreCase))
            .Select(outbound => GetString(outbound["tag"]))
            .FirstOrDefault(tag => !string.IsNullOrWhiteSpace(tag));
        if (existing is not null)
        {
            return existing;
        }

        var created = UniqueOutboundTag(outbounds, "direct");
        outbounds.Add(new JsonObject { ["type"] = "direct", ["tag"] = created });
        return created;
    }

    private static string AddRoutingTargetOutbounds(
        JsonObject config,
        JsonObject route,
        SingBoxRoutingRule rule,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? targets)
    {
        if (targets is null || rule.Target is null || !targets.TryGetValue(rule.Target, out var paths) || paths is null || paths.Count == 0)
        {
            throw new InvalidOperationException(
                $"Routing rule '{rule.Name}' points to a server or group that is no longer available. Edit or disable the rule.");
        }

        var peers = new List<SingBoxBalancer.Peer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var peer = SingBoxBalancer.ReadPeerOutbound(path) ?? throw new InvalidOperationException(
                $"Routing rule '{rule.Name}' cannot use '{Path.GetFileName(path)}': no VLESS outbound was found. Edit or disable the rule.");
            if (peer.Outbound["detour"] is not null)
            {
                throw new InvalidOperationException(
                    $"Routing rule '{rule.Name}' cannot use '{Path.GetFileName(path)}': chained outbounds are not supported as routing targets.");
            }

            if (seen.Add(peer.Key))
            {
                peers.Add(peer);
            }
        }

        var outbounds = GetOrCreateArray(config, "outbounds");
        var targetTag = UniqueOutboundTag(outbounds, RoutingOutboundTag);
        var memberTags = new JsonArray();
        for (var index = 0; index < peers.Count; index++)
        {
            var outbound = (JsonObject)peers[index].Outbound.DeepClone();
            var tag = peers.Count == 1 ? targetTag : UniqueOutboundTag(outbounds, $"{targetTag}-server-{index + 1}");
            outbound["tag"] = tag;
            outbound.Remove("domain_resolver");
            if (route["default_domain_resolver"] is null &&
                GetString(outbound["server"]) is { } server && !IPAddress.TryParse(server, out _))
            {
                EnsureLocalDnsServer(GetOrCreateArray(GetOrCreateObject(config, "dns"), "servers"));
                outbound["domain_resolver"] = "local";
            }

            outbounds.Add(outbound);
            memberTags.Add(tag);
        }

        if (peers.Count > 1)
        {
            outbounds.Add(new JsonObject
            {
                ["type"] = "urltest",
                ["tag"] = targetTag,
                ["outbounds"] = memberTags
            });
        }

        return targetTag;
    }

    private static string UniqueOutboundTag(JsonArray outbounds, string baseTag)
    {
        var tags = outbounds.OfType<JsonObject>()
            .Select(outbound => GetString(outbound["tag"]))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var tag = baseTag;
        for (var suffix = 2; tags.Contains(tag); suffix++)
        {
            tag = $"{baseTag}-{suffix}";
        }

        return tag;
    }

    private static int IndexAfterPreparationRules(JsonArray routeRules)
    {
        var index = 0;
        for (var position = 0; position < routeRules.Count; position++)
        {
            if (IsPreparationRule(routeRules[position]))
            {
                index = position + 1;
            }
        }

        return index;
    }

    private static bool MayReachAdvancedRule(string cidr, IReadOnlyList<SingBoxRoutingRule> advancedRules)
    {
        var claiming = advancedRules.Where(rule => rule.Action != SingBoxRoutingAction.Direct).ToArray();
        if (claiming.Length == 0)
        {
            return false;
        }

        if (!IPNetwork.TryParse(cidr, out var excluded))
        {
            return true;
        }

        foreach (var rule in claiming)
        {
            if (!MatchesListedAddressesOnly(rule))
            {
                if (!SkipsPrivateDestinations(rule) || !PrivateNetworks.Any(network => IsWithin(excluded, network)))
                {
                    return true;
                }

                continue;
            }

            if (rule.Conditions
                .Where(condition => condition.Type == "ip_cidr")
                .Any(condition => !IPNetwork.TryParse(condition.Value, out var listed) || Overlaps(excluded, listed)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesListedAddressesOnly(SingBoxRoutingRule rule)
    {
        var destinations = rule.Conditions
            .Where(condition => DestinationConditionTypes.Contains(condition.Type, StringComparer.Ordinal))
            .ToArray();
        return destinations.Length > 0 &&
               destinations.All(condition => condition.Type == "ip_cidr") &&
               (rule.Match == SingBoxRoutingMatch.All || destinations.Length == rule.Conditions.Count);
    }

    private static bool SkipsPrivateDestinations(SingBoxRoutingRule rule)
    {
        return rule.Action is SingBoxRoutingAction.Proxy or SingBoxRoutingAction.Outbound && !NamesPrivateAddresses(rule);
    }

    private static bool NamesPrivateAddresses(SingBoxRoutingRule rule)
    {
        return rule.Conditions.Any(condition =>
            (condition.Type == "preset" && condition.Value == "lan") ||
            (condition.Type == "ip_cidr" &&
             (!IPNetwork.TryParse(condition.Value, out var listed) || PrivateNetworks.Any(network => Overlaps(network, listed)))));
    }

    private static bool Overlaps(IPNetwork left, IPNetwork right)
    {
        return left.BaseAddress.AddressFamily == right.BaseAddress.AddressFamily &&
               (left.Contains(right.BaseAddress) || right.Contains(left.BaseAddress));
    }

    private static bool IsWithin(IPNetwork inner, IPNetwork outer)
    {
        return inner.BaseAddress.AddressFamily == outer.BaseAddress.AddressFamily &&
               outer.PrefixLength <= inner.PrefixLength &&
               outer.Contains(inner.BaseAddress);
    }
}
