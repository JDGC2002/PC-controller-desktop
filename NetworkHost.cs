using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Makaretu.Dns;
using Microsoft.AspNetCore.Server.Kestrel.Core;

internal sealed class NetworkHost(PairingStore store, ControllerWindow window) : IDisposable
{
    internal sealed record Status(AccessNetwork Network, bool Listening, bool Discovered);

    private AccessNetwork? current;
    private ControllerServer? server;
    private WebApplication? app;
    private MulticastService? multicast;
    private ServiceDiscovery? discovery;
    public bool HasActiveController => Volatile.Read(ref server)?.HasActiveController == true;

    // Run host changes sequentially on the network worker, away from the WinForms thread.
    public Status? Update(AccessNetwork network, bool refreshStatus = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (current is not null && current.Lan == network.Lan && current.Vpn == network.Vpn &&
            current.Port == network.Port && current.Loopback == network.Loopback &&
            (app is not null || network is { Lan: null, Vpn: null, Loopback: false }))
        {
            var recovered = app is not null && discovery is null && TryAdvertise(network);
            return refreshStatus || recovered ? new Status(network, app is not null, discovery is not null) : null;
        }
        Dispose();
        cancellation.ThrowIfCancellationRequested();
        current = network;
        var addresses = new List<IPAddress>();
        if (network.Lan is { } lan) addresses.Add(lan.Address);
        if (network.Vpn is { } vpn) addresses.Add(vpn.Address);
        if (network.Loopback) addresses.Add(IPAddress.Loopback);
        if (addresses.Count == 0) return new Status(network, Listening: false, Discovered: false);

        var controller = new ControllerServer(store, window, network);
        Volatile.Write(ref server, controller);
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
        app.Map("/control", controller.ConnectAsync);
        app.Map("/preview", controller.PreviewAsync);
        app.Map("/monitor-audio", controller.MonitorAudioAsync);
        app.Map("/clipboard-image", controller.ClipboardImageAsync);
        try { app.StartAsync(cancellation).GetAwaiter().GetResult(); }
        catch (Exception error) when (IsNetworkFailure(error))
        {
            Dispose();
            return new Status(network, Listening: false, Discovered: false);
        }
        return new Status(network, Listening: true, Discovered: TryAdvertise(network));
    }

    private bool TryAdvertise(AccessNetwork network)
    {
        if (network.Lan is not { } home || network.Port != 45873) return false;
        try
        {
            multicast = new MulticastService(adapters => adapters.Where(adapter => adapter.Id == home.AdapterId))
            {
                UseIpv6 = false,
            };
            discovery = new ServiceDiscovery(multicast);
            multicast.Start();
            discovery.Advertise(new ServiceProfile(Environment.MachineName, "_pccontroller._tcp",
                (ushort)network.Port, [home.Address]));
            return true;
        }
        catch (Exception error) when (IsNetworkFailure(error))
        {
            // Keep the manual address available and retry discovery on the next refresh.
            StopDiscovery();
            return false;
        }
    }

    private void StopDiscovery()
    {
        IgnoreClosedNetwork(() => discovery?.Unadvertise());
        IgnoreClosedNetwork(() => discovery?.Dispose());
        IgnoreClosedNetwork(() => multicast?.Dispose());
        discovery = null;
        multicast = null;
    }

    public void Dispose()
    {
        server?.Stop();
        StopDiscovery();
        var previous = app;
        app = null;
        try
        {
            if (previous is null) return;
            try { previous.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
            catch (Exception error) when (IsNetworkFailure(error) || error is OperationCanceledException) { }
            finally { IgnoreClosedNetwork(() => previous.DisposeAsync().AsTask().GetAwaiter().GetResult()); }
        }
        finally { Volatile.Write(ref server, null); }
    }

    private static bool IsNetworkFailure(Exception error) => error is IOException or SocketException or NetworkInformationException;

    private static void IgnoreClosedNetwork(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsNetworkFailure(error) || error is ObjectDisposedException) { }
    }
}
