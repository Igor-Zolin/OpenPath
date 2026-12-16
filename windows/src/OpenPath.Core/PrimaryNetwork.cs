using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OpenPath.Core;

public sealed record Ipv4Adapter(string Name, string Description, NetworkInterfaceType Type, IPAddress? Gateway);

public enum PrimaryRouteStatus
{
    Resolved,
    InterfaceUnavailable,
    GatewayUnavailable,
    NoAdapter
}

public sealed record PrimaryRoute(PrimaryRouteStatus Status, string? InterfaceName, IPAddress? Gateway);

public static class PrimaryNetwork
{
    public static IReadOnlyList<Ipv4Adapter> GetAdapters()
    {
        var adapters = new List<Ipv4Adapter>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var properties = adapter.GetIPProperties();
                if (!properties.UnicastAddresses.Any(address => address.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    continue;
                }

                var gateway = properties.GatewayAddresses.Select(entry => entry.Address).FirstOrDefault(address =>
                    address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
                adapters.Add(new Ipv4Adapter(adapter.Name, adapter.Description, adapter.NetworkInterfaceType, gateway));
            }
            catch (NetworkInformationException)
            {
                // The adapter was removed while it was being read.
            }
        }

        return adapters;
    }

    public static Ipv4Adapter? FindPrimary(IReadOnlyList<Ipv4Adapter> adapters) => adapters
        .Where(adapter => adapter.Gateway is not null)
        .OrderBy(adapter => adapter.Type == NetworkInterfaceType.Ethernet ? 0 : 1)
        .FirstOrDefault();

    public static PrimaryRoute Resolve(string? interfaceName, IPAddress? gateway) =>
        Resolve(string.IsNullOrWhiteSpace(interfaceName) || gateway is null ? GetAdapters() : [], interfaceName, gateway);

    // Unset values follow the current network. Explicit values are never replaced by another adapter.
    public static PrimaryRoute Resolve(IReadOnlyList<Ipv4Adapter> adapters, string? interfaceName, IPAddress? gateway)
    {
        var name = string.IsNullOrWhiteSpace(interfaceName) ? null : interfaceName.Trim();
        if (name is not null)
        {
            if (gateway is not null)
            {
                return new PrimaryRoute(PrimaryRouteStatus.Resolved, name, gateway);
            }

            var selected = adapters.FirstOrDefault(adapter => adapter.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return selected is null ? new PrimaryRoute(PrimaryRouteStatus.InterfaceUnavailable, name, null)
                : selected.Gateway is null ? new PrimaryRoute(PrimaryRouteStatus.GatewayUnavailable, name, null)
                : new PrimaryRoute(PrimaryRouteStatus.Resolved, name, selected.Gateway);
        }

        var primary = (gateway is null ? null : adapters.FirstOrDefault(adapter => gateway.Equals(adapter.Gateway)))
            ?? FindPrimary(adapters);
        return primary is null
            ? new PrimaryRoute(PrimaryRouteStatus.NoAdapter, null, gateway)
            : new PrimaryRoute(PrimaryRouteStatus.Resolved, primary.Name, gateway ?? primary.Gateway);
    }
}

// The gateway field of a profile form. A suggested gateway is displayed but not saved,
// so the profile keeps following the network until the user enters a different address.
public sealed class GatewayDraft(string? savedGateway)
{
    private string? suggestion;

    public string Gateway { get; private set; } = savedGateway?.Trim() ?? string.Empty;

    public bool IsPinned => Gateway.Length > 0 && Gateway != suggestion;

    public string? Pinned => IsPinned ? Gateway : null;

    public void Edit(string? text) => Gateway = text?.Trim() ?? string.Empty;

    public void InterfaceEdited(IReadOnlyList<Ipv4Adapter> adapters, string? interfaceName)
    {
        if (!IsPinned)
        {
            InterfaceChosen(adapters, interfaceName);
        }
    }

    public void InterfaceChosen(IReadOnlyList<Ipv4Adapter> adapters, string? interfaceName)
    {
        suggestion = PrimaryNetwork.Resolve(adapters, interfaceName, null).Gateway?.ToString();
        Gateway = suggestion ?? string.Empty;
    }
}
