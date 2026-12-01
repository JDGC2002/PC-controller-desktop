using System.Net;
using System.Net.Sockets;
using Makaretu.Dns;
using Microsoft.AspNetCore.Server.Kestrel.Core;

internal sealed class NetworkHost(PairingStore store, ControllerWindow window) : IDisposable
{
    private AccessNetwork? current;
    private ControllerServer? server;
    private WebApplication? app;
    private MulticastService? multicast;
    private ServiceDiscovery? discovery;
    private bool discovered;
    public bool HasActiveController => server?.HasActiveController == true;

    public void Update(AccessNetwork network, bool refreshStatus = false)
    {
        if (current is not null && current.Lan == network.Lan && current.Vpn == network.Vpn &&
            (app is not null || network is { Lan: null, Vpn: null, Loopback: false }))
        {
            if (refreshStatus) window.UpdateNetwork(network, app is not null, discovered);
            return;
        }
        Dispose();
        current = network;
        var addresses = new List<IPAddress>();
        if (network.Lan is { } lan) addresses.Add(lan.Address);
        if (network.Vpn is { } vpn) addresses.Add(vpn.Address);
        if (network.Loopback) addresses.Add(IPAddress.Loopback);
        if (addresses.Count == 0)
        {
            window.UpdateNetwork(network, listening: false, discovered: false);
            return;
        }

        server = new ControllerServer(store, window, network);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxConcurrentConnections = 24;
            foreach (var address in addresses)
                options.Listen(address, network.Port, listener =>
                {
                    listener.Protocols = HttpProtocols.Http1;
                    listener.UseHttps(store.Certificate);
                });
        });
        app = builder.Build();
        app.UseWebSockets();
        app.Map("/control", server.ConnectAsync);
        app.Map("/preview", server.PreviewAsync);
        try { app.StartAsync().GetAwaiter().GetResult(); }
        catch (IOException)
        {
            Dispose();
            window.UpdateNetwork(network, listening: false, discovered: false);
            return;
        }
        if (network.Lan is { } home && network.Port == 45873)
        {
            try
            {
                multicast = new MulticastService(adapters => adapters.Where(adapter => adapter.Id == home.AdapterId))
                {
                    UseIpv6 = false
                };
                discovery = new ServiceDiscovery(multicast);
                multicast.Start();
                discovery.Advertise(new ServiceProfile(Environment.MachineName, "_pccontroller._tcp",
                    (ushort)network.Port, [home.Address]));
                discovered = true;
            }
            catch (SocketException)
            {
                // Manual LAN access is still available.
                discovery?.Dispose();
                multicast?.Dispose();
                discovery = null;
                multicast = null;
            }
        }
        window.UpdateNetwork(network, listening: true, discovered: discovered);
    }

    public void Dispose()
    {
        try { discovery?.Unadvertise(); }
        catch (SocketException) { }
        discovery?.Dispose();
        multicast?.Dispose();
        discovery = null;
        multicast = null;
        discovered = false;
        server?.Stop();
        server = null;
        if (app is null) return;
        app.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        app = null;
    }
}
