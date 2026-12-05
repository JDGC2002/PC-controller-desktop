using System.Net.WebSockets;
using System.Text.Json;

internal sealed partial class ControllerServer
{
    private sealed record DisplayOffer(string Id, int Index, DisplayConfiguration Original, DisplayConfiguration Proposed, long Expires);

    private sealed class MonitorDisplaySession(string? scope, string device, long epoch, bool allowsOtherScreens)
    {
        private readonly object gate = new();
        private DisplayRestoration? restoration;
        private bool confirmed;
        private long switchingUntil;
        public string? Scope { get; } = scope;
        public string Device { get; } = device;
        public long Epoch { get; } = epoch;
        public bool AllowsOtherScreens { get; } = allowsOtherScreens;
        public bool IsTransitioning => Environment.TickCount64 < Interlocked.Read(ref switchingUntil);
        public string? Operation
        {
            get
            {
                lock (gate)
                    return Current()?.Id;
            }
        }

        public string? ActiveOperation
        {
            get
            {
                lock (gate)
                    return confirmed ? Current()?.Id : null;
            }
        }

        private DisplayRestoration? Current()
        {
            if (restoration is { Running: false })
            {
                restoration.Dispose();
                restoration = null;
                confirmed = false;
                MarkTransition();
            }
            return restoration;
        }

        public void MarkTransition() =>
            Interlocked.Exchange(ref switchingUntil, Environment.TickCount64 + 12000);

        public void Adopt(DisplayRestoration value)
        {
            lock (gate) restoration = value;
        }

        public void Renew()
        {
            lock (gate) Current()?.Renew();
        }

        public bool Confirm(string? id)
        {
            lock (gate)
            {
                if (id is null || Current() is not { } current || current.Id != id) return false;
                current.Confirm();
                confirmed = true;
                return true;
            }
        }

        public void Restore()
        {
            lock (gate)
            {
                if (restoration is not null) MarkTransition();
                restoration?.Dispose();
                restoration = null;
                confirmed = false;
            }
        }
    }

    private static ScreenPreview.Display CurrentPreviewDisplay(PreviewGrant grant)
    {
        var selected = Volatile.Read(ref grant.LastDisplay) ?? grant.Display;
        if (grant.DisplaySession.IsTransitioning || grant.DisplaySession.Operation is not null)
        {
            var current = ScreenPreview.Displays().FirstOrDefault(display =>
                display.Id == selected.Id && display.Primary == selected.Primary);
            if (current is not null) Volatile.Write(ref grant.LastDisplay, current);
        }
        return Volatile.Read(ref grant.LastDisplay) ?? selected;
    }

    private async Task HandleDisplayAdaptationAsync(WebSocket socket, HttpContext context, JsonElement payload,
        CancellationToken cancellation)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Adaptable: true } || !ReadNumber(payload, "id", out var request) ||
            request != grant.RequestId || !Matches(grant, context) ||
            !payload.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
            return;

        Task Reply(string status, string message) => SendAsync(socket,
            new { type = "display.adapt", id = request, status, message }, cancellation);
        var operation = payload.TryGetProperty("operation", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
        var session = grant.DisplaySession;

        switch (action.GetString())
        {
            case "offer":
                var original = DisplayConfiguration.Current();
                var index = original?.FindSource(CurrentPreviewDisplay(grant).Id) ?? -1;
                Size viewport;
                lock (grant.Gate) viewport = grant.Viewport;
                var aspect = viewport.IsEmpty ? 16.0 / 9 : (double)viewport.Width / viewport.Height;
                var aspectRatio = Math.Clamp(aspect, 1.3, 2.4);
                if (original is null || index < 0 || session.Operation is not null || !ScreenPreview.IsInteractive())
                {
                    await Reply("unavailable", "Windows no encontró un modo temporal compatible. Puedes usar el zoom.");
                    return;
                }
                var displays = session.Scope is not null && session.AllowsOtherScreens
                    ? new[] { index }.Concat(ScreenPreview.Displays().Select(display => original.FindSource(display.Id)))
                    : new[] { index };
                var (proposed, adaptedCount, reportedIndex) = original.ProposeGroup(displays, aspectRatio);
                if (adaptedCount == 0)
                {
                    await Reply("unavailable", "Windows no encontró un modo temporal compatible. Puedes usar el zoom.");
                    return;
                }
                var offer = new DisplayOffer(Guid.NewGuid().ToString("N"), index, original, proposed, Environment.TickCount64 + 30000);
                grant.Offer = offer;
                await SendAsync(socket, new { type = "display.adapt", id = request, status = "offered", operation = offer.Id,
                    current = original.Describe(reportedIndex), proposed = proposed.Describe(reportedIndex), adaptedCount }, cancellation);
                return;
            case "apply":
                var pending = grant.Offer;
                grant.Offer = null;
                if (pending is null || operation != pending.Id || Environment.TickCount64 > pending.Expires ||
                    grant.Stream is not { IsCancellationRequested: false } stream ||
                    !ScreenPreview.IsInteractive())
                {
                    await Reply("unavailable", "La prueba caducó. Vuelve a solicitar un modo.");
                    return;
                }
                session.MarkTransition();
                lock (grant.Gate) grant.ReleasePointer();
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stream.Token))
                {
                    var restoration = await DisplayRestoration.StartAsync(pending.Id, pending.Original, pending.Proposed, linked.Token);
                    lock (grant.Gate)
                    {
                        if (restoration is not null && Matches(grant, context) && !linked.IsCancellationRequested)
                            session.Adopt(restoration);
                        else restoration?.Dispose();
                    }
                }
                if (session.Operation is null)
                    await Reply("unavailable", "Windows no pudo aplicar el modo temporal protegido.");
                else
                    await SendAsync(socket, new { type = "display.adapt", id = request, status = "trial",
                        operation, seconds = 20 }, cancellation);
                return;
            case "keep" when session.Confirm(operation):
                await Reply("kept", "Modo temporal activo hasta que salgas del monitor.");
                return;
            case "restore" when operation is not null && session.Operation == operation:
                lock (grant.Gate)
                {
                    session.Restore();
                }
                await Reply("restoring", "Windows está restaurando la pantalla.");
                return;
        }
    }
}
