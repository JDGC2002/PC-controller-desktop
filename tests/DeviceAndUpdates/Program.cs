using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

var directory = Directory.CreateTempSubdirectory("pc-controller-tests-").FullName;
try
{
    TestDevices(directory);
    await TestDownloadsAsync(directory);
    Console.WriteLine("Vinculación, alias, credenciales anteriores, catálogo e integridad del instalador verificados.");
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

sealed class PackageResponse(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
}
