using System.Text.Json.Nodes;
using OpenPath.Core;

internal static class RoutingRulesTests
{
    private const string MainKey = "vless://11111111-1111-1111-1111-111111111111@198.51.100.10:443?security=tls&type=tcp#routing-main";
    private const string BackupKey = "vless://22222222-2222-2222-2222-222222222222@198.51.100.20:443?security=tls&type=tcp#routing-backup";
    private const string ThirdKey = "vless://33333333-3333-3333-3333-333333333333@198.51.100.30:443?security=tls&type=tcp#routing-third";
    private const string DomainKey = "vless://44444444-4444-4444-4444-444444444444@fourth.example.net:443?security=tls&type=tcp#routing-fourth";

    public static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "openpath-routing-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CheckModel(directory);
            CheckLegacyCompatibility(directory);
            CheckTunnelSelection(directory);
            CheckOrderingAndOverrides(directory);
            CheckRouteExclusionSafety(directory);
            CheckTargets(directory);
            CheckSystemProxyAndBalancedFront(directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task CheckWithSingBoxAsync(string root, Func<string, Task> checkConfig)
    {
        var directory = Path.Combine(root, "routing-check");
        Directory.CreateDirectory(directory);
        var main = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080);
        var backup = SingBoxProfileImporter.ImportVlessUriPair(BackupKey, directory, 2081).TunConfigPath;
        var fourth = SingBoxProfileImporter.ImportVlessUriPair(DomainKey, directory, 2082).SystemProxyConfigPath;
        var routing = new SingBoxAdvancedRouting(
        [
            Rule("All kinds", SingBoxRoutingAction.Block,
                "host:a.example *.b.example keyword:ads regex:^cdn\\d+\\.example\\.com$ cidr:203.0.113.0/24 process:app.exe port:443 port:8000-8100 network:tcp preset:ru"),
            Rule("Any kinds", SingBoxRoutingAction.Proxy, "*.c.example preset:microsoft process:other.exe port:53 network:udp",
                SingBoxRoutingMatch.Any),
            Rule("Local shares", SingBoxRoutingAction.Direct, "preset:lan port:445"),
            Rule("One server", SingBoxRoutingAction.Outbound, "*.video.example", target: "profile:Backup"),
            Rule("Server group", SingBoxRoutingAction.Outbound, "process:game.exe network:udp", SingBoxRoutingMatch.Any, target: "group:sub")
        ],
        new Dictionary<string, IReadOnlyList<string>>
        {
            ["profile:Backup"] = [backup],
            ["group:sub"] = [backup, fourth]
        });
        var legacy = SingBoxConfigDirectRules.Parse("preset:ru preset:lan *.legacy.example process:legacy.exe cidr:203.0.113.0/24");
        var fragmentation = new SingBoxTlsFragmentOptions(
            SingBoxConfigDirectRules.ParseTlsFragmentDomains("host:fragment.example.net"), true, 125);

        using (var tun = SingBoxConfigDirectRules.CreateRuntimeConfig(main.TunConfigPath, legacy, fragmentation, routing))
        {
            var config = JsonNode.Parse(File.ReadAllText(tun.ConfigPath))!;
            var sets = config["route"]!["rule_set"]!.AsArray().Select(set => Text(set?["tag"])).ToArray();
            Require(sets.Length == sets.Distinct().Count() && sets.Count(tag => tag == "openpath-geoip-ru") == 1,
                "A built-in list shared by an exclusion and a routing rule must be embedded once.");
            await checkConfig(tun.ConfigPath);
        }

        using (var selected = SingBoxConfigDirectRules.CreateRuntimeConfig(main.TunConfigPath, [], fragmentation,
                   routing with { TunnelSelection = SingBoxConfigDirectRules.Parse("*.selected.example process:chosen.exe preset:ru") }))
        {
            await checkConfig(selected.ConfigPath);
        }

        using (var proxy = SingBoxConfigDirectRules.CreateRuntimeConfig(main.SystemProxyConfigPath, [], null, routing))
        {
            await checkConfig(proxy.ConfigPath);
        }

        Console.WriteLine("PASS: TUN and system proxy configs with every routing condition, action and target pass sing-box check");
    }

