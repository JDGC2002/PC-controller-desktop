using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

internal record PairedDevice(string Name, string TokenHash, bool ShareScreen = false,
    string? InstallationId = null, string? Alias = null, DateTimeOffset? LastSeen = null, bool ShareOtherScreens = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => Alias ?? Name;
}

internal sealed class PairingStore
{
    private readonly string file;
    private readonly object gate = new();
    private readonly List<PairedDevice> devices;
    public event Action? Changed;
    public X509Certificate2 Certificate { get; }
    public PairedDevice[] Devices { get { lock (gate) return devices.ToArray(); } }

    public PairingStore(string? directory = null)
    {
        var folder = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCController");
        Directory.CreateDirectory(folder);
        file = Path.Combine(folder, "devices.json");
        devices = File.Exists(file) ? JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(file)) ?? [] : [];
        var certificatePath = Path.Combine(folder, "identity.bin");
        if (File.Exists(certificatePath))
        {
            var pfx = ProtectedData.Unprotect(File.ReadAllBytes(certificatePath), null, DataProtectionScope.CurrentUser);
            Certificate = LoadIdentity(pfx);
        }
        else
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=PC Controller", key, HashAlgorithmName.SHA256);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
            var pfx = generated.Export(X509ContentType.Pfx);
            File.WriteAllBytes(certificatePath, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            Certificate = LoadIdentity(pfx);
        }
    }

    private static X509Certificate2 LoadIdentity(byte[] pfx)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null,
                X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public bool Contains(string hash) { lock (gate) return devices.Exists(device => device.TokenHash == hash); }
    public bool CanShareScreen(string hash) { lock (gate) return devices.Exists(device => device.TokenHash == hash && device.ShareScreen); }
    public bool CanShareOtherScreens(string hash) { lock (gate) return devices.Exists(device => device.TokenHash == hash && device.ShareScreen && device.ShareOtherScreens); }

    public void SetScreenPermission(string hash, bool allowed)
    {
        lock (gate) Persist(devices.Select(device => device.TokenHash == hash
            ? device with { ShareScreen = allowed, ShareOtherScreens = allowed && device.ShareOtherScreens } : device).ToArray());
        Changed?.Invoke();
    }

    public void SetOtherScreensPermission(string hash, bool allowed)
    {
        lock (gate) Persist(devices.Select(device => device.TokenHash == hash
            ? device with { ShareOtherScreens = allowed && device.ShareScreen } : device).ToArray());
        Changed?.Invoke();
    }

    public void CompletePairing(string name, string token, string? installationId)
    {
        lock (gate)
        {
            var previous = installationId is null ? null : devices.Find(device => device.InstallationId == installationId);
            var linked = new PairedDevice(name, Hash(token), previous?.ShareScreen == true, installationId, previous?.Alias,
                ShareOtherScreens: previous?.ShareOtherScreens == true);
            Persist([.. devices.Where(device => installationId is null || device.InstallationId != installationId), linked]);
        }
        Changed?.Invoke();
    }

    public void SetAlias(string hash, string alias)
    {
        alias = alias.Trim();
        if (alias.Length > 48 || alias.Any(char.IsControl)) throw new ArgumentException("Alias inválido.");
        lock (gate) Persist(devices.Select(device => device.TokenHash == hash
            ? device with { Alias = alias.Length == 0 ? null : alias } : device).ToArray());
        Changed?.Invoke();
    }

    public void RecordConnection(string hash, string? installationId)
    {
        lock (gate)
        {
            var index = devices.FindIndex(device => device.TokenHash == hash);
            if (index < 0) return;
            var current = devices[index];
            var identity = current.InstallationId;
            if (identity is null && installationId is not null && !devices.Exists(device => device.InstallationId == installationId))
                identity = installationId;
            var now = DateTimeOffset.UtcNow;
            if (identity == current.InstallationId && current.LastSeen is { } last && now >= last && now - last < TimeSpan.FromMinutes(1))
                return;
            var updated = devices.ToArray();
            updated[index] = current with { InstallationId = identity, LastSeen = now };
            try { Persist(updated); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        }
        Changed?.Invoke();
    }

    public void Revoke(string hash)
    {
        lock (gate) Persist(devices.Where(device => device.TokenHash != hash).ToArray());
        Changed?.Invoke();
    }

    private void Persist(PairedDevice[] updated)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(updated));
        File.Move(file + ".tmp", file, overwrite: true);
        devices.Clear();
        devices.AddRange(updated);
    }
}

