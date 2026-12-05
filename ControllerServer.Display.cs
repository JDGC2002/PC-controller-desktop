using System.Net.WebSockets;
using System.Text.Json;

internal sealed partial class ControllerServer
{
    private sealed record DisplayOffer(string Id, int Index, DisplayConfiguration Original, DisplayConfiguration Proposed, long Expires);

    private static ScreenPreview.Display? CurrentPreviewDisplay(PreviewGrant grant)
    {
        if (grant.Adaptation is null && Environment.TickCount64 >= Interlocked.Read(ref grant.AdaptationUntil))
            return grant.Display;
        return ScreenPreview.Displays().FirstOrDefault(display =>
            display.Id == grant.Display.Id && display.Primary == grant.Display.Primary) ?? grant.Display;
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

        switch (action.GetString())
        {
            case "offer":
                var original = DisplayConfiguration.Current();
                var index = original?.FindSource(grant.Display.Id) ?? -1;
                Size viewport;
                lock (grant.Gate) viewport = grant.Viewport;
                var aspect = viewport.IsEmpty ? 16.0 / 9 : (double)viewport.Width / viewport.Height;
                var proposed = index < 0 || grant.Adaptation is not null || !ScreenPreview.IsInteractive()
                    ? null : original!.Propose(index, Math.Clamp(aspect, 1.3, 2.4));
                if (original is null || proposed is null)
                {
                    await Reply("unavailable", "Windows no encontró un modo temporal compatible. Puedes usar el zoom.");
                    return;
                }
                var offer = new DisplayOffer(Guid.NewGuid().ToString("N"), index, original, proposed, Environment.TickCount64 + 30000);
                grant.Offer = offer;
                await SendAsync(socket, new { type = "display.adapt", id = request, status = "offered", operation = offer.Id,
                    current = original.Describe(index), proposed = proposed.Describe(index) }, cancellation);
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
                Interlocked.Exchange(ref grant.AdaptationUntil, Environment.TickCount64 + 14000);
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stream.Token))
                {
                    var restoration = await DisplayRestoration.StartAsync(pending.Id, pending.Original, pending.Proposed, linked.Token);
                    lock (grant.Gate)
                    {
                        if (restoration is not null && Matches(grant, context) && !linked.IsCancellationRequested)
                            grant.Adaptation = restoration;
                        else restoration?.Dispose();
                    }
                }
                if (grant.Adaptation is null)
                    await Reply("unavailable", "Windows no pudo aplicar el modo temporal protegido.");
                else
                    await SendAsync(socket, new { type = "display.adapt", id = request, status = "trial",
                        operation, seconds = 20 }, cancellation);
                return;
            case "keep" when operation is not null && grant.Adaptation?.Id == operation:
                grant.Adaptation.Confirm();
                await Reply("kept", "Modo temporal activo hasta que salgas del monitor.");
                return;
            case "restore" when operation is not null && grant.Adaptation?.Id == operation:
                lock (grant.Gate)
                {
                    Interlocked.Exchange(ref grant.AdaptationUntil, Environment.TickCount64 + 12000);
                    grant.Adaptation?.Dispose();
                    grant.Adaptation = null;
                }
                await Reply("restoring", "Windows está restaurando la pantalla.");
                return;
        }
    }
}
