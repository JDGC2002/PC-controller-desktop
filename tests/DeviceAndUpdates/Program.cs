using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

if (args is ["--display-guardian"])
{
    DisplayRestoration.Guard();
    return;
}
if (args is ["--exercise-display-owner", var testSource])
{
    var original = DisplayConfiguration.Current() ?? throw new InvalidOperationException("Displays unavailable.");
    var index = original.FindSource(testSource);
    var proposal = index < 0 ? null : original.Propose(index, 16.0 / 9);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var trial = proposal is null ? null : await DisplayRestoration.StartAsync(Guid.NewGuid().ToString("N"),
        original, proposal, deadline.Token);
    if (trial is null) Environment.Exit(1);
    trial!.Confirm();
    // Exit the isolated owner without disposing the trial or signalling a stop.
    Environment.Exit(0);
}

var directory = Directory.CreateTempSubdirectory("pc-controller-tests-").FullName;
try
{
    TestDevices(directory);
    await TestDownloadsAsync(directory);
    await TestNetworkChangesAsync(directory);
    TestMonitorGeometry();
    var desktop = new Rectangle(-5120, -120, 5120, 1440);
    var crop = ScreenPreview.RegionBounds(desktop, Rectangle.FromLTRB(32768, 0, 65535, 65535));
    Require(crop == new Rectangle(-2560, -120, 2560, 1440), "The ultrawide crop must retain the secondary monitor origin.");
    Require(ScreenPreview.RegionBounds(desktop, new Rectangle(0, 0, 65535, 65535)) == desktop,
        "The full region must cover every pixel of the display.");
    var now = DateTime.UtcNow;
    Require(DisplayRestoration.HasLease(now.AddSeconds(-7), now), "Recent preview acknowledgements extend the lease.");
    Require(!DisplayRestoration.HasLease(now.AddSeconds(-8), now), "A silent disconnect expires the lease.");
    Require(!DisplayRestoration.HasLease(now.AddSeconds(30), now), "A wall-clock change must not prolong the lease.");
    if (args.Contains("--inspect-display") && DisplayConfiguration.Current() is { } configuration)
    {
        foreach (var source in configuration.Sources.Distinct())
        {
            var index = configuration.FindSource(source);
            var candidate = configuration.Propose(index, 16.0 / 9);
            Console.WriteLine($"{source}: {configuration.Describe(index)} → {candidate?.Describe(index) ?? "sin modo temporal validado"}");
        }
        Require(DisplayConfiguration.Current() is { } after && configuration.Matches(after),
            "Validating candidate modes must preserve the current display configuration.");
    }
    if (args.Contains("--inspect-thumbnails"))
    {
        Require(ScreenPreview.IsInteractive(), "Thumbnail verification requires an unlocked Windows session.");
        using var capture = new ScreenPreview();
        foreach (var display in ScreenPreview.Displays())
        {
            var jpeg = capture.Capture(display, Size.Empty, 144, 5 * 1024, 45);
            Require(jpeg is { Length: > 4 and <= 5120 } && jpeg[0] == 255 && jpeg[1] == 216,
                $"A bounded JPEG thumbnail is required for {display.Id}.");
            Console.WriteLine($"Miniatura {display.Id}: {jpeg!.Length} bytes");
        }
    }
    if (args.Contains("--exercise-display")) await TestDisplayRestorationAsync();
    if (args.Contains("--exercise-display-group")) await TestDisplayGroupAsync();
    TestClipboardImages();
    var mono = new NAudio.Wave.WaveFormat(48000, 16, 1);
    Require(MonitorPcm.Supports(mono) &&
        MonitorPcm.Convert(mono, new byte[] { 0, 64, 0, 192 }).SequenceEqual(
            new byte[] { 0, 64, 0, 64, 0, 192, 0, 192 }),
        "Mono audio must be duplicated into little-endian stereo PCM.");
    var floating = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    byte[] stereo = [.. BitConverter.GetBytes(.5f), .. BitConverter.GetBytes(-.5f)];
    Require(MonitorPcm.Supports(floating) &&
        MonitorPcm.Convert(floating, stereo).SequenceEqual(new byte[] { 0, 64, 0, 192 }),
        "Float loopback samples must convert to signed PCM.");
    if (args.Contains("--inspect-audio")) await TestMonitorAudioAsync();
    Console.WriteLine("Vinculación, catálogo, integridad del instalador, red, monitores y portapapeles verificados.");
}
finally { Directory.Delete(directory, recursive: true); }

