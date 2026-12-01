using System.Net;

var lan = new AccessNetwork.SelectedAddress("Ethernet", 1, IPAddress.Parse("192.168.1.5"), IPAddress.Parse("255.255.255.0"));
var vpn = new AccessNetwork.SelectedAddress("Tailscale", 2, IPAddress.Parse("100.75.1.5"), IPAddress.Parse("255.255.255.255"));
var network = new AccessNetwork(45873, lan, vpn, false, false, []);
Check(network, "192.168.1.5", "192.168.1.8", lan, "lan");
Check(network, "192.168.1.5", "192.168.2.8", lan, null);
Check(network, "192.168.1.5", "192.168.1.8", vpn, null);
Check(network, "192.168.1.5", "100.75.1.8", vpn, null);
Check(network, "100.75.1.5", "100.75.1.8", vpn, "vpn");
Check(network, "100.75.1.5", "100.75.1.8", lan, null);
Check(network, "100.75.1.5", "192.168.1.8", vpn, null);
Check(network, "100.75.1.5", "100.128.1.8", vpn, null);
Check(network with { Vpn = null }, "100.75.1.5", "100.75.1.8", vpn, null);
Check(network, "127.0.0.1", "127.0.0.1", null, null);
Check(network with { Loopback = true }, "127.0.0.1", "127.0.0.1", null, "lan");
Check(network with { Loopback = true }, "127.0.0.1", "192.168.1.8", null, null);
Console.WriteLine("12 comprobaciones de política de red correctas.");

static void Check(AccessNetwork network, string local, string remote, AccessNetwork.SelectedAddress? actualAdapter, string? expected)
{
    var result = network.Classify(IPAddress.Parse(local), IPAddress.Parse(remote), (route, _) => route == actualAdapter);
    if (result != expected)
        throw new Exception($"Ruta {remote} a {local} por {actualAdapter?.AdapterId}: esperada {expected ?? "denegada"}, obtenida {result ?? "denegada"}.");
}