    private static void CheckTunnelSelection(string directory)
    {
        var source = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080).TunConfigPath;
        var legacy = SingBoxConfigDirectRules.Parse("*.excluded.example process:old.exe");
        var empty = new SingBoxAdvancedRouting([]) { TunnelSelection = [] };
        var config = JsonNode.Parse(EmitText(source, legacy, empty))!;
        Require(Text(config["route"]?["final"]) == "direct" && Text(config["dns"]?["final"]) == "local" &&
                !Mentions(config, "excluded.example") && !Mentions(config, "old.exe"),
            "An empty selection should go directly and leave exclusions inactive.");

        var routing = new SingBoxAdvancedRouting([Rule("Block", SingBoxRoutingAction.Block, "host:blocked.example")])
        {
            TunnelSelection = SingBoxConfigDirectRules.Parse("*.selected.example process:chosen.exe cidr:203.0.113.0/24")
        };
        config = JsonNode.Parse(EmitText(source, legacy, routing))!;
        var rules = config["route"]!["rules"]!.AsArray();
        var blocked = Find(rules, r => Text(r["action"]) == "reject");
        var chosen = Find(rules, r => Mentions(r, "chosen.exe"));
        var fallback = Find(rules, r => Text(r["outbound"]) == "direct");
        Require(blocked >= 0 && chosen > blocked && fallback > chosen &&
                Text(rules[chosen]?["outbound"]) == "proxy" && Mentions(rules[chosen]!, "selected.example") &&
                Mentions(rules[chosen]!, "203.0.113.0/24") && Mentions(rules[chosen]!, "or"),
            "Explicit rules should precede the selection, with any selected app or address using the original tunnel.");
        var dnsRules = config["dns"]!["rules"]!.AsArray();
        Require(Find(dnsRules, r => Mentions(r, "chosen.exe") && Text(r["server"]) == "cloudflare") >= 0 &&
                Find(dnsRules, r => Mentions(r, "selected.example") && Text(r["server"]) == "cloudflare") >= 0 &&
                Text(config["dns"]?["final"]) == "local", "Selected apps and domains should keep the profile resolver.");
        var normal = JsonNode.Parse(EmitText(source, legacy, null))!;
        Require(Text(normal["route"]?["final"]) == "proxy" && Mentions(normal, "old.exe") && !Mentions(normal, "chosen.exe"),
            "Switching back must preserve the original exclusions and profile.");
        Console.WriteLine("PASS: selective TUN routing, empty selection, DNS, priority and restoring exclusions");
    }

    private static void CheckModel(string directory)
    {
        Require(SingBoxRoutingRules.ParseConditions("port", "443, 8000-8100")
                .SequenceEqual(new SingBoxDirectRule[] { new("port", "443"), new("port_range", "8000:8100") }),
            "Ports and port ranges were not parsed as typed conditions.");
        Require(SingBoxRoutingRules.ParseConditions("domain_regex", @"^a{1,3}\.example\.com$").Single() ==
                new SingBoxDirectRule("domain_regex", @"^a{1,3}\.example\.com$"),
            "A regular expression containing a comma was split.");
        Require(SingBoxRoutingRules.ParseConditions("process_name", "My App.exe").Single().Value == "My App.exe",
            "An executable name containing a space was split.");
        Require(SingBoxRoutingRules.ParseConditions("ip_cidr", "203.0.113.7; 10.*").Select(condition => condition.Value)
                .SequenceEqual(new[] { "203.0.113.7/32", "10.0.0.0/8" }),
            "IP conditions did not reuse the exclusion address normalisation.");
        Require(SingBoxRoutingRules.ParseConditions("domain_suffix", "*.Example.COM").Single() ==
                new SingBoxDirectRule("domain_suffix", "example.com"),
            "Domain conditions did not reuse the exclusion domain normalisation.");
        Throws<ArgumentException>(() => SingBoxRoutingRules.ParseConditions("network", "icmp"), "ICMP must not be accepted as a protocol condition.");
        Throws<ArgumentException>(() => SingBoxRoutingRules.ParseConditions("port", "70000"), "An invalid port was accepted.");
        Throws<ArgumentException>(() => SingBoxRoutingRules.ParseConditions("strict_route", "false"), "A TUN option was accepted as a condition.");

        Throws<ArgumentException>(() => SingBoxRoutingRules.NormalizeRule(Rule(" ", SingBoxRoutingAction.Direct, "example.com")),
            "A rule without a name was accepted.");
        Throws<ArgumentException>(() => SingBoxRoutingRules.NormalizeRule(
                new SingBoxRoutingRule("id", "Empty", true, SingBoxRoutingMatch.All, [], SingBoxRoutingAction.Direct)),
            "A rule without conditions was accepted.");
        Throws<ArgumentException>(() => SingBoxRoutingRules.NormalizeRule(Rule("Option", SingBoxRoutingAction.Direct, "strict-route:false")),
            "A TUN option was accepted inside a rule.");
        Throws<ArgumentException>(() => SingBoxRoutingRules.NormalizeRule(Rule("No target", SingBoxRoutingAction.Outbound, "example.com")),
            "A server rule without a target was accepted.");
        Require(SingBoxRoutingRules.NormalizeRule(Rule("Block", SingBoxRoutingAction.Block, "example.com", target: "profile:X")).Target is null,
            "A target must only be stored for server rules.");

        var repeated = Rule("First", SingBoxRoutingAction.Direct, "example.com");
        var normalized = SingBoxRoutingRules.Normalize([repeated, repeated with { Name = " Second " }]);
        Require(normalized.Count == 2 && normalized[0].Name == "First" && normalized[1].Name == "Second" &&
                normalized[0].Id == repeated.Id && normalized[1].Id != repeated.Id,
            "Normalisation must keep the order and give every rule its own identifier.");

        var rules = new[]
        {
            Rule("One", SingBoxRoutingAction.Block, "host:a.example.com", enabled: false),
            Rule("Two", SingBoxRoutingAction.Outbound, "process:app.exe port:443", SingBoxRoutingMatch.Any, target: "profile:Backup")
        };
        var export = Path.Combine(directory, "routing-export.json");
        SingBoxRoutingRules.Export(export, rules);
        var imported = SingBoxRoutingRules.Import(export);
        Require(imported.Count == 2 && imported.Select(rule => rule.Id).SequenceEqual(rules.Select(rule => rule.Id)) &&
                imported[0] is { Name: "One", Enabled: false, Action: SingBoxRoutingAction.Block, Match: SingBoxRoutingMatch.All } &&
                imported[1] is { Name: "Two", Enabled: true, Match: SingBoxRoutingMatch.Any, Target: "profile:Backup" } &&
                imported[1].Conditions.SequenceEqual(rules[1].Conditions),
            "Exported routing rules did not round-trip in order.");
        Require(File.ReadAllText(export).Contains("\"Outbound\"", StringComparison.Ordinal),
            "Actions must be stored by name so saved files stay readable.");

        var legacyExport = Path.Combine(directory, "legacy-export.json");
        SingBoxConfigDirectRules.Export(legacyExport, SingBoxConfigDirectRules.Parse("preset:lan example.com"));
        Throws<InvalidOperationException>(() => SingBoxRoutingRules.Import(legacyExport), "An exclusions export was imported as routing rules.");
        Throws<InvalidOperationException>(() => SingBoxConfigDirectRules.Import(export), "A routing export was imported as exclusions.");
        Console.WriteLine("PASS: routing rules validate typed conditions and round-trip through their own export format");
    }

    private static void CheckLegacyCompatibility(string directory)
    {
        var source = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080).TunConfigPath;
        var original = File.ReadAllText(source);
        var legacy = SingBoxConfigDirectRules.Parse("preset:lan *.example.org cidr:203.0.113.0/24 process:legacy.exe strict-route:false");
        var fragmentation = new SingBoxTlsFragmentOptions(
            SingBoxConfigDirectRules.ParseTlsFragmentDomains("host:fragment.example.net"), false);
        var disabled = new SingBoxAdvancedRouting(
            [Rule("Off", SingBoxRoutingAction.Block, "example.org", enabled: false),
             Rule("Off server", SingBoxRoutingAction.Outbound, "example.org", enabled: false, target: "profile:Removed")]);

        var baseline = EmitText(source, legacy, null, fragmentation);
        Require(EmitText(source, legacy, new SingBoxAdvancedRouting([]), fragmentation) == baseline,
            "An empty rule list changed the runtime configuration.");
        Require(EmitText(source, legacy, disabled, fragmentation) == baseline,
            "Disabled rules changed the runtime configuration.");
        Throws<ArgumentException>(() => SingBoxConfigDirectRules.CreateRuntimeConfig(source, [], null, disabled).Dispose(),
            "Disabled rules alone must not produce a runtime configuration.");

        var config = JsonNode.Parse(baseline)!;
        var route = config["route"]!["rules"]!.AsArray();
        var tun = config["inbounds"]!.AsArray().First(node => Text(node?["type"]) == "tun")!;
        Require(Find(route, rule => Text(rule["domain_suffix"]) == "example.org" && Text(rule["outbound"]) == "direct") == 3 &&
                Text(route[2]?["action"]) == "route-options" && Text(route[1]?["action"]) == "hijack-dns",
            "Exclusions without rules must stay directly after the preparation and fragmentation rules.");
        Require(Values(tun["route_exclude_address"]).Contains("203.0.113.0/24") &&
                Values(tun["route_exclude_address"]).Contains("192.168.0.0/16") && tun["strict_route"]!.GetValue<bool>() == false,
            "Exclusions without rules must keep their TUN route exclusions and options.");
        Require(config["outbounds"]!.AsArray().Count == 2, "Exclusions without rules must not add outbounds.");
        Require(File.ReadAllText(source) == original, "Modified the source configuration.");
        Console.WriteLine("PASS: absent, empty and disabled routing rules leave the exclusion runtime config byte-identical");
    }

    private static void CheckOrderingAndOverrides(string directory)
    {
        var source = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080).TunConfigPath;
        var original = File.ReadAllText(source);
        var legacy = SingBoxConfigDirectRules.Parse("*.example.org cidr:203.0.113.0/24 preset:lan");
        var fragmentation = new SingBoxTlsFragmentOptions(
            SingBoxConfigDirectRules.ParseTlsFragmentDomains("host:fragment.example.net"), false);
        var routing = new SingBoxAdvancedRouting(
        [
            Rule("Block tracker", SingBoxRoutingAction.Block, "host:tracker.example.org"),
            Rule("Disabled", SingBoxRoutingAction.Block, "host:disabled.example.org", enabled: false),
            Rule("Bank via tunnel", SingBoxRoutingAction.Proxy, "host:secure.example.org"),
            Rule("Intranet direct", SingBoxRoutingAction.Direct, "*.corp.example port:443"),
            Rule("One address via tunnel", SingBoxRoutingAction.Proxy, "cidr:203.0.113.7")
        ]);

        var text = EmitText(source, legacy, routing, fragmentation);
        var config = JsonNode.Parse(text)!;
        var route = config["route"]!["rules"]!.AsArray();
        var block = Find(route, rule => Mentions(rule, "tracker.example.org"));
        var bank = Find(route, rule => Mentions(rule, "secure.example.org"));
        var intranet = Find(route, rule => Mentions(rule, "corp.example"));
        var address = Find(route, rule => Mentions(rule, "203.0.113.7/32"));
        var legacyDomain = Find(route, rule => Text(rule["domain_suffix"]) == "example.org" && Text(rule["outbound"]) == "direct");
        var legacyCidr = Find(route, rule => Text(rule["ip_cidr"]) == "203.0.113.0/24" && Text(rule["outbound"]) == "direct");
        var privateDefault = Find(route, rule => rule["ip_is_private"] is not null && rule["type"] is null && Text(rule["outbound"]) == "direct");
        Require(Text(route[0]?["action"]) == "sniff" && Text(route[1]?["action"]) == "hijack-dns" && Text(route[2]?["action"]) == "route-options",
            "Sniffing, DNS interception and TLS fragmentation must stay ahead of routing rules.");
        Require(block == 3 && bank == 4 && intranet == 5 && address == 6,
            "Enabled routing rules must be emitted in their saved order.");
        Require(legacyDomain == 7 && legacyCidr == 8 && privateDefault == route.Count - 1,
            "Exclusions must follow routing rules and the profile's private-address default must stay last.");
        Require(!text.Contains("disabled.example.org", StringComparison.Ordinal), "A disabled rule reached the runtime configuration.");

        var blockRule = route[block]!.AsObject();
        Require(Text(blockRule["action"]) == "reject" && blockRule["outbound"] is null && blockRule["type"] is null &&
                Values(blockRule["domain"]).Single() == "tracker.example.org",
            "A block rule must reject exactly its own conditions.");
        var bankRule = route[bank]!.AsObject();
        var bankParts = bankRule["rules"]!.AsArray();
        Require(Text(bankRule["type"]) == "logical" && Text(bankRule["mode"]) == "and" && Text(bankRule["action"]) == "route" &&
                Text(bankRule["outbound"]) == "proxy" && bankParts.Count == 2 &&
                Values(bankParts[0]?["domain"]).Single() == "secure.example.org" &&
                bankParts[1]!["ip_is_private"]!.GetValue<bool>() && bankParts[1]!["invert"]!.GetValue<bool>(),
            "A tunnel rule must override the broader exclusion without capturing private addresses.");
        var intranetRule = route[intranet]!.AsObject();
        Require(intranetRule["type"] is null && Text(intranetRule["outbound"]) == "direct" &&
                Values(intranetRule["domain_suffix"]).Single() == "corp.example" &&
                intranetRule["port"]!.AsArray().Single()!.GetValue<int>() == 443,
            "Condition groups of a direct rule must be combined in one rule.");

        var tun = config["inbounds"]!.AsArray().First(node => Text(node?["type"]) == "tun")!;
        Require(Values(tun["route_exclude_address"]).Length == 0,
            "A TUN route exclusion would let traffic bypass an earlier block rule.");

        var dns = config["dns"]!["rules"]!.AsArray();
        Require(Find(dns, rule => Mentions(rule, "secure.example.org")) == 0 && Text(dns[0]?["server"]) == "cloudflare" &&
                Find(dns, rule => Mentions(rule, "corp.example")) == 1 && Text(dns[1]?["server"]) == "local" &&
                Find(dns, rule => Text(rule["domain_suffix"]) == "example.org") == 2 && Text(dns[2]?["server"]) == "local",
            "DNS routing must follow the same order so a tunnel rule is not resolved by the excluded zone's local DNS.");
        Require(Find(dns, rule => Mentions(rule, "tracker.example.org")) < 0, "A block rule must not add DNS routing.");
        Require(File.ReadAllText(source) == original, "Modified the source configuration.");
        Console.WriteLine("PASS: routing rules keep first-match order ahead of exclusions in route and DNS rules");
    }

    private static void CheckRouteExclusionSafety(string directory)
    {
        var source = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080).TunConfigPath;
        var legacy = SingBoxConfigDirectRules.Parse("cidr:203.0.113.0/24 preset:lan");

        string[] Exclusions(params SingBoxRoutingRule[] rules)
        {
            var config = JsonNode.Parse(EmitText(source, legacy, new SingBoxAdvancedRouting(rules)))!;
            Require(Find(config["route"]!["rules"]!.AsArray(),
                    rule => Text(rule["ip_cidr"]) == "203.0.113.0/24" && Text(rule["outbound"]) == "direct") >= 0,
                "An exclusion must stay a direct route rule when its TUN route exclusion is dropped.");
            return Values(config["inbounds"]!.AsArray().First(node => Text(node?["type"]) == "tun")!["route_exclude_address"]);
        }

        var direct = Exclusions(Rule("Direct app", SingBoxRoutingAction.Direct, "process:app.exe"));
        Require(direct.Contains("203.0.113.0/24") && direct.Contains("192.168.0.0/16") && direct.Contains("255.255.255.255/32"),
            "Direct rules must not disable TUN route exclusions.");

        var inactive = Exclusions(Rule("Off", SingBoxRoutingAction.Block, "process:app.exe", enabled: false),
            Rule("Direct", SingBoxRoutingAction.Direct, "port:22"));
        Require(inactive.SequenceEqual(direct), "A disabled block rule changed TUN route exclusions.");

        var tunnelApp = Exclusions(Rule("Tunnel app", SingBoxRoutingAction.Proxy, "process:app.exe"));
        Require(!tunnelApp.Contains("203.0.113.0/24") && !tunnelApp.Contains("255.255.255.255/32") &&
                tunnelApp.Contains("192.168.0.0/16") && tunnelApp.Contains("10.0.0.0/8") && tunnelApp.Contains("fc00::/7"),
            "A tunnel rule must reclaim public exclusions but leave private ranges outside the TUN.");

        var blockAddress = Exclusions(Rule("Block address", SingBoxRoutingAction.Block, "cidr:203.0.113.7"));
        Require(!blockAddress.Contains("203.0.113.0/24") && blockAddress.Contains("192.168.0.0/16") && blockAddress.Contains("255.255.255.255/32"),
            "A block rule must only reclaim the exclusions that overlap its addresses.");

        var blockElsewhere = Exclusions(Rule("Block elsewhere", SingBoxRoutingAction.Block, "cidr:198.51.100.0/24 port:443"));
        Require(blockElsewhere.SequenceEqual(direct), "A block rule for unrelated addresses changed TUN route exclusions.");

        var tunnelLan = Exclusions(Rule("Tunnel LAN host", SingBoxRoutingAction.Proxy, "cidr:192.168.1.0/24"));
        Require(!tunnelLan.Contains("192.168.0.0/16") && tunnelLan.Contains("10.0.0.0/8") && tunnelLan.Contains("203.0.113.0/24"),
            "A tunnel rule naming a private range must reclaim the overlapping private exclusion.");

        var blockAny = Exclusions(Rule("Block any", SingBoxRoutingAction.Block, "cidr:198.51.100.0/24 process:app.exe", SingBoxRoutingMatch.Any));
        var blockApp = Exclusions(Rule("Block app", SingBoxRoutingAction.Block, "process:app.exe"));
        Require(blockAny.Length == 0 && blockApp.Length == 0,
            "A block rule that can match any address must keep all traffic inside the TUN.");

        var explicitPrivate = JsonNode.Parse(EmitText(source, legacy, new SingBoxAdvancedRouting(
            [Rule("Tunnel LAN host", SingBoxRoutingAction.Proxy, "cidr:192.168.1.0/24")])))!;
        var explicitRule = explicitPrivate["route"]!["rules"]!.AsArray()
            .First(rule => rule is not null && Mentions(rule, "192.168.1.0/24") && Text(rule["outbound"]) == "proxy")!;
        Require(explicitRule["type"] is null && !Mentions(explicitRule, "ip_is_private"),
            "A tunnel rule naming a private range must be applied as written.");
        Console.WriteLine("PASS: TUN route exclusions never bypass an earlier tunnel or block rule");
    }

    private static void CheckTargets(string directory)
    {
        var source = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080).TunConfigPath;
        var backup = SingBoxProfileImporter.ImportVlessUriPair(BackupKey, directory, 2081).TunConfigPath;
        var third = SingBoxProfileImporter.ImportVlessUriPair(ThirdKey, directory, 2082).SystemProxyConfigPath;
        var targets = new Dictionary<string, IReadOnlyList<string>>
        {
            ["profile:Backup"] = [backup],
            ["group:sub"] = [backup, third, backup]
        };
        var routing = new SingBoxAdvancedRouting(
        [
            Rule("Video via backup", SingBoxRoutingAction.Outbound, "*.video.example", target: "profile:Backup"),
            Rule("Game via group", SingBoxRoutingAction.Outbound, "process:game.exe", target: "group:sub"),
            Rule("Port via backup", SingBoxRoutingAction.Outbound, "port:5000", target: "profile:Backup")
        ], targets);

        var config = JsonNode.Parse(EmitText(source, [], routing))!;
        var outbounds = config["outbounds"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        JsonObject Outbound(string? tag) => outbounds.Single(outbound => Text(outbound["tag"]) == tag);
        Require(Text(outbounds[0]["tag"]) == "proxy" && Text(outbounds[0]["server"]) == "198.51.100.10" &&
                Text(config["route"]!["final"]) == "proxy",
            "The profile's own outbound must stay the default route.");
        Require(outbounds.Select(outbound => Text(outbound["tag"])).Distinct().Count() == outbounds.Length &&
                outbounds.Count(outbound => Text(outbound["type"]) == "vless") == 4,
            "Target outbounds must be added once per target with unique tags.");

        var route = config["route"]!["rules"]!.AsArray();
        var video = route[Find(route, rule => Mentions(rule, "video.example"))]!.AsObject();
        var game = route[Find(route, rule => Mentions(rule, "game.exe"))]!.AsObject();
        var port = route[Find(route, rule => Mentions(rule, "[5000]"))]!.AsObject();
        var single = Outbound(Text(video["outbound"]));
        Require(Text(single["type"]) == "vless" && Text(single["server"]) == "198.51.100.20" && Text(port["outbound"]) == Text(single["tag"]),
            "Rules for one server must share that server's outbound.");
        Require(Mentions(video, "ip_is_private") && Text(video["type"]) == "logical",
            "A server rule must not capture private addresses unless it names them.");
        var group = Outbound(Text(game["outbound"]));
        Require(Text(group["type"]) == "urltest" &&
                Values(group["outbounds"]).Select(tag => Text(Outbound(tag)["server"])).SequenceEqual(new[] { "198.51.100.20", "198.51.100.30" }),
            "A group target must become a native urltest group of its distinct servers.");

        var lost = new SingBoxAdvancedRouting([Rule("Lost", SingBoxRoutingAction.Outbound, "example.com", target: "profile:Removed")], targets);
        Throws<InvalidOperationException>(() => SingBoxConfigDirectRules.CreateRuntimeConfig(source, [], null, lost).Dispose(),
            "A rule for a removed server must stop the connection instead of using another route.");
        Throws<InvalidOperationException>(() => SingBoxConfigDirectRules.CreateRuntimeConfig(source, [], null, lost with { Targets = null }).Dispose(),
            "A rule without resolved targets must stop the connection.");
        var broken = Path.Combine(directory, "broken.json");
        File.WriteAllText(broken, "not json");
        var unreadable = lost with { Targets = new Dictionary<string, IReadOnlyList<string>> { ["profile:Removed"] = [broken] } };
        Throws<InvalidOperationException>(() => SingBoxConfigDirectRules.CreateRuntimeConfig(source, [], null, unreadable).Dispose(),
            "A rule for an unreadable server config must stop the connection.");
        Require(Directory.GetFiles(directory, "*.runtime").Length == 0, "A rejected configuration left a runtime file behind.");
        Console.WriteLine("PASS: server and group targets become dedicated outbounds and a removed target fails closed");
    }

    private static void CheckSystemProxyAndBalancedFront(string directory)
    {
        var pair = SingBoxProfileImporter.ImportVlessUriPair(MainKey, directory, 2080);
        var backup = SingBoxProfileImporter.ImportVlessUriPair(BackupKey, directory, 2081).TunConfigPath;
        var proxy = JsonNode.Parse(EmitText(pair.SystemProxyConfigPath, [], new SingBoxAdvancedRouting(
        [
            Rule("Ads", SingBoxRoutingAction.Block, "keyword:ads"),
            Rule("Via tunnel", SingBoxRoutingAction.Proxy, "host:a.example")
        ])))!;
        var proxyRoute = proxy["route"]!["rules"]!.AsArray();
        Require(Text(proxyRoute[1]?["action"]) == "hijack-dns" && Text(proxyRoute[2]?["action"]) == "reject" &&
                Mentions(proxyRoute[3]!, "a.example") && proxyRoute[4]?["ip_is_private"] is not null && proxyRoute.Count == 5,
            "System proxy configs must receive the same ordered rules.");
        Require(proxy["dns"]!["rules"] is null, "A tunnel rule with nothing to override must not add DNS routing.");

        var routing = new SingBoxAdvancedRouting(
        [
            Rule("Via backup", SingBoxRoutingAction.Outbound, "*.video.example", target: "profile:Backup"),
            Rule("Via tunnel", SingBoxRoutingAction.Proxy, "host:a.example")
        ],
        new Dictionary<string, IReadOnlyList<string>> { ["profile:Backup"] = [backup] });
        using var runtime = SingBoxConfigDirectRules.CreateRuntimeConfig(pair.TunConfigPath, [], null, routing);
        var front = SingBoxBalancer.ParseConfig(SingBoxBalancer.CreateFrontConfigJson(File.ReadAllText(runtime.ConfigPath), 45678, "user", "pass"));
        var outbounds = front["outbounds"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        var extra = outbounds.Single(outbound => Text(outbound["type"]) == "vless");
        var frontRoute = front["route"]!["rules"]!.AsArray();
        Require(Text(outbounds[0]["type"]) == "socks" && Text(outbounds[0]["tag"]) == "proxy" && Text(extra["server"]) == "198.51.100.20",
            "Balancing must replace only the profile's own outbound.");
        Require(Text(frontRoute[Find(frontRoute, rule => Mentions(rule, "video.example"))]?["outbound"]) == Text(extra["tag"]) &&
                Text(frontRoute[Find(frontRoute, rule => Mentions(rule, "a.example"))]?["outbound"]) == "proxy",
            "Balanced mode must keep server rules on their server and tunnel rules on the balancer.");
        Console.WriteLine("PASS: system proxy and balanced front configs keep ordered routing rules and target outbounds");
    }

    private static SingBoxRoutingRule Rule(
        string name,
        SingBoxRoutingAction action,
        string conditions,
        SingBoxRoutingMatch match = SingBoxRoutingMatch.All,
        bool enabled = true,
        string? target = null)
    {
        return new SingBoxRoutingRule(Guid.NewGuid().ToString("N"), name, enabled, match, SingBoxConfigDirectRules.Parse(conditions), action, target);
    }

    private static string EmitText(
        string source,
        IReadOnlyList<SingBoxDirectRule> legacy,
        SingBoxAdvancedRouting? routing,
        SingBoxTlsFragmentOptions? fragmentation = null)
    {
        using var runtime = SingBoxConfigDirectRules.CreateRuntimeConfig(source, legacy, fragmentation, routing);
        return File.ReadAllText(runtime.ConfigPath);
    }

    private static int Find(JsonArray rules, Func<JsonObject, bool> match)
    {
        for (var index = 0; index < rules.Count; index++)
        {
            if (rules[index] is JsonObject rule && match(rule))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool Mentions(JsonNode rule, string text) => rule.ToJsonString().Contains(text, StringComparison.Ordinal);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string[] Values(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            return array.Select(Text).OfType<string>().ToArray();
        }

        return Text(node) is { } single ? [single] : [];
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
