using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

internal static class ScreenPreview
{
    public const int MaxFrameBytes = 128 * 1024;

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

    public static byte[]? Capture()
    {
        if (!IsInteractive() || Screen.PrimaryScreen is not { } monitor) return null;
        var bounds = monitor.Bounds;
        try
        {
            using var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(source))
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            var size = Fit(bounds.Size, 640);
            using var thumbnail = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(thumbnail))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(source, new Rectangle(Point.Empty, size));
                var cursor = Cursor.Position;
                if (bounds.Contains(cursor))
                {
                    var x = (cursor.X - bounds.X) * size.Width / bounds.Width;
                    var y = (cursor.Y - bounds.Y) * size.Height / bounds.Height;
                    Point[] marker = [new(x, y), new(x, y + 14), new(x + 4, y + 10), new(x + 10, y + 10)];
                    graphics.FillPolygon(Brushes.White, marker);
                    graphics.DrawPolygon(Pens.Black, marker);
                }
            }
            using var output = new MemoryStream();
            var jpeg = ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
            using var options = new EncoderParameters(1);
            options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 55L);
            thumbnail.Save(output, jpeg, options);
            return output.Length is > 0 and <= MaxFrameBytes && IsInteractive() ? output.ToArray() : null;
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException)
        {
            return null;
        }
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
}

internal sealed class PreviewTicket
{
    private readonly long expires = Environment.TickCount64 + 10_000;
    private int consumed;
    public string Value { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public bool TryConsume(string? candidate) =>
        candidate == Value && Environment.TickCount64 < expires && Interlocked.Exchange(ref consumed, 1) == 0;
}
