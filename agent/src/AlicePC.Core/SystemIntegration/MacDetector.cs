using System.Net.NetworkInformation;
using AlicePC.Protocol;

namespace AlicePC.SystemIntegration;

/// <summary>A physical Ethernet adapter candidate for Wake-on-LAN.</summary>
public sealed record AdapterInfo(
    string Name,
    string Description,
    string Mac,
    bool IsUp,
    string InterfaceType)
{
    public string MacDisplay => ProtocolValues.FormatMacForDisplay(Mac);
}

/// <summary>
/// Finds a physical Ethernet adapter for Wake-on-LAN. Virtual adapters, loopback, tunnels,
/// Bluetooth PAN, Wi-Fi and filter pseudo-adapters are excluded; an Up Ethernet adapter wins.
/// </summary>
public static class MacDetector
{
    // Substrings (lower-case) that mark an interface as virtual / non-Ethernet / a filter clone.
    private static readonly string[] ExcludedFragments =
    {
        "virtual", "hyper-v", "vethernet", "vmware", "vbox", "virtualbox", "qemu", "xen", "parallels",
        "wsl", "docker", "loopback", "pseudo", "bluetooth", "wi-fi direct", "wifi direct",
        "kernel debug", "wan miniport", "teredo", "ip-https", "6to4", "isatap", "pppoe", "pptp",
        "l2tp", "sstp", "ikev2", "tap-windows", "tap adapter", "wintun", "wireguard", "openvpn",
        "zerotier", "tailscale", "nordlynx", "npcap", "sangfor", "vpn", "-wfp", "wfp native",
        "qos packet", "lightweight filter", "native mac layer", "native wifi filter",
        "virtual wifi filter", "virtual switch extension", "filter driver", "miniport",
        "network monitor", "tunnel adapter", "microsoft kernel debug", "bluetooth device",
    };

    // Known virtual-machine OUIs (first 3 bytes of MAC): VirtualBox, VMware, Hyper-V, QEMU, Xen, Parallels.
    private static readonly string[] VirtualOuiPrefixes =
    {
        "080027", "000C29", "005056", "000569", "001C14", "00155D", "525400", "00163E", "001C42",
    };

    private static readonly HashSet<NetworkInterfaceType> EthernetTypes = new()
    {
        NetworkInterfaceType.Ethernet,
        NetworkInterfaceType.GigabitEthernet,
        NetworkInterfaceType.FastEthernetT,
        NetworkInterfaceType.FastEthernetFx,
        NetworkInterfaceType.Ethernet3Megabit,
    };

    /// <summary>Enumerates physical Ethernet adapters, best candidate first.</summary>
    public static IReadOnlyList<AdapterInfo> DetectAdapters()
    {
        var result = new List<AdapterInfo>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return result;
        }

        foreach (var nic in interfaces)
        {
            try
            {
                if (!IsPhysicalEthernet(nic))
                {
                    continue;
                }

                var mac = nic.GetPhysicalAddress().ToString().ToUpperInvariant();
                if (!ProtocolValues.TryNormalizeMac(mac, out var normalized) || normalized.Length != 12)
                {
                    continue;
                }

                if (IsVirtualMac(normalized))
                {
                    continue;
                }

                result.Add(new AdapterInfo(
                    nic.Name ?? string.Empty,
                    nic.Description ?? string.Empty,
                    normalized,
                    nic.OperationalStatus == OperationalStatus.Up,
                    nic.NetworkInterfaceType.ToString()));
            }
            catch
            {
                // Skip an interface that failed to report its properties.
            }
        }

        return SortAndDeduplicate(result);
    }

    /// <summary>Detects the best physical Ethernet MAC, or null when none is found.</summary>
    public static string? DetectBestMac()
    {
        var adapters = DetectAdapters();
        return adapters.Count > 0 ? adapters[0].Mac : null;
    }

    /// <summary>Pure selection logic (unit-testable): Up first, then stable name order; one entry per MAC.</summary>
    public static IReadOnlyList<AdapterInfo> SortAndDeduplicate(IEnumerable<AdapterInfo> adapters)
    {
        var seenMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<AdapterInfo>();
        foreach (var adapter in adapters.OrderBy(a => a.IsUp ? 0 : 1)
                     .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(a => a.Description, StringComparer.OrdinalIgnoreCase))
        {
            if (adapter.Mac.Length != 12 || string.IsNullOrEmpty(adapter.Name))
            {
                continue;
            }

            if (IsVirtualMac(adapter.Mac) || IsVirtualName(adapter.Name, adapter.Description))
            {
                continue;
            }

            if (seenMacs.Add(adapter.Mac))
            {
                list.Add(adapter);
            }
        }

        return list;
    }

    public static bool IsVirtualName(string? name, string? description)
    {
        var text = $"{name} {description}".ToLowerInvariant();
        foreach (var fragment in ExcludedFragments)
        {
            if (text.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsVirtualMac(string mac12)
    {
        if (mac12.Length < 6)
        {
            return true;
        }

        var prefix = mac12[..6].ToUpperInvariant();
        return VirtualOuiPrefixes.Contains(prefix, StringComparer.Ordinal);
    }

    private static bool IsPhysicalEthernet(NetworkInterface nic)
    {
        if (!EthernetTypes.Contains(nic.NetworkInterfaceType))
        {
            return false;
        }

        if (IsVirtualName(nic.Name, nic.Description))
        {
            return false;
        }

        // Filter pseudo-adapters (WFP/QoS/Native MAC layer etc.) have the parent MAC and status Unknown.
        if (nic.OperationalStatus == OperationalStatus.Unknown)
        {
            return false;
        }

        var bytes = nic.GetPhysicalAddress().GetAddressBytes();
        if (bytes.Length != 6 || bytes.All(b => b == 0) || (bytes[0] & 0x01) != 0)
        {
            return false;
        }

        return true;
    }
}
