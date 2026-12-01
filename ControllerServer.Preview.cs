using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

internal sealed partial class ControllerServer
{
    private sealed record PreviewGrant(PreviewTicket Ticket, string Device, IPAddress? Remote, string Route,
        long Epoch, CancellationToken Control);

    private PreviewGrant? preview;

    private async Task StartPreviewAsync(WebSocket ws, HttpContext context, string route, string hash,
        JsonElement payload, CancellationToken cancellation)
    {
        if (!payload.TryGetProperty("id", out var id) || !id.TryGetInt32(out var requestId)) return;
        var message = !store.CanShareScreen(hash)
            ? "Autoriza la vista de pantalla para este celular en Windows."
            : !ScreenPreview.IsInteractive() ? "El escritorio de Windows no está disponible." : null;
        if (message is not null)
        {
            await SendAsync(ws, new { type = "preview.denied", id = requestId, message }, cancellation);
            return;
        }
        var grant = new PreviewGrant(new PreviewTicket(), hash, context.Connection.RemoteIpAddress,
            route, window.PreviewEpoch, cancellation);
        Interlocked.Exchange(ref preview, grant);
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
        if (grant is null || !Matches(grant, context))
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

            window.UpdateSharing(1);
            sharing = true;
            while (Matches(grant, context) && !lifetime.IsCancellationRequested)
            {
                var frame = ScreenPreview.Capture();
                if (frame is null || !Matches(grant, context)) break;
                using var send = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                send.CancelAfter(TimeSpan.FromSeconds(2));
                await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, send.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(500), lifetime.Token);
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
                window.UpdateSharing(-1);
            }
        }
    }

    private bool Matches(PreviewGrant grant, HttpContext context) =>
        ReferenceEquals(grant, Volatile.Read(ref preview)) &&
        grant.Epoch == window.PreviewEpoch && !grant.Control.IsCancellationRequested &&
        Equals(grant.Remote, context.Connection.RemoteIpAddress) &&
        grant.Route == network.Classify(context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress) &&
        store.CanShareScreen(grant.Device);
}
