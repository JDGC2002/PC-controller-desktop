using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

internal sealed record AccessNetwork(int Port, AccessNetwork.SelectedAddress? Lan, AccessNetwork.SelectedAddress? Vpn, bool StartInTray,
    bool Loopback, string[] LaunchArguments)
{
    internal sealed record SelectedAddress(string AdapterId, int Index, IPAddress Address, IPAddress Mask)
    {
        public bool IsCurrent()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                    adapter.Id == AdapterId && adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.Equals(Address) && entry.IPv4Mask.Equals(Mask)));
            }
            catch (Exception error) when (error is NetworkInformationException or SocketException)
            {
                return false;
            }
        }

        public bool Contains(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            var local = Address.GetAddressBytes();
            var mask = Mask.GetAddressBytes();
            return bytes.Length == 4 && bytes.Select((value, index) =>
                (value & mask[index]) == (local[index] & mask[index])).All(match => match);
        }

        public bool HasReturnRoute(IPAddress remote) =>
            GetBestInterface(BitConverter.ToUInt32(remote.GetAddressBytes()), out var index) == 0 && index == Index;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterface(uint destinationAddress, out uint bestInterfaceIndex);

    public string? Classify(IPAddress? local, IPAddress? remote)
        => Classify(local, remote, static (route, source) => route.IsCurrent() && route.HasReturnRoute(source));

    internal string? Classify(IPAddress? local, IPAddress? remote, Func<SelectedAddress, IPAddress, bool> matchesAdapter)
    {
        if (local is null || remote is null) return null;
        if (Loopback && IPAddress.IsLoopback(local) && IPAddress.IsLoopback(remote)) return "lan";
        if (Lan is not null && Lan.Address.Equals(local) && IsHome(remote) && Lan.Contains(remote) &&
            matchesAdapter(Lan, remote))
            return "lan";
        if (Vpn is not null && Vpn.Address.Equals(local) && IsPrivateVpn(remote) &&
            matchesAdapter(Vpn, remote))
            return "vpn";
        return null;
    }

    public static AccessNetwork Parse(string[] args, AccessSelection? selection = null, bool resolveAddresses = true)
    {
        var port = 45873;
        IPAddress? lan = null;
        IPAddress? vpn = null;
        var tray = false;
        var loopback = false;
        var used = new HashSet<string>();
        for (var index = 0; index < args.Length; index++)
        {
            var option = args[index];
            if (!used.Add(option)) throw new ArgumentException($"Opción repetida: {option}");
            if (option == "--tray") { tray = true; continue; }
            if (option == "--loopback") { loopback = true; continue; }
            if (++index == args.Length) throw new ArgumentException($"Falta un valor para {option}.");
            var value = args[index];
            switch (option)
            {
                case "--port" when int.TryParse(value, out var parsedPort) && parsedPort is >= 1024 and <= 65535:
                    port = parsedPort;
                    break;
                case "--lan" when IPAddress.TryParse(value, out var lanAddress) && IsHome(lanAddress):
                    lan = lanAddress;
                    break;
                case "--vpn" when IPAddress.TryParse(value, out var vpnAddress) && IsPrivateVpn(vpnAddress):
                    vpn = vpnAddress;
                    break;
                default:
                    throw new ArgumentException($"Opción o valor inválido: {option} {value}.");
            }
        }

        var arguments = args.Where(arg => arg != "--tray").ToArray();
        if (!resolveAddresses) return new AccessNetwork(port, null, null, tray, loopback, arguments);
        var adapters = Addresses();
        var home = adapters.Where(item => item.Lan).ToArray();
        var auto = home.Where(item => item.Default).ToArray();
        if (auto.Length == 0) auto = home;
        var lanRoute = lan is not null ? Unique(home.Where(item => item.Route.Address.Equals(lan))) :
            selection?.LanAdapterId is { } lanId ? Unique(home.Where(item => item.Route.AdapterId == lanId)) : Unique(auto);
        var privateAdapters = adapters.Where(item => item.Vpn);
        var vpnRoute = vpn is not null ? Unique(privateAdapters.Where(item => item.Route.Address.Equals(vpn))) :
            selection?.VpnAdapterId is { } vpnId ? Unique(privateAdapters.Where(item => item.Route.AdapterId == vpnId)) : null;
        return new AccessNetwork(port, lanRoute, vpnRoute, tray, loopback, arguments);
    }

    private static SelectedAddress? Unique(IEnumerable<AddressChoice> choices) =>
        choices.Select(item => item.Route).Distinct().Take(2).ToArray() switch { [var single] => single, _ => null };

    internal sealed record AddressChoice(string Name, SelectedAddress Route, bool Lan, bool Vpn, bool Default);

    internal static AddressChoice[] Addresses()
    {
        var addresses = new List<AddressChoice>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
                var properties = adapter.GetIPProperties();
                if (properties.GetIPv4Properties() is not { } ipv4) continue;
                var hasGateway = properties.GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any));
                var localAdapter = adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
                    NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT;
                foreach (var entry in properties.UnicastAddresses)
                {
                    if (entry.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var lan = localAdapter && IsHome(entry.Address);
                    var vpn = IsPrivateVpn(entry.Address);
                    if (!lan && !vpn) continue;
                    addresses.Add(new AddressChoice(adapter.Name,
                        new SelectedAddress(adapter.Id, ipv4.Index, entry.Address, entry.IPv4Mask), lan, vpn, hasGateway));
                }
            }
            catch (Exception error) when (error is NetworkInformationException or SocketException)
            {
                // Skip an adapter that disappeared during the enumeration.
            }
        }
        return addresses.ToArray();
    }

    private static bool IsHome(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    private static bool IsPrivateVpn(IPAddress address) => address.GetAddressBytes() is [100, >= 64 and <= 127, _, _];
}

internal sealed record AccessSelection(string? LanAdapterId = null, string? VpnAdapterId = null)
{
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCController", "network.json");

    public static AccessSelection Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return System.Text.Json.JsonSerializer.Deserialize<AccessSelection>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // A missing or invalid selection leaves private access disabled.
        }
        return new();
    }

    public void Save()
    {
        File.WriteAllText(FilePath + ".tmp", System.Text.Json.JsonSerializer.Serialize(this));
        File.Move(FilePath + ".tmp", FilePath, overwrite: true);
    }
}
