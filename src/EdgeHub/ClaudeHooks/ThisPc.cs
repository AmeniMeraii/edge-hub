using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace EdgeHub.ClaudeHooks;

/// <summary>A network of the PC's virtual adapters (WSL, Hyper-V…): whatever comes from it runs on the PC.</summary>
public sealed record VirtualNetwork(IPAddress Address, int PrefixLength)
{
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        byte[] network = Address.GetAddressBytes(), candidate = address.GetAddressBytes();
        if (network.Length != candidate.Length)
        {
            return false;
        }

        int bits = Math.Clamp(PrefixLength, 0, network.Length * 8);
        for (int i = 0; i < network.Length && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((network[i] & mask) != (candidate[i] & mask))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Tells a request made on this PC from one made by another device. The hooks are taken from the PC only; Allow and
/// Refuse never are, since anything running on the PC (an agent, a script, a WSL distribution or a virtual machine)
/// could press them.
/// </summary>
public static partial class ThisPc
{
    public static bool IsTheCaller(ConnectionInfo connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return IsTheCaller(connection.RemoteIpAddress, connection.LocalIpAddress, OwnAddresses(), VirtualNetworks());
    }

    /// <summary>
    /// Whether this device may Allow or Refuse: not the PC, and one of <paramref name="tablets"/> when the list is set
    /// (<c>ClaudeCode:TabletAddresses</c>).
    /// </summary>
    public static bool MayDecide(ConnectionInfo connection, IReadOnlyCollection<IPAddress> tablets)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tablets);
        return !IsTheCaller(connection)
            && (tablets.Count == 0 || (connection.RemoteIpAddress is { } remote && tablets.Select(Plain).Contains(Plain(remote))));
    }

    /// <param name="remote">Null for a request made inside the service, as in the tests.</param>
    /// <param name="local">The address the request reached: the same as <paramref name="remote"/> means the same machine.</param>
    /// <param name="own">The PC's addresses, on every network adapter; null when they cannot be read.</param>
    /// <param name="virtualNetworks">The networks of the PC's virtual adapters.</param>
    public static bool IsTheCaller(IPAddress? remote, IPAddress? local, IEnumerable<IPAddress>? own, IEnumerable<VirtualNetwork>? virtualNetworks = null)
    {
        // Unknown addresses: taken as the PC, so that the tablet's answers are refused rather than wrongly accepted.
        if (remote is null || own is null)
        {
            return true;
        }

        IPAddress caller = Plain(remote);
        return IPAddress.IsLoopback(caller)
            || (local is not null && Plain(local).Equals(caller))
            || own.Select(Plain).Contains(caller)
            // A link-local network (fe80::/64) is on every adapter, the home network's too: the PC's own link-local
            // addresses are among its addresses already.
            || (virtualNetworks ?? []).Any(network => !network.Address.IsIPv6LinkLocal && network.Contains(caller));
    }

    /// <summary>Whether a hook surely comes from the PC: when its addresses cannot be read, only from itself.</summary>
    public static bool IsSurelyTheCaller(ConnectionInfo connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return IsSurelyTheCaller(connection.RemoteIpAddress, connection.LocalIpAddress, OwnAddresses(), VirtualNetworks());
    }

    /// <inheritdoc cref="IsTheCaller(IPAddress?, IPAddress?, IEnumerable{IPAddress}?, IEnumerable{VirtualNetwork}?)"/>
    public static bool IsSurelyTheCaller(IPAddress? remote, IPAddress? local, IEnumerable<IPAddress>? own, IEnumerable<VirtualNetwork>? virtualNetworks = null)
    {
        if (remote is not null && own is null)
        {
            IPAddress caller = Plain(remote);
            return IPAddress.IsLoopback(caller) || (local is not null && Plain(local).Equals(caller));
        }

        return IsTheCaller(remote, local, own, virtualNetworks);
    }

    /// <summary>The addresses of every network adapter of the PC, read again at each call (the Wi-Fi can change), or null.</summary>
    public static IReadOnlyList<IPAddress>? OwnAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(unicast => unicast.Address)
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The networks of the PC's virtual adapters: WSL 2, Hyper-V, Docker, VirtualBox, VMware. A distribution or a virtual
    /// machine reaches the service from such a network, with an address the PC itself does not hold. A VPN such as
    /// Tailscale is not one: the devices behind it are other devices.
    /// </summary>
    public static IReadOnlyList<VirtualNetwork> VirtualNetworks()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => VirtualAdapter().IsMatch(adapter.Name) || VirtualAdapter().IsMatch(adapter.Description))
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(unicast => new VirtualNetwork(Plain(unicast.Address), unicast.PrefixLength))
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static IPAddress Plain(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    [GeneratedRegex(@"Hyper-V|vEthernet|\bWSL\b|VirtualBox|VMware|Docker|\bContainer", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualAdapter();
}
