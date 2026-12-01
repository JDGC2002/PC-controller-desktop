using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

var directory = Directory.CreateTempSubdirectory("pc-controller-tests-").FullName;
try
{
    TestDevices(directory);
    await TestDownloadsAsync(directory);
    await TestNetworkChangesAsync(directory);
    Console.WriteLine("Vinculación, catálogo, integridad del instalador y recuperación del servidor verificados.");
}
finally { Directory.Delete(directory, recursive: true); }

static void TestDevices(string directory)
{
    var old1 = PairingStore.Hash("legacy-1");
    var old2 = PairingStore.Hash("legacy-2");
    File.WriteAllText(Path.Combine(directory, "devices.json"), JsonSerializer.Serialize(new[]
    {
        new { Name = "Android · PC Controller", TokenHash = old1, ShareScreen = true },
        new { Name = "Android · PC Controller", TokenHash = old2, ShareScreen = false },
    }));

    var store = new PairingStore(directory);
    var phone = new string('A', 32);
    store.RecordConnection(old1, phone);
    store.RecordConnection(old2, phone);
    store.SetAlias(old1, " Mi celular ");
    store.CompletePairing("Android · PC Controller", "replacement", phone);
    var persisted = new PairingStore(directory);
    var paired = persisted.Devices.Single(device => device.InstallationId == phone);
    Require(persisted.Devices.Length == 2 && !persisted.Contains(old1) && persisted.Contains(old2),
        "Re-pairing must replace only the identified credential.");
    Require(paired.DisplayName == "Mi celular" && paired.ShareScreen, "Alias and permission must survive.");
    persisted.RecordConnection(paired.TokenHash, phone);
    Require(persisted.Devices.Single(device => device.TokenHash == paired.TokenHash).LastSeen is not null,
        "The last successful authentication must identify the active link.");
    persisted.CompletePairing("Android · PC Controller", "another-phone", new string('B', 32));
    Require(persisted.Devices.Length == 3, "Identical phone names must remain independent.");
    persisted.SetAlias(paired.TokenHash, " ");
    Require(persisted.Devices.Single(device => device.TokenHash == paired.TokenHash).DisplayName == paired.Name,
        "An empty alias must restore the original name.");
}

static async Task TestDownloadsAsync(string directory)
{
    var bytes = new byte[] { 77, 90, 2, 6, 0 };
    var hash = Convert.ToHexString(SHA256.HashData(bytes));
    using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        version = "0.6.1", size = bytes.Length, sha256 = hash, notes = "Prueba", installer = true,
    }));
    var release = DesktopRelease.Parse(json.RootElement);
    Require(release.IsInstaller && release.Version == new Version(0, 6, 1, 0), "Installer catalog must parse.");
    var target = Path.Combine(directory, "setup.exe");
    using var client = new HttpClient(new PackageResponse(bytes));
    await DesktopRelease.DownloadAsync(client, new Uri("https://example.test"), release, target, CancellationToken.None);
    Require(File.ReadAllBytes(target).SequenceEqual(bytes), "Verified package was not staged.");
    try
    {
        await DesktopRelease.DownloadAsync(client, new Uri("https://example.test"),
            release with { Sha256 = new string('0', 64) }, target, CancellationToken.None);
        throw new InvalidOperationException("A package with the wrong hash was accepted.");
    }
    catch (IOException) { }
    Require(File.ReadAllBytes(target).SequenceEqual(bytes), "A failed download must preserve the verified package.");
    Require(Directory.GetFiles(directory, "*.part").Length == 0, "Partial updates must be removed.");
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task TestNetworkChangesAsync(string directory)
{
    var store = new PairingStore(directory);
    // This fixture closes the socket before authentication, so it never calls the desktop window.
    using var host = new NetworkHost(store, null!);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    using var reserved = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    reserved.Start();
    var port = ((IPEndPoint)reserved.LocalEndpoint).Port;
    var local = new AccessNetwork(port, null, null, false, true, []);
    Require(host.Update(local) is { Listening: false }, "Binding to an occupied port must remain recoverable.");
    reserved.Stop();
    Require(host.Update(local) is { Listening: true }, "The host must retry a failed bind on the same address.");
    Require(host.Update(local) is null, "Polling an unchanged network must keep the listener.");
    using var socket = new ClientWebSocket();
    var fingerprint = store.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
    socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;
    await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/control"), timeout.Token);
    var receive = socket.ReceiveAsync(new byte[128].AsMemory(), timeout.Token).AsTask();
    var stopped = await Task.Run(() => host.Update(local with { Loopback = false }), timeout.Token);
    Require(stopped is { Listening: false }, "The previous listener must stop when its address disappears.");
    try
    {
        Require((await receive).MessageType == WebSocketMessageType.Close, "The old socket must close.");
    }
    catch (WebSocketException) { }
    Require(host.Update(local) is { Listening: true }, "The host must recover when the address returns.");
}

sealed class PackageResponse(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
}
