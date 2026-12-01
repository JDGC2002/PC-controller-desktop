using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class ScreenPreview : IDisposable
{
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders()
        .First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
    private Bitmap? frame;
    private readonly MemoryStream output = new();

    public static bool IsInteractive()
    {
        if (Environment.ProcessId == 0 || !ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ||
            session != WTSGetActiveConsoleSessionId()) return false;
        const uint readObjects = 0x0001;
        var desktop = OpenInputDesktop(0, false, readObjects);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            const int nameIndex = 2;
            var name = new StringBuilder(128);
            return GetUserObjectInformation(desktop, nameIndex, name, (uint)(name.Capacity * sizeof(char)), out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    public byte[]? Capture(int limit, int maxBytes, long quality)
    {
        if (!IsInteractive() || Screen.PrimaryScreen is not { } monitor) return null;
        var bounds = monitor.Bounds;
        try
        {
            var size = Fit(bounds.Size, limit);
            if (frame?.Size != size)
            {
                frame?.Dispose();
                frame = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
            }
            using (var graphics = Graphics.FromImage(frame!))
            {
                if (!CopyScaled(graphics, bounds, size)) return null;
                var cursor = Cursor.Position;
                if (bounds.Contains(cursor))
                {
                    var x = (cursor.X - bounds.X) * size.Width / bounds.Width;
                    var y = (cursor.Y - bounds.Y) * size.Height / bounds.Height;
                    var markerSize = Math.Max(12, limit / 64);
                    Point[] marker = [new(x, y), new(x, y + markerSize), new(x + markerSize / 3, y + markerSize * 2 / 3),
                        new(x + markerSize * 2 / 3, y + markerSize * 2 / 3)];
                    graphics.FillPolygon(Brushes.White, marker);
                    graphics.DrawPolygon(Pens.Black, marker);
                }
            }
            Encode(quality);
            if (output.Length > maxBytes) Encode(38);
            return output.Length > 0 && output.Length <= maxBytes && IsInteractive() ? output.ToArray() : null;
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException)
        {
            return null;
        }
    }

    private void Encode(long quality)
    {
        output.SetLength(0);
        output.Position = 0;
        using var options = new EncoderParameters(1);
        options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        frame!.Save(output, Jpeg, options);
    }

    private static bool CopyScaled(Graphics graphics, Rectangle source, Size target)
    {
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        try
        {
            var destination = graphics.GetHdc();
            try
            {
                const int halftone = 4;
                const uint sourceCopy = 0x00CC0020;
                SetStretchBltMode(destination, halftone);
                SetBrushOrgEx(destination, 0, 0, IntPtr.Zero);
                return StretchBlt(destination, 0, 0, target.Width, target.Height, screen,
                    source.X, source.Y, source.Width, source.Height, sourceCopy);
            }
            finally { graphics.ReleaseHdc(destination); }
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    public static bool MovePointer(int x, int y)
    {
        if (Screen.PrimaryScreen is not { } screen) return false;
        var bounds = screen.Bounds;
        return SetCursorPos(bounds.Left + x * (bounds.Width - 1) / 65535,
            bounds.Top + y * (bounds.Height - 1) / 65535);
    }

    public void Dispose()
    {
        frame?.Dispose();
        output.Dispose();
    }

    internal static Size Fit(Size size, int limit)
    {
        var scale = Math.Min(1d, (double)limit / Math.Max(size.Width, size.Height));
        return new Size(Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, uint length, out uint needed);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);
}

internal sealed class PreviewTicket
{
    private readonly long expires = Environment.TickCount64 + 10_000;
    private int consumed;
    public string Value { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public bool TryConsume(string? candidate) =>
        candidate == Value && Environment.TickCount64 < expires && Interlocked.Exchange(ref consumed, 1) == 0;
}
