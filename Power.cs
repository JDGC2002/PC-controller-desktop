using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;

internal sealed record WakeTarget(
    [property: JsonPropertyName("mac")] string Mac,
    [property: JsonPropertyName("broadcast")] string Broadcast)
{
    public static WakeTarget? ForAddress(IPAddress? address)
    {
        if (address is null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return null;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)) continue;
            var mac = nic.GetPhysicalAddress().GetAddressBytes();
            if (mac.Length != 6 || mac.All(value => value == 0)) continue;
            foreach (var entry in nic.GetIPProperties().UnicastAddresses)
            {
                if (!entry.Address.Equals(address)) continue;
                var ip = address.GetAddressBytes();
                var mask = entry.IPv4Mask.GetAddressBytes();
                if (mask.Sum(b => System.Numerics.BitOperations.PopCount(b)) >= 31) return null;
                var broadcast = new IPAddress(ip.Select((value, index) => (byte)(value | ~mask[index])).ToArray());
                return new WakeTarget(Convert.ToHexString(mac), broadcast.ToString());
            }
        }
        return null;
    }
}

internal static class WindowsPower
{
    public static async Task<bool> RunAsync(string action, CancellationToken cancellation)
    {
        if (action == "sleep")
            return await Task.Run(() => Application.SetSuspendState(PowerState.Suspend, false, false), cancellation);
        if (action is not ("shutdown" or "restart")) return false;
        var executable = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(action == "shutdown" ? "/s" : "/r");
        start.ArgumentList.Add("/t");
        start.ArgumentList.Add("0");
        try
        {
            using var process = Process.Start(start);
            if (process is null) return false;
            await process.WaitForExitAsync(cancellation);
            return process.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }
}
