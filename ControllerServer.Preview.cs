using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

internal sealed partial class ControllerServer
{
    private sealed record PreviewGrant(PreviewTicket Ticket, string Device, IPAddress? Local, IPAddress? Remote, string Route,
        long Epoch, CancellationToken Control, bool Monitor)
    {
        public object Gate { get; } = new();
        public CancellationTokenSource? Stream { get; set; }
        public bool Dragging { get; set; }

        public void Stop()
        {
            lock (Gate)
            {
                ReleasePointer();
                Stream?.Cancel();
                Stream = null;
            }
        }

        public void ReleasePointer()
        {
            if (!Dragging) return;
            WindowsInput.Button("left", false);
            Dragging = false;
        }
    }

    private PreviewGrant? preview;

    private async Task StartPreviewAsync(WebSocket ws, HttpContext context, string route, string hash,
        JsonElement payload, CancellationToken cancellation)
    {
        if (!ReadNumber(payload, "id", out var requestId)) return;
        var message = !store.CanShareScreen(hash)
            ? "Autoriza la vista de pantalla para este celular en Windows."
            : !ScreenPreview.IsInteractive() ? "El escritorio de Windows no está disponible." : null;
        if (message is not null)
        {
            await SendAsync(ws, new { type = "preview.denied", id = requestId, message }, cancellation);
            return;
        }
        var monitor = payload.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String &&
            mode.GetString() == "monitor";
        var grant = new PreviewGrant(new PreviewTicket(), hash, context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress,
            route, window.PreviewEpoch, cancellation, monitor);
        Interlocked.Exchange(ref preview, grant)?.Stop();
        await SendAsync(ws, new { type = "preview.ticket", id = requestId, ticket = grant.Ticket.Value }, cancellation);
    }

    public async Task PreviewAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || context.Request.Path != "/preview")
        {
            context.Response.StatusCode = 404;
            return;
        }
        var grant = Volatile.Read(ref preview);
        if (grant is null || !Matches(grant, context) ||
            grant.Route != network.Classify(context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress))
        {
            context.Response.StatusCode = 403;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(grant.Control, context.RequestAborted, stopping.Token);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        handshake.CancelAfter(TimeSpan.FromSeconds(3));
        var sharing = false;
        try
        {
            using var request = await ReadAsync(socket, handshake.Token);
            if (!request.RootElement.TryGetProperty("ticket", out var token) ||
                token.ValueKind != JsonValueKind.String || !Matches(grant, context) ||
                !grant.Ticket.TryConsume(token.GetString())) return;

            lock (grant.Gate)
            {
                if (!Matches(grant, context)) return;
                grant.Stream = lifetime;
                window.UpdateSharing(1);
                sharing = true;
            }
            using var capture = new ScreenPreview();
            var clock = new Stopwatch();
            var ack = new byte[1];
            int[] resolutions = grant.Route == "lan" ? [1280, 1024, 800] : [1024, 900, 720];
            var targetMs = grant.Monitor ? (grant.Route == "lan" ? 50 : 67) : 500;
            var quality = 0;
            var slow = 0;
            var fast = 0;
            byte[]? latest = null;
            var lastSent = Stopwatch.StartNew();
            while (Matches(grant, context) && !lifetime.IsCancellationRequested)
            {
                clock.Restart();
                var frame = grant.Monitor
                    ? capture.Capture(resolutions[quality], 384 * 1024, 65 - 5 * quality)
                    : capture.Capture(640, 128 * 1024, 55);
                if (frame is null || !Matches(grant, context)) break;
                // Refresh a static frame periodically so the client can still detect a stalled stream.
                var unchanged = grant.Monitor && latest is not null && frame.AsSpan().SequenceEqual(latest);
                if (!unchanged || lastSent.ElapsedMilliseconds >= 1000)
                {
                    using var transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    transfer.CancelAfter(TimeSpan.FromSeconds(3));
                    await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, transfer.Token);
                    if (grant.Monitor)
                    {
                        // Send the newest capture only after Android has decoded the previous frame.
                        var receipt = await socket.ReceiveAsync(ack.AsMemory(), transfer.Token);
                        if (receipt is not { MessageType: WebSocketMessageType.Binary, Count: 1, EndOfMessage: true } ||
                            ack[0] != 0) break;
                        latest = frame;
                        lastSent.Restart();
                        var elapsed = clock.ElapsedMilliseconds;
                        slow = elapsed > 145 ? slow + 1 : 0;
                        fast = elapsed < 80 ? fast + 1 : 0;
                        if (slow >= 4 && quality < resolutions.Length - 1) { quality++; slow = 0; }
                        if (fast >= 30 && quality > 0) { quality--; fast = 0; }
                    }
                }
                var remaining = targetMs - clock.ElapsedMilliseconds;
                if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining), lifetime.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or JsonException or InvalidOperationException)
        {
            // End preview independently of the control channel.
        }
        finally
        {
            if (sharing)
            {
                Interlocked.CompareExchange(ref preview, null, grant);
                grant.Stop();
                window.UpdateSharing(-1);
            }
        }
    }

    private void StopPreview() => Interlocked.Exchange(ref preview, null)?.Stop();

    private void ApplyMonitorPointer(HttpContext context, JsonElement payload)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Monitor: true } ||
            !payload.TryGetProperty("phase", out var field) || field.ValueKind != JsonValueKind.String) return;
        var phase = field.GetString();
        if (phase is not ("cancel" or "move" or "down" or "up" or "click" or "right" or "scroll")) return;
        lock (grant.Gate)
        {
            if (grant.Stream is null || !Matches(grant, context) || !ScreenPreview.IsInteractive()) return;
            if (phase == "cancel") { grant.ReleasePointer(); return; }
            if (!ReadNumber(payload, "x", out var x) || x is < 0 or > 65535 ||
                !ReadNumber(payload, "y", out var y) || y is < 0 or > 65535 ||
                !ScreenPreview.MovePointer(x, y))
            {
                if (phase == "up") grant.ReleasePointer();
                return;
            }
            switch (phase)
            {
                case "click" when !grant.Dragging:
                    WindowsInput.Button("left", true);
                    WindowsInput.Button("left", false);
                    break;
                case "right" when !grant.Dragging:
                    WindowsInput.Button("right", true);
                    WindowsInput.Button("right", false);
                    break;
                case "down" when !grant.Dragging:
                    WindowsInput.Button("left", true);
                    grant.Dragging = true;
                    break;
                case "up":
                    grant.ReleasePointer();
                    break;
                case "scroll" when !grant.Dragging && ReadNumber(payload, "delta", out var delta):
                    WindowsInput.Scroll(Math.Clamp(delta, -600, 600));
                    break;
            }
        }
    }

    private static bool ReadNumber(JsonElement payload, string key, out int value)
    {
        value = 0;
        return payload.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt32(out value);
    }

    private bool Matches(PreviewGrant grant, HttpContext context) =>
        ReferenceEquals(grant, Volatile.Read(ref preview)) &&
        grant.Epoch == window.PreviewEpoch && !grant.Control.IsCancellationRequested &&
        Equals(grant.Local, context.Connection.LocalIpAddress) &&
        Equals(grant.Remote, context.Connection.RemoteIpAddress) &&
        store.CanShareScreen(grant.Device);
}
