using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

internal sealed partial class ControllerServer
{
    private sealed record PreviewGrant(PreviewTicket Ticket, string Device, IPAddress? Local, IPAddress? Remote, string Route,
        long Epoch, CancellationToken Control, bool Monitor, int RequestId, ScreenPreview.Display Display, bool Enhanced,
        bool Regional, bool Adaptable, bool AllowsOtherScreens, MonitorDisplaySession DisplaySession)
    {
        public object Gate { get; } = new();
        public CancellationTokenSource? Stream { get; set; }
        public bool Dragging { get; set; }
        public Size Viewport { get; set; }
        public Rectangle Region { get; set; } = new(0, 0, 65535, 65535);
        public int RegionRevision { get; set; }
        public DisplayOffer? Offer { get; set; }
        public ScreenPreview.Display? LastDisplay;
        public long NextThumbnail { get; set; }
        public PreviewTicket? AudioTicket { get; set; }
        public bool AudioPlaying { get; set; }

        public void Stop()
        {
            lock (Gate)
            {
                ReleasePointer();
                Offer = null;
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
    private MonitorDisplaySession? displaySession;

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
        var enhanced = monitor && payload.TryGetProperty("enhanced", out var capability) &&
            capability.ValueKind == JsonValueKind.True;
        var available = ScreenPreview.Displays();
        var allowsOtherScreens = enhanced && store.CanShareOtherScreens(hash);
        var displays = allowsOtherScreens ? available : available.Where(item => item.Primary).ToArray();
        var requestedDisplay = enhanced && payload.TryGetProperty("display", out var displayField) &&
            displayField.ValueKind == JsonValueKind.String ? displayField.GetString() : null;
        var display = displays.FirstOrDefault(item => item.Id == requestedDisplay) ?? displays.FirstOrDefault();
        if (display is null)
        {
            await SendAsync(ws, new { type = "preview.denied", id = requestId, message = "Windows no tiene un monitor disponible." }, cancellation);
            return;
        }
        var regional = enhanced && payload.TryGetProperty("regional", out var regionFlag) && regionFlag.ValueKind == JsonValueKind.True;
        var adaptable = regional && payload.TryGetProperty("adaptable", out var adaptFlag) && adaptFlag.ValueKind == JsonValueKind.True;
        string? scope = null;
        if (adaptable && payload.TryGetProperty("monitorSession", out var scopeField) &&
            scopeField.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(scopeField.GetString(), "N", out var scopeId))
            scope = scopeId.ToString("N");
        var session = Volatile.Read(ref displaySession);
        if (session is null || scope is null || session.Scope != scope ||
            session.Device != hash || session.Epoch != window.PreviewEpoch || session.AllowsOtherScreens != allowsOtherScreens)
        {
            session = new MonitorDisplaySession(scope, hash, window.PreviewEpoch, allowsOtherScreens);
            Interlocked.Exchange(ref displaySession, session)?.Restore();
        }
        var grant = new PreviewGrant(new PreviewTicket(), hash, context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress,
            route, window.PreviewEpoch, cancellation, monitor, requestId, display, enhanced, regional, adaptable,
            allowsOtherScreens, session)
        {
            Viewport = enhanced ? ReadViewport(payload) : Size.Empty,
        };
        Interlocked.Exchange(ref preview, grant)?.Stop();
        if (enhanced)
        {
            var monitors = displays.Select((item, index) => new
            {
                id = item.Id, index = index + 1, primary = item.Primary,
                width = item.Bounds.Width, height = item.Bounds.Height,
            });
            var location = Cursor.Position;
            var cursor = display.Bounds.Contains(location) ? new
            {
                x = (double)(location.X - display.Bounds.X) / display.Bounds.Width,
                y = (double)(location.Y - display.Bounds.Y) / display.Bounds.Height,
            } : null;
            await SendAsync(ws, new { type = "preview.ticket", id = requestId, ticket = grant.Ticket.Value,
                display = display.Id, monitors, cursor, otherDisplaysBlocked = available.Length > displays.Length }, cancellation);
            if (scope is not null)
            {
                var operation = session.ActiveOperation;
                await SendAsync(ws, new { type = "display.adapt", id = requestId,
                    status = operation is null ? "normal" : "kept", operation }, cancellation);
            }
        }
        else await SendAsync(ws, new { type = "preview.ticket", id = requestId, ticket = grant.Ticket.Value }, cancellation);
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
            int[] resolutions = grant.Enhanced
                ? grant.Route == "lan" ? [1600, 1280, 960] : [1280, 1024, 768]
                : grant.Route == "lan" ? [1280, 1024, 800] : [1024, 900, 720];
            var targetMs = grant.Monitor ? (grant.Route == "lan" ? 50 : 67) : 500;
            var quality = 0;
            var slow = 0;
            var fast = 0;
            byte[]? latest = null;
            var lastRevision = -1;
            var lastBounds = Rectangle.Empty;
            var lastSent = Stopwatch.StartNew();
            while (Matches(grant, context) && !lifetime.IsCancellationRequested)
            {
                clock.Restart();
                Size viewport;
                Rectangle region;
                int revision;
                lock (grant.Gate)
                {
                    (viewport, region, revision) = (grant.Viewport, grant.Region, grant.RegionRevision);
                }
                var display = CurrentPreviewDisplay(grant);
                if (display is null) break;
                var frame = grant.Monitor
                    ? capture.Capture(display, viewport, resolutions[quality], 384 * 1024, 65 - 5 * quality,
                        grant.Regional ? ScreenPreview.RegionBounds(display.Bounds, region) : null)
                    : capture.Capture(grant.Display, Size.Empty, 640, 128 * 1024, 55);
                if (frame is null && grant.DisplaySession.IsTransitioning)
                {
                    await Task.Delay(100, lifetime.Token);
                    continue;
                }
                if (frame is null || !Matches(grant, context)) break;
                // Refresh a static frame periodically so the client can still detect a stalled stream.
                var unchanged = grant.Monitor && revision == lastRevision && lastBounds == display.Bounds &&
                    latest is not null && frame.AsSpan().SequenceEqual(latest);
                if (!unchanged || lastSent.ElapsedMilliseconds >= 1000)
                {
                    using var transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    transfer.CancelAfter(TimeSpan.FromSeconds(3));
                    if (grant.Regional)
                    {
                        var header = new byte[grant.Adaptable ? 28 : 20];
                        BinaryPrimitives.WriteInt32BigEndian(header, revision);
                        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), region.Left);
                        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), region.Top);
                        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), region.Right);
                        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), region.Bottom);
                        if (grant.Adaptable)
                        {
                            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20), display.Bounds.Width);
                            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(24), display.Bounds.Height);
                        }
                        await socket.SendAsync(header.AsMemory(), WebSocketMessageType.Binary, false, transfer.Token);
                    }
                    await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, transfer.Token);
                    if (grant.Monitor)
                    {
                        // Send the newest capture only after Android has decoded the previous frame.
                        var receipt = await socket.ReceiveAsync(ack.AsMemory(), transfer.Token);
                        if (receipt is not { MessageType: WebSocketMessageType.Binary, Count: 1, EndOfMessage: true } ||
                            ack[0] != 0) break;
                        if (Matches(grant, context)) grant.DisplaySession.Renew();
                        latest = frame;
                        lastRevision = revision;
                        lastBounds = display.Bounds;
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
                var wasCurrent = ReferenceEquals(Interlocked.CompareExchange(ref preview, null, grant), grant);
                grant.Stop();
                if (wasCurrent && (grant.DisplaySession.Scope is null || !CanContinueSharing(grant)))
                    grant.DisplaySession.Restore();
                window.UpdateSharing(-1);
            }
        }
    }

    private void StopPreview()
    {
        Interlocked.Exchange(ref preview, null)?.Stop();
        Interlocked.Exchange(ref displaySession, null)?.Restore();
    }

    private async Task SendMonitorThumbnailAsync(WebSocket socket, HttpContext context, JsonElement payload,
        CancellationToken cancellation)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Enhanced: true, Stream.IsCancellationRequested: false } ||
            !ReadNumber(payload, "id", out var request) || request != grant.RequestId ||
            !Matches(grant, context)) return;
        var now = Environment.TickCount64;
        if (now < grant.NextThumbnail) return;
        var id = payload.TryGetProperty("display", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
        grant.NextThumbnail = now + (id is null ? 900 : 700);
        using var capture = new ScreenPreview();
        var monitors = ScreenPreview.Displays().Where(display => id is null || display.Id == id).Take(16);
        foreach (var monitor in monitors)
        {
            if (!Matches(grant, context)) break;
            if (!CanShareThumbnail(grant, monitor)) continue;
            var jpeg = id is null
                ? capture.Capture(monitor, Size.Empty, 240, 12 * 1024, 62, showCursor: false)
                : capture.Capture(monitor, Size.Empty, 144, 5 * 1024, 45, showCursor: false);
            if (jpeg is null || !Matches(grant, context) || !CanShareThumbnail(grant, monitor) ||
                !ScreenPreview.IsInteractive() || !ScreenPreview.IsCurrent(monitor)) continue;
            await SendAsync(socket, new { type = "preview.thumbnail", id = request,
                display = monitor.Id, jpeg = Convert.ToBase64String(jpeg) }, cancellation);
        }
    }

    private bool CanShareThumbnail(PreviewGrant grant, ScreenPreview.Display display) =>
        display.Primary ? store.CanShareScreen(grant.Device) :
            grant.AllowsOtherScreens && store.CanShareOtherScreens(grant.Device);

    private void ApplyPreviewViewport(HttpContext context, JsonElement payload)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Enhanced: true } || !ReadNumber(payload, "id", out var id) || id != grant.RequestId) return;
        var viewport = ReadViewport(payload);
        if (viewport.IsEmpty) return;
        lock (grant.Gate)
        {
            if (Matches(grant, context)) grant.Viewport = viewport;
        }
    }

    private static Size ReadViewport(JsonElement payload) =>
        ReadNumber(payload, "width", out var width) && ReadNumber(payload, "height", out var height) && width > 0 && height > 0
            ? new Size(Math.Clamp(width, 128, 1920), Math.Clamp(height, 128, 1920)) : Size.Empty;

    private void ApplyPreviewRegion(HttpContext context, JsonElement payload)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Regional: true } || !ReadNumber(payload, "id", out var id) || id != grant.RequestId ||
            !ReadNumber(payload, "revision", out var revision) ||
            !ReadNumber(payload, "left", out var left) || !ReadNumber(payload, "top", out var top) ||
            !ReadNumber(payload, "right", out var right) || !ReadNumber(payload, "bottom", out var bottom) ||
            left < 0 || top < 0 || right > 65535 || bottom > 65535 ||
            (long)right - left < 1024 || (long)bottom - top < 1024) return;
        lock (grant.Gate)
        {
            if (!Matches(grant, context) || revision <= grant.RegionRevision) return;
            grant.ReleasePointer();
            grant.Region = Rectangle.FromLTRB(left, top, right, bottom);
            grant.RegionRevision = revision;
        }
    }

    private void ApplyMonitorPointer(HttpContext context, JsonElement payload)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Monitor: true } ||
            !payload.TryGetProperty("phase", out var field) || field.ValueKind != JsonValueKind.String) return;
        if (grant.Enhanced && (!ReadNumber(payload, "id", out var id) || id != grant.RequestId)) return;
        var phase = field.GetString();
        if (phase is not ("cancel" or "move" or "down" or "up" or "click" or "right" or "scroll")) return;
        lock (grant.Gate)
        {
            if (grant.Stream is null || !Matches(grant, context) || !ScreenPreview.IsInteractive()) return;
            if (phase == "cancel") { grant.ReleasePointer(); return; }
            if (grant.Regional && (!ReadNumber(payload, "revision", out var revision) || revision != grant.RegionRevision))
                return;
            if (!ReadNumber(payload, "x", out var x) || x is < 0 or > 65535 ||
                !ReadNumber(payload, "y", out var y) || y is < 0 or > 65535 ||
                CurrentPreviewDisplay(grant) is not { } display ||
                (grant.Adaptable && (!ReadNumber(payload, "screenWidth", out var width) || width != display.Bounds.Width ||
                    !ReadNumber(payload, "screenHeight", out var height) || height != display.Bounds.Height)) ||
                !ScreenPreview.MovePointer(display, x, y))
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
        !grant.Control.IsCancellationRequested &&
        Equals(grant.Local, context.Connection.LocalIpAddress) &&
        Equals(grant.Remote, context.Connection.RemoteIpAddress) &&
        CanContinueSharing(grant);

    private bool CanContinueSharing(PreviewGrant grant) =>
        grant.Epoch == window.PreviewEpoch &&
        store.CanShareScreen(grant.Device) &&
        (!grant.AllowsOtherScreens || store.CanShareOtherScreens(grant.Device));
}
