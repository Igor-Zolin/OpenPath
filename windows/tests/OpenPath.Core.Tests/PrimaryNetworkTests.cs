using System.Net;
using System.Net.NetworkInformation;
using OpenPath.Core;

internal static class PrimaryNetworkTests
{
    private static readonly Ipv4Adapter Ethernet = Adapter("Ethernet", NetworkInterfaceType.Ethernet, "192.168.1.1");
    private static readonly Ipv4Adapter WiFi = Adapter("Wi-Fi", NetworkInterfaceType.Wireless80211, "10.0.0.1");
    private static readonly Ipv4Adapter Isolated = Adapter("vEthernet", NetworkInterfaceType.Ethernet, null);

    public static void Run()
    {
        CheckAutomaticRoute();
        CheckExplicitRoute();
        CheckGatewayDraft();
        CheckSystemAdapters();
    }

    private static void CheckAutomaticRoute()
    {
        var route = PrimaryNetwork.Resolve([Isolated, WiFi, Ethernet], null, null);
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.Resolved, "Ethernet", IPAddress.Parse("192.168.1.1")),
            "Automatic selection must prefer a wired adapter that has an IPv4 gateway.");

        route = PrimaryNetwork.Resolve([Isolated, WiFi], " ", null);
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.Resolved, "Wi-Fi", IPAddress.Parse("10.0.0.1")),
            "Automatic selection must follow the network after the wired adapter disappears.");

        Assert(PrimaryNetwork.Resolve([Isolated], null, null).Status == PrimaryRouteStatus.NoAdapter &&
            PrimaryNetwork.Resolve([], null, IPAddress.Parse("192.168.1.1")).Status == PrimaryRouteStatus.NoAdapter,
            "Automatic selection must report that no adapter has an IPv4 gateway.");

        route = PrimaryNetwork.Resolve([Ethernet, WiFi], null, IPAddress.Parse("10.0.0.1"));
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.Resolved, "Wi-Fi", IPAddress.Parse("10.0.0.1")),
            "A pinned gateway must select the adapter that owns it.");

        route = PrimaryNetwork.Resolve([Ethernet, WiFi], null, IPAddress.Parse("172.16.0.1"));
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.Resolved, "Ethernet", IPAddress.Parse("172.16.0.1")),
            "A pinned gateway must be kept when no adapter reports it.");
        Console.WriteLine("PASS: automatic primary route follows the connected adapters and keeps a pinned gateway");
    }

    private static void CheckExplicitRoute()
    {
        var route = PrimaryNetwork.Resolve([Ethernet, WiFi], "wi-fi", null);
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.Resolved, "wi-fi", IPAddress.Parse("10.0.0.1")),
            "An explicit interface must use its own gateway.");

        var renewed = Adapter("Wi-Fi", NetworkInterfaceType.Wireless80211, "10.0.8.1");
        Assert(Equals(PrimaryNetwork.Resolve([Ethernet, renewed], "Wi-Fi", null).Gateway, IPAddress.Parse("10.0.8.1")),
            "An unset gateway must be read again after the network changes.");

        route = PrimaryNetwork.Resolve([Ethernet], "Wi-Fi", null);
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.InterfaceUnavailable, "Wi-Fi", null),
            "A missing explicit interface must not be replaced by another adapter.");

        route = PrimaryNetwork.Resolve([Ethernet, Isolated], "vEthernet", null);
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.GatewayUnavailable, "vEthernet", null),
            "An explicit interface without a gateway must not borrow another adapter's gateway.");

        route = PrimaryNetwork.Resolve([], " Wi-Fi 2 ", IPAddress.Parse("172.16.0.1"));
        Assert(route == new PrimaryRoute(PrimaryRouteStatus.Resolved, "Wi-Fi 2", IPAddress.Parse("172.16.0.1")),
            "Explicit interface and gateway must be used as saved.");
        Console.WriteLine("PASS: explicit primary interface and gateway are never replaced by another adapter");
    }

    private static void CheckGatewayDraft()
    {
        IReadOnlyList<Ipv4Adapter> adapters = [Ethernet, WiFi, Isolated];

        var draft = new GatewayDraft(null);
        draft.InterfaceEdited(adapters, null);
        Assert(draft is { Gateway: "192.168.1.1", IsPinned: false, Pinned: null },
            "A new profile must show the detected gateway without saving it.");

        draft.InterfaceEdited(adapters, "Wi-Fi");
        Assert(draft is { Gateway: "10.0.0.1", Pinned: null }, "Switching interfaces must update the suggested gateway.");

        draft.InterfaceEdited(adapters, "Wi-F");
        Assert(draft is { Gateway: "", Pinned: null }, "An unknown interface must not keep another adapter's gateway.");

        draft.InterfaceEdited(adapters, "vEthernet");
        Assert(draft is { Gateway: "", Pinned: null }, "An interface without a gateway must leave the gateway empty.");

        draft.InterfaceEdited(adapters, "Wi-Fi");
        draft.Edit(" 10.0.0.254 ");
        Assert(draft is { Gateway: "10.0.0.254", Pinned: "10.0.0.254" }, "A typed gateway must be saved as entered.");

        draft.InterfaceEdited(adapters, "Ethernet");
        Assert(draft.Pinned == "10.0.0.254", "Typing an interface name must keep a manual gateway.");

        draft.InterfaceChosen(adapters, "Ethernet");
        Assert(draft is { Gateway: "192.168.1.1", Pinned: null }, "Choosing an interface must replace a manual gateway.");

        draft.Edit("192.168.1.2");
        draft.Edit(string.Empty);
        Assert(draft is { Gateway: "", Pinned: null }, "A cleared gateway must return to automatic detection.");

        draft = new GatewayDraft("192.168.1.1");
        draft.InterfaceEdited(adapters, "Ethernet");
        Assert(draft.Pinned == "192.168.1.1", "A saved gateway must stay pinned even when it matches the detected one.");

        draft.InterfaceEdited(adapters, "Wi-Fi");
        Assert(draft.Pinned == "192.168.1.1", "A saved gateway must survive typing another interface name.");

        draft.InterfaceChosen(adapters, null);
        Assert(draft is { Gateway: "192.168.1.1", Pinned: null }, "Choosing automatic must return a saved gateway to detection.");

        draft = new GatewayDraft("192.168.1.1");
        draft.InterfaceChosen([], "Wi-Fi");
        Assert(draft is { Gateway: "", Pinned: null }, "Choosing an interface without a gateway must clear the previous one.");
        Console.WriteLine("PASS: gateway suggestions follow the interface and manual gateways stay pinned");
    }

    private static void CheckSystemAdapters()
    {
        var adapters = PrimaryNetwork.GetAdapters();
        Assert(adapters.All(adapter => adapter.Name.Length > 0 &&
            adapter.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)),
            "Loopback and tunnel adapters must not be offered as the primary interface.");
        var route = PrimaryNetwork.Resolve(adapters, null, null);
        Assert(route.Status == (adapters.Any(adapter => adapter.Gateway is not null)
            ? PrimaryRouteStatus.Resolved : PrimaryRouteStatus.NoAdapter),
            "Automatic selection must match the adapters reported by Windows.");
        Console.WriteLine($"PASS: Windows adapters enumerate ({adapters.Count} with IPv4, automatic route: {route.InterfaceName ?? "none"})");
    }

    private static Ipv4Adapter Adapter(string name, NetworkInterfaceType type, string? gateway) =>
        new(name, name + " adapter", type, gateway is null ? null : IPAddress.Parse(gateway));

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