internal sealed partial class ControllerServer(PairingStore store, ControllerWindow window, AccessNetwork network)
{
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim controller = new(1, 1);
    private readonly ConcurrentDictionary<string, long> lastPair = new();

    public void Stop() => stopping.Cancel();

    public async Task ConnectAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || context.Request.Path != "/control")
        {
            context.Response.StatusCode = 404;
            return;
        }
        var route = network.Classify(context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress);
        if (route is null)
        {
            context.Response.StatusCode = 403;
            return;
        }
        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping.Token);
        session.CancelAfter(TimeSpan.FromSeconds(8));
        var cancellation = session.Token;
        var held = new HashSet<string>();
        string? hash = null;
        var hasControl = false;
        void CheckRevocation()
        {
            if (hash is not null && !store.Contains(hash))
            {
                try { session.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        try
        {
            using var first = await ReadAsync(ws, cancellation);
            var data = first.RootElement;
            if (data.GetProperty("v").GetInt32() != 1) return;
            switch (data.GetProperty("type").GetString())
            {
                case "pair.request":
                    if (route != "lan")
                    {
                        await SendAsync(ws, new { type = "pair.denied", reason = "Vincula el celular en la red local del PC." }, cancellation);
                        return;
                    }
                    session.CancelAfter(TimeSpan.FromSeconds(65));
                    await PairAsync(ws, data, context.Connection.RemoteIpAddress?.ToString() ?? "local", cancellation);
                    return;
                case "auth":
                    var token = data.GetProperty("token").GetString();
                    if (token?.Length == 64) hash = PairingStore.Hash(token);
                    break;
            }
            if (hash is null || !store.Contains(hash))
            {
                await SendAsync(ws, new { type = "auth.denied" }, cancellation);
                return;
            }
            hasControl = await controller.WaitAsync(TimeSpan.FromSeconds(2), cancellation);
            if (!hasControl)
            {
                await SendAsync(ws, new { type = "busy" }, cancellation);
                return;
            }
            store.Changed += CheckRevocation;
            CheckRevocation();
            store.RecordConnection(hash, ReadInstallationId(data));
            var wake = route == "lan" ? WakeTarget.ForAddress(context.Connection.LocalIpAddress) : null;
            var powerEnabled = window.PowerEnabled;
            var images = new ClipboardSession(hash, context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress,
                route, cancellation);
            Volatile.Write(ref clipboardSession, images);
            await SendAsync(ws, new { type = "ready", wake, route, capabilities = new { power = true,
                privateRoutes = true, preview = true, monitor = true, enhancedMonitor = true, monitorRegion = true,
                displayAdapt = true, displayAdaptAcrossMonitors = true,
                monitorThumbnails = true, monitorThumbnailBatch = true, monitorAudio = true,
                liveMonitorSelection = true },
                clipboardImageKey = images.Key, powerEnabled }, cancellation);
            PowerConfirmation? power = null;
            while (!cancellation.IsCancellationRequested)
            {
                session.CancelAfter(TimeSpan.FromSeconds(10));
                using var action = await ReadAsync(ws, cancellation);
                cancellation.ThrowIfCancellationRequested();
                var payload = action.RootElement;
                switch (payload.GetProperty("type").GetString())
                {
                    case "ping":
                        if (network.Classify(context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress) != route) return;
                        if (powerEnabled != window.PowerEnabled)
                        {
                            powerEnabled = window.PowerEnabled;
                            await SendAsync(ws, new { type = "power.state", powerEnabled }, cancellation);
                        }
                        await SendAsync(ws, new { type = "pong" }, cancellation);
                        break;
                    case "clipboard.read":
                    case "clipboard.write":
                        await ClipboardAsync(ws, payload, cancellation);
                        break;
                    case "preview.start":
                        await StartPreviewAsync(ws, context, route, hash, payload, cancellation);
                        break;
                    case "preview.stop":
                        StopPreview();
                        break;
                    case "preview.select":
                        await SelectPreviewDisplayAsync(ws, context, payload, cancellation);
                        break;
                    case "preview.viewport":
                        ApplyPreviewViewport(context, payload);
                        break;
                    case "preview.thumbnail":
                        await SendMonitorThumbnailAsync(ws, context, payload, cancellation);
                        break;
                    case "audio.start":
                        await OfferMonitorAudioAsync(ws, context, payload, cancellation);
                        break;
                    case "preview.region":
                        ApplyPreviewRegion(context, payload);
                        break;
                    case "display.adapt":
                        await HandleDisplayAdaptationAsync(ws, context, payload, cancellation);
                        break;
                    case "monitor.pointer":
                        ApplyMonitorPointer(context, payload);
                        break;
                    case "power.prepare":
                        var actionName = payload.GetProperty("action").GetString();
                        var permission = window.PowerState;
                        power = (permission & 1) != 0 && actionName is "shutdown" or "restart" or "sleep"
                            ? new PowerConfirmation(actionName, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                                Environment.TickCount64 + 15_000, permission)
                            : null;
                        if (power is null)
                            await SendAsync(ws, new { type = "notice", message = "Activa los controles de energía en la app de Windows." }, cancellation);
                        else
                            await SendAsync(ws, new { type = "power.challenge", action = power.Action, nonce = power.Nonce }, cancellation);
                        break;
                    case "power.confirm":
                        var requested = power;
                        power = null;
                        if (requested is null || requested.Permission != window.PowerState ||
                            Environment.TickCount64 > requested.Expires
                            || payload.GetProperty("nonce").GetString() != requested.Nonce)
                        {
                            await SendAsync(ws, new { type = "notice", message = "La confirmación ya no es válida." }, cancellation);
                            break;
                        }
                        await SendAsync(ws, new { type = "notice", message = "Solicitud de energía enviada a Windows." }, cancellation);
                        if (!await WindowsPower.RunAsync(requested.Action, cancellation))
                            await SendAsync(ws, new { type = "notice", message = "Windows no pudo ejecutar la acción de energía." }, cancellation);
                        break;
                    case "power.cancel":
                        power = null;
                        break;
                    default:
                        WindowsInput.Apply(payload, held);
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or WebSocketException
            or JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Transport closure and malformed input both end the session.
        }
        finally
        {
            store.Changed -= CheckRevocation;
            if (hasControl)
            {
                Volatile.Write(ref clipboardSession, null);
                session.Cancel();
                StopPreview();
                foreach (var button in held) WindowsInput.Button(button, false);
                controller.Release();
            }
        }
    }

    private sealed record PowerConfirmation(string Action, string Nonce, long Expires, long Permission);

    private async Task ClipboardAsync(WebSocket ws, JsonElement payload, CancellationToken cancellation)
    {
        try
        {
            if (payload.GetProperty("type").GetString() == "clipboard.read")
            {
                var value = await window.InvokeAsync(() => Clipboard.GetText(), cancellation);
                if (value.Length is > 0 and <= 1024)
                    await SendAsync(ws, new { type = "clipboard.text", text = value }, cancellation);
                else
                    await SendAsync(ws, new { type = "notice", message = "El PC no tiene texto copiable de hasta 1024 caracteres." }, cancellation);
                return;
            }
            var text = payload.GetProperty("text").GetString();
            if (text is null || text.Length is < 1 or > 1024) return;
            await window.InvokeAsync(() => Clipboard.SetText(text), cancellation);
            await SendAsync(ws, new { type = "notice", message = "Texto copiado al portapapeles del PC." }, cancellation);
        }
        catch (ExternalException)
        {
            await SendAsync(ws, new { type = "notice", message = "El portapapeles del PC está ocupado. Intenta de nuevo." }, cancellation);
        }
    }

    private async Task PairAsync(WebSocket ws, JsonElement data, string address, CancellationToken cancellation)
    {
        var now = Environment.TickCount64;
        foreach (var entry in lastPair)
            if (now - entry.Value > 60_000) lastPair.TryRemove(entry);
        if (lastPair.Count >= 128 || !lastPair.TryAdd(address, now))
        {
            await SendAsync(ws, new { type = "pair.denied", reason = "Espera un minuto para volver a intentar." }, cancellation);
            return;
        }
        var name = data.GetProperty("name").GetString() ?? "";
        if (name.Length is < 1 or > 40 || name.Any(char.IsControl)) return;
        var clientNonce = Convert.FromHexString(data.GetProperty("nonce").GetString() ?? "");
        if (clientNonce.Length != 32) return;
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        var fingerprint = SHA256.HashData(store.Certificate.RawData);
        var codeBytes = SHA256.HashData([.. fingerprint, .. clientNonce, .. serverNonce]);
        var digits = Convert.ToHexString(codeBytes.AsSpan(0, 8));
        var code = string.Join(" ", Enumerable.Range(0, 4).Select(i => digits.Substring(i * 4, 4)));
        await SendAsync(ws, new { type = "pair.pending", nonce = Convert.ToHexString(serverNonce) }, cancellation);
        using var approval = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        approval.CancelAfter(TimeSpan.FromSeconds(60));
        var decision = window.ApproveAsync(name, code, approval.Token);
        var prematureMessage = ReadAsync(ws, approval.Token);
        if (await Task.WhenAny(decision, prematureMessage) != decision)
        {
            approval.Cancel();
            try { await decision; } catch (OperationCanceledException) { }
            using var unexpected = await prematureMessage;
            return;
        }
        if (!await decision)
        {
            await SendAsync(ws, new { type = "pair.denied" }, cancellation);
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Pairing declined", cancellation);
            return;
        }

        approval.CancelAfter(TimeSpan.FromSeconds(8));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await SendAsync(ws, new { type = "pair.accepted", token }, cancellation);
        using var receipt = await prematureMessage;
        if (receipt.RootElement.GetProperty("type").GetString() != "pair.received") return;
        store.CompletePairing(name, token, ReadInstallationId(data));
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Pairing complete", cancellation);
    }

    private static string? ReadInstallationId(JsonElement data) =>
        data.TryGetProperty("installationId", out var field) && field.ValueKind == JsonValueKind.String &&
        field.GetString() is { Length: 32 } id && id.All(Uri.IsHexDigit) ? id.ToUpperInvariant() : null;

    public bool HasActiveController => controller.CurrentCount == 0;

    private static async Task<JsonDocument> ReadAsync(WebSocket ws, CancellationToken cancellation)
    {
        var buffer = new byte[8192];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var result = await ws.ReceiveAsync(buffer.AsMemory(offset), cancellation);
            if (result.MessageType != WebSocketMessageType.Text) throw new IOException("Expected text frame.");
            offset += result.Count;
            if (result.EndOfMessage) return JsonDocument.Parse(buffer.AsMemory(0, offset));
        }
        throw new IOException("Message too large.");
    }

    private static async Task SendAsync(WebSocket ws, object message, CancellationToken cancellation) =>
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, cancellation);
}

internal static class WindowsInput
{
    public static void Apply(JsonElement payload, HashSet<string> held)
    {
        int Number(string key, int limit) => Math.Clamp(payload.GetProperty(key).GetInt32(), -limit, limit);
        switch (payload.GetProperty("type").GetString())
        {
            case "pointer.move": Mouse(1, Number("dx", 250), Number("dy", 250)); break;
            case "pointer.scroll": Scroll(Number("delta", 600)); break;
            case "pointer.button":
                var button = payload.GetProperty("button").GetString();
                if (button is not ("left" or "right")) return;
                var phase = payload.GetProperty("phase").GetString();
                if (phase == "click" && !held.Contains(button)) { Button(button, true); Button(button, false); }
                else if (phase == "down" && held.Add(button)) Button(button, true);
                else if (phase == "up" && held.Remove(button)) Button(button, false);
                break;
            case "text.commit":
                var value = payload.GetProperty("text").GetString();
                if (value is null || value.Length > 512) return;
                foreach (var character in value)
                {
                    if (character == '\n') Key(0x0D);
                    else if (!char.IsControl(character)) { Keyboard(0, character, 4); Keyboard(0, character, 6); }
                }
                break;
            case "key":
                var key = payload.GetProperty("key").GetString() switch
                {
                    "enter" => 0x0D, "tab" => 0x09, "escape" => 0x1B, "backspace" => 0x08,
                    "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28, _ => 0
                };
                if (key != 0) Key((ushort)key);
                break;
            case "media":
                var media = payload.GetProperty("action").GetString() switch
                {
                    "volumeUp" => 0xAF, "volumeDown" => 0xAE, "mute" => 0xAD,
                    "playPause" => 0xB3, "previous" => 0xB1, "next" => 0xB0, _ => 0
                };
                if (media != 0) Key((ushort)media);
                break;
            case "shortcut":
                switch (payload.GetProperty("action").GetString())
                {
                    case "browserBack": Key(0xA6); break;
                    case "browserForward": Key(0xA7); break;
                    case "browserReload": Key(0xA8); break;
                    case "newTab": Chord(0x54, 0x11); break;
                    case "closeTab": Chord(0x57, 0x11); break;
                    case "nextTab": Chord(0x09, 0x11); break;
                    case "previousSlide": Key(0x21); break;
                    case "nextSlide": Key(0x22); break;
                    case "switchApp": Chord(0x09, 0x11, 0x12); break;
                }
                break;
        }
    }

    public static void Button(string button, bool down) =>
        Mouse(button == "left" ? down ? 2u : 4u : down ? 8u : 16u);

    public static void Scroll(int delta) => Mouse(0x800, data: delta);

    private static void Key(ushort key) { Keyboard(key, 0, 0); Keyboard(key, 0, 2); }
    private static void Chord(ushort key, params ushort[] modifiers)
    {
        var inputs = new Input[modifiers.Length * 2 + 2];
        for (var index = 0; index < modifiers.Length; index++)
        {
            inputs[index] = KeyboardEvent(modifiers[index], 0, 0);
            inputs[inputs.Length - 1 - index] = KeyboardEvent(modifiers[index], 0, 2);
        }
        inputs[modifiers.Length] = KeyboardEvent(key, 0, 0);
        inputs[modifiers.Length + 1] = KeyboardEvent(key, 0, 2);
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }
    private static void Mouse(uint flags, int x = 0, int y = 0, int data = 0) =>
        Send(new Input { Type = 0, Data = new InputUnion { Mouse = new MouseData { X = x, Y = y, Data = unchecked((uint)data), Flags = flags } } });
    private static void Keyboard(ushort key, ushort scan, uint flags) =>
        Send(KeyboardEvent(key, scan, flags));
    private static Input KeyboardEvent(ushort key, ushort scan, uint flags) =>
        new() { Type = 1, Data = new InputUnion { Keyboard = new KeyboardData { Key = key, Scan = scan, Flags = flags } } };
    private static void Send(Input input) => _ = SendInput(1, [input], Marshal.SizeOf<Input>());

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseData Mouse;
        [FieldOffset(0)] public KeyboardData Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData { public int X, Y; public uint Data, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData { public ushort Key, Scan; public uint Flags, Time; public nuint Extra; }
}
