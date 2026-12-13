using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LinkSuite.Service.Platform;

internal static class NetworkHelper
{
    /// <summary>LAN IPv4 addresses, best candidate (has a gateway, not a virtual adapter) first.</summary>
    public static List<string> GetLanAddresses()
    {
        var found = new List<(string Ip, int Score)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var props = nic.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                            && !g.Address.Equals(System.Net.IPAddress.Any));
            var description = (nic.Description + " " + nic.Name).ToLowerInvariant();
            var isVirtual = description.Contains("vethernet") || description.Contains("vmware")
                            || description.Contains("virtualbox") || description.Contains("hyper-v")
                            || description.Contains("vpn") || description.Contains("wsl");

            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address.ToString();
                if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;
                found.Add((ip, (hasGateway ? 2 : 0) + (isVirtual ? 0 : 1)));
            }
        }
        return found.OrderByDescending(f => f.Score).Select(f => f.Ip).Distinct().ToList();
    }
}
