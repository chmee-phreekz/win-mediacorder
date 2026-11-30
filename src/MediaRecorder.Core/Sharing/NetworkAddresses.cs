using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MediaRecorder.Core.Sharing;

/// <summary>Eine IPv4-Adresse des PCs, unter der Geräte im lokalen Netz (WLAN) den Download-Server erreichen.</summary>
public sealed record LanAddress(IPAddress Address, string InterfaceName, string Description, bool HasGateway, bool IsVirtual)
{
    public string Text => Address.ToString();

    /// <summary>Für die Auswahlliste, z. B. „192.168.1.20 (WLAN)“.</summary>
    public string Display => string.IsNullOrWhiteSpace(InterfaceName) ? Text : $"{Text} ({InterfaceName})";

    public override string ToString() => Display;
}

public static class NetworkAddresses
{
    // Typische virtuelle Adapter: über sie erreicht kein Smartphone den PC.
    private static readonly string[] VirtualHints =
    {
        "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "wsl", "docker", "loopback",
        "tap-", "tap adapter", "tunnel", "vpn", "wireguard", "tailscale", "zerotier", "hamachi", "bluetooth", "npcap",
    };

    /// <summary>
    /// Darf dieser Absender laden? Nur Geräte aus privaten Netzen (10/8, 172.16/12, 192.168/16), link-lokal und der PC selbst.
    /// Der Server ist fürs Intranet gedacht; Anfragen aus dem Internet (z. B. bei Portweiterleitung) werden abgewiesen.
    /// </summary>
    public static bool IsLocalNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return IsPrivateIPv4(address) || (b[0] == 169 && b[1] == 254);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC; // fc00::/7 (ULA)
        }
        return false;
    }

    public static bool IsPrivateIPv4(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static bool LooksVirtual(string name, string description)
    {
        var text = $"{name} {description}".ToLowerInvariant();
        return VirtualHints.Any(text.Contains);
    }

    /// <summary>
    /// Sortiert die Kandidaten: echte Netzwerkkarte vor virtueller, private Adresse vor anderen, mit Gateway
    /// (also das Netz, über das auch das WLAN läuft) vor ohne. Loopback und IPv6 fallen heraus.
    /// </summary>
    public static IReadOnlyList<LanAddress> Rank(IEnumerable<LanAddress> candidates) => candidates
        .Where(c => c.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(c.Address))
        .Select((c, i) => (c, i))
        .OrderByDescending(x => Score(x.c))
        .ThenBy(x => x.i)
        .Select(x => x.c)
        .DistinctBy(c => c.Address)
        .ToList();

    private static int Score(LanAddress c) =>
        (IsPrivateIPv4(c.Address) ? 8 : IsLocalNetwork(c.Address) ? 0 : 2) // link-lokal (169.254) ganz nach hinten
        + (c.IsVirtual ? 0 : 4)
        + (c.HasGateway ? 2 : 0);

    /// <summary>IPv4-Adressen aller aktiven Netzwerkkarten, beste zuerst. Die erste ist der Vorschlag für die Download-Links.</summary>
    public static IReadOnlyList<LanAddress> Discover()
    {
        var list = new List<LanAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }

                bool gateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                bool isVirtual = LooksVirtual(nic.Name, nic.Description);
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    list.Add(new LanAddress(ua.Address, nic.Name, nic.Description, gateway, isVirtual));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Keine Netzwerkinformation verfügbar: leere Liste, die Seite zeigt dann einen Hinweis.
        }
        return Rank(list);
    }
}
