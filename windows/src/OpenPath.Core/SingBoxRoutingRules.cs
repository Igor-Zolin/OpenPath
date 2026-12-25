using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenPath.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SingBoxRoutingAction>))]
public enum SingBoxRoutingAction
{
    Direct,
    Proxy,
    Block,
    Outbound
}

[JsonConverter(typeof(JsonStringEnumConverter<SingBoxRoutingMatch>))]
public enum SingBoxRoutingMatch
{
    All,
    Any
}

public sealed record SingBoxRoutingRule(
    string Id,
    string Name,
    bool Enabled,
    SingBoxRoutingMatch Match,
    IReadOnlyList<SingBoxDirectRule> Conditions,
    SingBoxRoutingAction Action,
    string? Target = null);

public sealed record SingBoxAdvancedRouting(
    IReadOnlyList<SingBoxRoutingRule> Rules,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Targets = null)
{
    // null keeps profile routing. An empty selection explicitly sends unmatched traffic directly.
    public IReadOnlyList<SingBoxDirectRule>? TunnelSelection { get; init; }
    public bool IsActive => TunnelSelection is not null || Rules is not null && Rules.Any(rule => rule is { Enabled: true });
}

/// <summary>
/// Validates, parses and exchanges ordered routing rules. Conditions reuse the
/// exclusion rule types; the first enabled rule that matches decides the route.
/// </summary>
public static class SingBoxRoutingRules
{
    public const int MaxRules = 100;
    public const int MaxConditions = 100;
    public const int MaxNameLength = 80;
    public const string ProfileTargetPrefix = "profile:";
    public const string GroupTargetPrefix = "group:";

    private const int ExportVersion = 1;
    private const string ExportFormat = "openpath-routing-rules";

    private static readonly string[] ConditionTypes =
        ["domain", "domain_suffix", "domain_keyword", "domain_regex", "ip_cidr", "process_name", "port", "port_range", "network", "preset"];

    public static string ProfileTarget(string name) => ProfileTargetPrefix + name;

    public static string GroupTarget(string id) => GroupTargetPrefix + id;

    public static IReadOnlyList<SingBoxRoutingRule> Normalize(IEnumerable<SingBoxRoutingRule>? rules)
    {
        var result = new List<SingBoxRoutingRule>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules ?? [])
        {
            if (rule is null)
            {
                continue;
            }

            var normalized = NormalizeRule(rule);
            if (!ids.Add(normalized.Id))
            {
                normalized = normalized with { Id = Guid.NewGuid().ToString("N") };
                ids.Add(normalized.Id);
            }

            result.Add(normalized);
        }

        if (result.Count > MaxRules)
        {
            throw new ArgumentException($"Enter no more than {MaxRules} routing rules.");
        }

        return result;
    }

    public static SingBoxRoutingRule NormalizeRule(SingBoxRoutingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var name = rule.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new ArgumentException("Enter a name for the routing rule.");
        }

        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"Routing rule names are limited to {MaxNameLength} characters.");
        }

        if (!Enum.IsDefined(rule.Match) || !Enum.IsDefined(rule.Action))
        {
            throw new ArgumentException($"Routing rule '{name}' has an unsupported match mode or action.");
        }

        var conditions = NormalizeConditions(rule.Conditions);
        if (conditions.Count == 0)
        {
            throw new ArgumentException($"Routing rule '{name}' needs at least one condition.");
        }

        var target = rule.Action == SingBoxRoutingAction.Outbound ? rule.Target?.Trim() : null;
        if (rule.Action == SingBoxRoutingAction.Outbound && string.IsNullOrEmpty(target))
        {
            throw new ArgumentException($"Routing rule '{name}' needs a target server or group.");
        }

        var id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim();
        return new SingBoxRoutingRule(id, name, rule.Enabled, rule.Match, conditions, rule.Action, target);
    }

    public static IReadOnlyList<SingBoxDirectRule> ParseConditions(string kind, string? input)
    {
        var value = input?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            throw new ArgumentException("Enter a value for the condition.");
        }

        IEnumerable<SingBoxDirectRule> conditions = kind switch
        {
            "domain_regex" or "process_name" or "preset" => new[] { new SingBoxDirectRule(kind, value) },
            "port" => SplitValues(value).Select(part => SingBoxConfigDirectRules.Parse($"port:{part}").Single()),
            "domain" or "domain_suffix" or "domain_keyword" or "ip_cidr" or "network" =>
                SplitValues(value).Select(part => new SingBoxDirectRule(kind, part)),
            _ => throw new ArgumentException($"Unknown condition type '{kind}'.")
        };
        return NormalizeConditions(conditions.ToArray());
    }

    public static void Export(string path, IEnumerable<SingBoxRoutingRule> rules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var document = new RoutingExport(ExportFormat, ExportVersion, Normalize(rules).ToList());
        File.WriteAllText(path, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static IReadOnlyList<SingBoxRoutingRule> Import(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        try
        {
            var document = JsonSerializer.Deserialize<RoutingExport>(File.ReadAllText(path));
            if (document is null || !string.Equals(document.Format, ExportFormat, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The file is not an OpenPath routing rules export.");
            }

            if (document.Version != ExportVersion)
            {
                throw new InvalidOperationException($"Unsupported routing rules export version: {document.Version}.");
            }

            return Normalize(document.Rules ?? []);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Could not parse routing rules file: {exception.Message}", exception);
        }
    }

    private static IReadOnlyList<SingBoxDirectRule> NormalizeConditions(IEnumerable<SingBoxDirectRule>? conditions)
    {
        var normalized = SingBoxConfigDirectRules.Normalize(conditions ?? []);
        foreach (var condition in normalized)
        {
            if (!ConditionTypes.Contains(condition.Type, StringComparer.Ordinal) ||
                (condition.Type == "network" && condition.Value is not ("tcp" or "udp")))
            {
                throw new ArgumentException($"'{condition.Type}:{condition.Value}' cannot be used as a routing rule condition.");
            }
        }

        if (normalized.Count > MaxConditions)
        {
            throw new ArgumentException($"Enter no more than {MaxConditions} conditions per routing rule.");
        }

        return normalized;
    }

    private static string[] SplitValues(string value) =>
        value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed record RoutingExport(string Format, int Version, List<SingBoxRoutingRule>? Rules);
}