static async Task TestDisplayGroupAsync()
{
    Require(ScreenPreview.IsInteractive(), "The group test requires an unlocked Windows session.");
    var original = DisplayConfiguration.Current() ?? throw new InvalidOperationException("No active monitor configuration.");
    var group = original.ProposeGroup(Enumerable.Range(0, original.Sources.Length), 16.0 / 9);
    Require(group.Count >= 2, "The group test needs at least two compatible monitors.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    using var restore = await DisplayRestoration.StartAsync(Guid.NewGuid().ToString("N"), original, group.Mode, timeout.Token)
        ?? throw new InvalidOperationException("Windows did not apply and verify the combination.");
    Require(DisplayConfiguration.Current() is { } adopted && group.Mode.MatchesProposal(adopted, multiple: true),
        "The group must match the validated modes while active.");
    restore.Confirm();
    restore.Dispose();
    while (DisplayConfiguration.Current() is not { } recovered || !original.Matches(recovered))
        await Task.Delay(100, timeout.Token);
    Console.WriteLine($"{group.Count} monitores adaptados y restaurados desde la misma configuración guardada.");
}

static async Task TestMonitorAudioAsync()
{
    using var capture = new NAudio.Wave.WasapiLoopbackCapture();
    var format = capture.WaveFormat;
    Require(MonitorPcm.Supports(format), "The current output format must be supported.");
    var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    capture.DataAvailable += (_, args) =>
    {
        var frame = MonitorPcm.Convert(format, args.Buffer.AsSpan(0, args.BytesRecorded));
        if (frame.Any(sample => sample != 0)) received.TrySetResult(frame.Length);
    };
    using var tone = new MemoryStream();
    using (var wave = new BinaryWriter(tone, System.Text.Encoding.ASCII, leaveOpen: true))
    {
        const int rate = 48000;
        wave.Write("RIFF"u8);
        wave.Write(36 + rate);
        wave.Write("WAVEfmt "u8);
        wave.Write(16);
        wave.Write((short)1);
        wave.Write((short)1);
        wave.Write(rate);
        wave.Write(rate * 2);
        wave.Write((short)2);
        wave.Write((short)16);
        wave.Write("data"u8);
        wave.Write(rate);
        for (int i = 0; i < rate / 2; i++) wave.Write((short)(350 * Math.Sin(2 * Math.PI * 440 * i / rate)));
    }
    tone.Position = 0;
    using var playback = new System.Media.SoundPlayer(tone);
    capture.StartRecording();
    try
    {
        await Task.Delay(120);
        playback.Play();
        var bytes = await received.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Console.WriteLine($"WASAPI loopback: {format.SampleRate} Hz, paquete estéreo de {bytes} bytes con señal.");
    }
    finally { capture.StopRecording(); }
}

static async Task TestDisplayRestorationAsync()
{
    Require(ScreenPreview.IsInteractive(), "The display test requires an unlocked Windows session.");
    var original = DisplayConfiguration.Current() ?? throw new InvalidOperationException("No active display configuration.");
    var proposals = ScreenPreview.Displays().Where(display => !display.Primary)
        .Select(display => original.FindSource(display.Id)).Where(index => index >= 0)
        .Select(index => (Index: index, Mode: original.Propose(index, 16.0 / 9)))
        .Where(proposal => proposal.Mode is not null).ToArray();
    Require(proposals.Length > 0, "A compatible secondary display is required.");
    var (index, proposed) = proposals[0];
    foreach (var silent in new[] { false, true })
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var trial = await DisplayRestoration.StartAsync(Guid.NewGuid().ToString("N"), original, proposed!, cancellation.Token)
            ?? throw new InvalidOperationException("The supervisor could not verify the applied mode.");
        Require(DisplayConfiguration.Current() is { } during && proposed!.MatchesProposal(during), "The proposed mode must be active.");
        Console.WriteLine($"{original.Describe(index)} → {proposed!.Describe(index)}");
        trial.Confirm();
        timer.Restart();
        if (!silent) trial.Dispose();
        while (timer.Elapsed < TimeSpan.FromSeconds(13))
        {
            if (DisplayConfiguration.Current() is { } current && original.Matches(current)) break;
            await Task.Delay(100);
        }
        Require(DisplayConfiguration.Current() is { } restored && original.Matches(restored), "The recorded configuration must return.");
        Console.WriteLine($"{(silent ? "Pérdida de pulso" : "Salida explícita")}: restaurado en {timer.Elapsed.TotalSeconds:0.0} s");
        await Task.Delay(500);
    }
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test entry unavailable.");
    var command = new System.Diagnostics.ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        command.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
    command.ArgumentList.Add("--exercise-display-owner");
    command.ArgumentList.Add(original.Sources[index]);
    using var owner = System.Diagnostics.Process.Start(command) ?? throw new InvalidOperationException("Test owner unavailable.");
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await owner.WaitForExitAsync(limit.Token);
    Require(owner.ExitCode == 0, "The isolated owner must apply the temporary resolution before terminating.");
    var recovery = System.Diagnostics.Stopwatch.StartNew();
    while (recovery.Elapsed < TimeSpan.FromSeconds(10))
    {
        if (DisplayConfiguration.Current() is { } current && original.Matches(current)) break;
        await Task.Delay(100, limit.Token);
    }
    Require(DisplayConfiguration.Current() is { } recovered && original.Matches(recovered),
        "The independent supervisor must recover the initial mode after the owner terminates.");
    Console.WriteLine($"Fin inesperado del proceso: restaurado en {recovery.Elapsed.TotalSeconds:0.0} s");
}

