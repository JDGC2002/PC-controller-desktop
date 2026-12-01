using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed partial class ControllerServer
{
    private sealed record ClipboardSession(string Device, IPAddress? Local, IPAddress? Remote, string Route,
        CancellationToken Control)
    {
        public string Key { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public int Transferring;
    }

    private ClipboardSession? clipboardSession;
    internal const int MaxClipboardImage = 16 * 1024 * 1024;
    private const int ClipboardChunk = 64 * 1024;

    public async Task ClipboardImageAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest || context.Request.Path != "/clipboard-image")
        {
            context.Response.StatusCode = 404;
            return;
        }
        var grant = Volatile.Read(ref clipboardSession);
        if (grant is null || !CanExchangeClipboard(grant, context))
        {
            context.Response.StatusCode = 403;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(grant.Control, context.RequestAborted, stopping.Token);
        transfer.CancelAfter(TimeSpan.FromSeconds(5));
        var cancellation = transfer.Token;
        var reserved = false;
        try
        {
            using var request = await ReadAsync(socket, cancellation);
            var action = request.RootElement;
            var key = action.GetProperty("key").GetString();
            if (key?.Length != grant.Key.Length ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(grant.Key)) ||
                !CanExchangeClipboard(grant, context))
                return;
            reserved = Interlocked.CompareExchange(ref grant.Transferring, 1, 0) == 0;
            if (!reserved)
            {
                await SendAsync(socket, new { status = "busy" }, cancellation);
                return;
            }

            transfer.CancelAfter(TimeSpan.FromSeconds(30));
            if (!ScreenPreview.IsInteractive())
            {
                await SendAsync(socket, new { status = "locked" }, cancellation);
                return;
            }

            switch (action.GetProperty("action").GetString())
            {
                case "read":
                    await SendClipboardImageAsync(socket, cancellation);
                    break;
                case "write":
                    if (!action.GetProperty("size").TryGetInt32(out var size) || size is < 33 or > MaxClipboardImage)
                    {
                        await SendAsync(socket, new { status = "size" }, cancellation);
                        break;
                    }
                    await ReceiveClipboardImageAsync(socket, size, grant, context, cancellation);
                    break;
            }
        }
        catch (ExternalException)
        {
            if (socket.State == WebSocketState.Open && !cancellation.IsCancellationRequested)
                await SendAsync(socket, new { status = "unavailable" }, cancellation);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or WebSocketException or
            JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            // The transfer ends without touching either clipboard if a message is incomplete.
        }
        finally
        {
            if (reserved) Volatile.Write(ref grant.Transferring, 0);
        }
    }

    private bool CanExchangeClipboard(ClipboardSession grant, HttpContext context) =>
        ReferenceEquals(grant, Volatile.Read(ref clipboardSession)) && !grant.Control.IsCancellationRequested &&
        Equals(grant.Local, context.Connection.LocalIpAddress) && Equals(grant.Remote, context.Connection.RemoteIpAddress) &&
        grant.Route == network.Classify(context.Connection.LocalIpAddress, context.Connection.RemoteIpAddress) &&
        store.Contains(grant.Device);

    private async Task SendClipboardImageAsync(WebSocket socket, CancellationToken cancellation)
    {
        using var bitmap = await window.InvokeAsync(() => ScreenPreview.IsInteractive() ? Clipboard.GetImage() : null, cancellation);
        if (bitmap is null || !FitsClipboardImage(bitmap.Width, bitmap.Height))
        {
            await SendAsync(socket, new { status = bitmap is null ? "empty" : "size" }, cancellation);
            return;
        }

        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        if (png.Length > MaxClipboardImage)
        {
            await SendAsync(socket, new { status = "size" }, cancellation);
            return;
        }
        await SendAsync(socket, new { status = "ok", size = png.Length }, cancellation);
        var bytes = png.GetBuffer().AsMemory(0, (int)png.Length);
        for (var offset = 0; offset < bytes.Length; offset += ClipboardChunk)
            await socket.SendAsync(bytes.Slice(offset, Math.Min(ClipboardChunk, bytes.Length - offset)),
                WebSocketMessageType.Binary, true, cancellation);
    }

    private async Task ReceiveClipboardImageAsync(WebSocket socket, int size, ClipboardSession grant,
        HttpContext context, CancellationToken cancellation)
    {
        await SendAsync(socket, new { status = "ready" }, cancellation);
        var bytes = new byte[size];
        var offset = 0;
        var end = false;
        while (offset < size)
        {
            var result = await socket.ReceiveAsync(bytes.AsMemory(offset, Math.Min(ClipboardChunk, size - offset)), cancellation);
            if (result.MessageType != WebSocketMessageType.Binary || result.Count == 0) return;
            offset += result.Count;
            end = result.EndOfMessage;
        }
        if (!end || !ValidClipboardPng(bytes))
        {
            await SendAsync(socket, new { status = "invalid" }, cancellation);
            return;
        }

        using var png = new MemoryStream(bytes, writable: false);
        using var bitmap = DecodeClipboardImage(png);
        if (bitmap is null)
        {
            await SendAsync(socket, new { status = "invalid" }, cancellation);
            return;
        }
        var copied = await window.InvokeAsync(() =>
        {
            if (!CanExchangeClipboard(grant, context) || !ScreenPreview.IsInteractive()) return false;
            var data = new DataObject();
            data.SetImage(bitmap);
            png.Position = 0;
            data.SetData("PNG", false, png);
            Clipboard.SetDataObject(data, copy: true);
            return true;
        }, cancellation);
        await SendAsync(socket, new { status = copied ? "ok" : "locked" }, cancellation);
    }

    private static Image? DecodeClipboardImage(Stream png)
    {
        try { return Image.FromStream(png, useEmbeddedColorManagement: false, validateImageData: true); }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException or ExternalException)
        {
            // GDI+ can report an invalid image as out of memory.
            return null;
        }
    }

    private static bool FitsClipboardImage(int width, int height) =>
        width is > 0 and <= 8192 && height is > 0 and <= 8192 && (long)width * height <= 12_000_000;

    private static ReadOnlySpan<byte> ClipboardHeader =>
        [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];

    internal static bool ValidClipboardPng(ReadOnlySpan<byte> png) =>
        png.Length is >= 33 and <= MaxClipboardImage &&
        png[..16].SequenceEqual(ClipboardHeader) &&
        FitsClipboardImage(BinaryPrimitives.ReadInt32BigEndian(png[16..20]), BinaryPrimitives.ReadInt32BigEndian(png[20..24]));
}
