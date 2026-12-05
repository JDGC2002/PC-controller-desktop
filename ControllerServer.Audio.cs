using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Text.Json;
using NAudio.Wave;

internal sealed partial class ControllerServer
{
    private async Task OfferMonitorAudioAsync(WebSocket socket, HttpContext context, JsonElement payload,
        CancellationToken cancellation)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Monitor: true } || !ReadNumber(payload, "id", out var id) || id != grant.RequestId ||
            !ReadNumber(payload, "attempt", out var attempt)) return;
        var ticket = new PreviewTicket();
        lock (grant.Gate)
        {
            if (grant.Stream is null || !Matches(grant, context) || !ScreenPreview.IsInteractive()) return;
            grant.AudioTicket = ticket;
        }
        await SendAsync(socket, new { type = "audio.ticket", id, attempt, ticket = ticket.Value }, cancellation);
    }

    public async Task MonitorAudioAsync(HttpContext context)
    {
        var grant = Volatile.Read(ref preview);
        if (grant is not { Monitor: true } || !context.WebSockets.IsWebSocketRequest ||
            context.Request.Path != "/monitor-audio" || !Matches(grant, context))
        {
            context.Response.StatusCode = 403;
            return;
        }
        CancellationToken previewToken;
        lock (grant.Gate)
        {
            if (grant.Stream is null)
            {
                context.Response.StatusCode = 403;
                return;
            }
            previewToken = grant.Stream.Token;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(previewToken, context.RequestAborted);
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        handshake.CancelAfter(TimeSpan.FromSeconds(4));
        var playing = false;
        try
        {
            using var data = await ReadAsync(socket, handshake.Token);
            if (!data.RootElement.TryGetProperty("ticket", out var field) || field.ValueKind != JsonValueKind.String) return;
            lock (grant.Gate)
            {
                if (grant.AudioPlaying || !Matches(grant, context) || !ScreenPreview.IsInteractive() ||
                    grant.AudioTicket?.TryConsume(field.GetString()) != true) return;
                grant.AudioPlaying = playing = true;
            }
            using var source = new WasapiLoopbackCapture();
            var format = source.WaveFormat;
            if (!MonitorPcm.Supports(format)) return;
            var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(6)
            {
                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest,
            });
            source.DataAvailable += (_, args) =>
            {
                var samples = MonitorPcm.Convert(format, args.Buffer.AsSpan(0, args.BytesRecorded));
                if (samples.Length > 0) frames.Writer.TryWrite(samples);
            };
            source.RecordingStopped += (_, _) => frames.Writer.TryComplete();
            await SendAsync(socket, new { rate = format.SampleRate }, lifetime.Token);
            source.StartRecording();
            try
            {
                var closed = socket.ReceiveAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
                var ready = frames.Reader.WaitToReadAsync(lifetime.Token).AsTask();
                while (await Task.WhenAny(closed, ready) == ready && await ready)
                {
                    if (!Matches(grant, context) || !ScreenPreview.IsInteractive()) break;
                    while (frames.Reader.TryRead(out var frame))
                    {
                        using var sending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        sending.CancelAfter(TimeSpan.FromSeconds(2));
                        await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, sending.Token);
                    }
                    ready = frames.Reader.WaitToReadAsync(lifetime.Token).AsTask();
                }
            }
            finally
            {
                lifetime.Cancel();
                source.StopRecording();
            }
        }
        catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or
            JsonException or COMException or InvalidOperationException or ArgumentException)
        {
            // Audio failure leaves the monitor and its controls available.
        }
        finally
        {
            if (playing)
                lock (grant.Gate) grant.AudioPlaying = false;
        }
    }
}

internal static class MonitorPcm
{
    private static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");

    private static bool Floating(WaveFormat format) => format.Encoding == WaveFormatEncoding.IeeeFloat ||
        format is WaveFormatExtensible extended && extended.SubFormat == Float;

    public static bool Supports(WaveFormat format) => format.Channels is >= 1 and <= 8 &&
        format.SampleRate is >= 8000 and <= 192000 &&
        (Floating(format) ? format.BitsPerSample == 32 :
            (format.Encoding == WaveFormatEncoding.Pcm || format is WaveFormatExtensible extended && extended.SubFormat == Pcm) &&
            format.BitsPerSample is 16 or 24 or 32);

    public static byte[] Convert(WaveFormat format, ReadOnlySpan<byte> source)
    {
        var frames = source.Length / format.BlockAlign;
        var output = new byte[frames * 4];
        var step = format.BitsPerSample / 8;
        for (var frame = 0; frame < frames; frame++)
        {
            var input = source.Slice(frame * format.BlockAlign, format.BlockAlign);
            short left = Read(format, input);
            short right = format.Channels == 1 ? left : Read(format, input[step..]);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(frame * 4), left);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(frame * 4 + 2), right);
        }
        return output;
    }

    private static short Read(WaveFormat format, ReadOnlySpan<byte> source)
    {
        if (Floating(format))
        {
            var value = BinaryPrimitives.ReadSingleLittleEndian(source);
            return float.IsFinite(value) ? (short)Math.Clamp(value * 32768, -32768, 32767) : (short)0;
        }
        var useful = (format.BitsPerSample / 8) - 2;
        return BinaryPrimitives.ReadInt16LittleEndian(source[useful..]);
    }
}