static void TestClipboardImages()
{
    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5mQAAAAASUVORK5CYII=");
    Require(ControllerServer.ValidClipboardPng(png), "A normal PNG header must be accepted.");
    Require(!ControllerServer.ValidClipboardPng(png.AsSpan(0, 30)), "Truncated headers must be rejected.");
    var oversized = png.ToArray();
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(16, 4), 4096);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(20, 4), 4096);
    Require(!ControllerServer.ValidClipboardPng(oversized), "The pixel limit must be checked before decoding.");
    png[0] = 0;
    Require(!ControllerServer.ValidClipboardPng(png), "Non-PNG input must be rejected.");
}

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
    Require(!store.CanShareOtherScreens(old1), "Previous links must only share the main screen.");
    store.SetOtherScreensPermission(old1, true);
    store.RecordConnection(old2, phone);
    store.SetAlias(old1, " Mi celular ");
    store.CompletePairing("Android · PC Controller", "replacement", phone);
    var persisted = new PairingStore(directory);
    var paired = persisted.Devices.Single(device => device.InstallationId == phone);
    Require(persisted.Devices.Length == 2 && !persisted.Contains(old1) && persisted.Contains(old2),
        "Re-pairing must replace only the identified credential.");
    Require(paired.DisplayName == "Mi celular" && paired.ShareScreen, "Alias and permission must survive.");
    Require(persisted.CanShareOtherScreens(paired.TokenHash), "Other screen permission must preserve the installation identity.");
    persisted.SetScreenPermission(paired.TokenHash, false);
    persisted.SetScreenPermission(paired.TokenHash, true);
    Require(!persisted.CanShareOtherScreens(paired.TokenHash), "Revoking the main screen must also revoke other screens.");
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

static void TestMonitorGeometry()
{
    Require(ScreenPreview.Fit(new Size(3840, 2160), 1600, new Size(720, 1280)) == new Size(720, 405),
        "The frame must fit the phone viewport without stretching.");
    Require(ScreenPreview.Fit(new Size(1080, 1920), 960, new Size(1300, 1000)) == new Size(540, 960),
        "The bandwidth limit must still constrain a portrait display.");
    Require(ScreenPreview.Fit(new Size(640, 360), 1600, new Size(1300, 1000)) == new Size(640, 360),
        "The capture must not upscale its source.");
    var other = new Rectangle(-1920, -160, 1920, 1080);
    Require(ScreenPreview.PointerPosition(other, 0, 0) == new Point(-1920, -160) &&
        ScreenPreview.PointerPosition(other, 65535, 65535) == new Point(-1, 919),
        "Pointer input must remain on the selected monitor even at negative coordinates.");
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
