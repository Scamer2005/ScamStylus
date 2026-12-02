using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ScamStylus.Core.Models;

namespace ScamStylus.Core.Network;

public sealed record LocalNetworkEndpointInfo(
    IPAddress Address,
    IPAddress BroadcastAddress,
    ConnectionTransportType TransportType,
    string InterfaceName);

public static class NetworkInterfaceClassifier
{
    public static ConnectionTransportType ClassifyInterface(
        string name,
        string description,
        NetworkInterfaceType interfaceType,
        IPAddress? address = null)
    {
        string combined = $"{name} {description}".ToLowerInvariant();

        if (combined.Contains("usb", StringComparison.Ordinal) ||
            combined.Contains("ncm", StringComparison.Ordinal) ||
            combined.Contains("rndis", StringComparison.Ordinal) ||
            combined.Contains("ecm", StringComparison.Ordinal) ||
            combined.Contains("gadget", StringComparison.Ordinal) ||
            combined.Contains("scamstylus", StringComparison.Ordinal) ||
            combined.Contains("enx", StringComparison.Ordinal) && combined.Contains("usb", StringComparison.Ordinal))
        {
            return ConnectionTransportType.UsbNetwork;
        }

        if (address is not null)
        {
            byte[] bytes = address.GetAddressBytes();
            // Dedicated ScamStylus USB gadget subnet 172.31.66.x
            if (bytes.Length == 4 && bytes[0] == 172 && bytes[1] == 31 && bytes[2] == 66)
            {
                return ConnectionTransportType.UsbNetwork;
            }
        }

        if (interfaceType is NetworkInterfaceType.Wireless80211 ||
            combined.Contains("wlan", StringComparison.Ordinal) ||
            combined.Contains("wi-fi", StringComparison.Ordinal) ||
            combined.Contains("wifi", StringComparison.Ordinal) ||
            combined.Contains("wlp", StringComparison.Ordinal))
        {
            return ConnectionTransportType.Wlan;
        }

        if (interfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT ||
            combined.Contains("eth", StringComparison.Ordinal) ||
            combined.Contains("enp", StringComparison.Ordinal) ||
            combined.Contains("eno", StringComparison.Ordinal))
        {
            return ConnectionTransportType.Lan;
        }

        return ConnectionTransportType.Unknown;
    }

    public static IReadOnlyList<LocalNetworkEndpointInfo> GetActiveIpv4Endpoints()
    {
        var results = new List<LocalNetworkEndpointInfo>();

        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return results;
        }

        foreach (NetworkInterface nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties props;
            try
            {
                props = nic.GetIPProperties();
            }
            catch
            {
                continue;
            }

            foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
            {
                try
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    IPAddress ip = unicast.Address;
                    IPAddress? mask = unicast.IPv4Mask;
                    IPAddress broadcast = ComputeBroadcastAddress(ip, mask);
                    ConnectionTransportType transport = ClassifyInterface(
                        nic.Name,
                        nic.Description,
                        nic.NetworkInterfaceType,
                        ip);

                    results.Add(new LocalNetworkEndpointInfo(ip, broadcast, transport, nic.Name));
                }
                catch
                {
                    // Skip virtual/unconfigured interfaces that throw on IPv4Mask
                }
            }
        }

        return results;
    }

    public static IPAddress ComputeBroadcastAddress(IPAddress address, IPAddress? subnetMask)
    {
        if (subnetMask is null)
        {
            return IPAddress.Broadcast;
        }

        byte[] ipBytes = address.GetAddressBytes();
        byte[] maskBytes = subnetMask.GetAddressBytes();

        if (ipBytes.Length != 4 || maskBytes.Length != 4)
        {
            return IPAddress.Broadcast;
        }

        // If mask is invalid/zero, fall back to global broadcast
        if (maskBytes.All(b => b == 0))
        {
            return IPAddress.Broadcast;
        }

        byte[] broadcastBytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
        }

        return new IPAddress(broadcastBytes);
    }

    public static int GetTransportPriority(ConnectionTransportType transport) =>
        transport switch
        {
            ConnectionTransportType.UsbNetwork => 0,
            ConnectionTransportType.Lan => 1,
            ConnectionTransportType.Wlan => 2,
            _ => 3
        };
}
