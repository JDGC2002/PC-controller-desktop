using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[SupportedOSPlatform("windows")]
internal sealed record DisplayConfiguration(byte[] Paths, byte[] Modes, string[] Sources, string[] Targets, uint?[] Color,
    uint?[] Dpi)
{
    private const int PathSize = 72;
    private const int ModeSize = 64;
    private const uint Supplied = 0x20;
    private const uint Validate = 0x40;
    private const uint Apply = 0x80;

    private int Count => Paths.Length / PathSize;
    private int Index(int path) => checked((int)Read(Paths, path * PathSize + 12));

    public static DisplayConfiguration? Current()
    {
        const uint active = 2;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(active, out var paths, out var modes) != 0 ||
                paths is 0 or > 64 || modes is 0 or > 256) return null;
            var pathData = new byte[paths * PathSize];
            var modeData = new byte[modes * ModeSize];
            var result = QueryDisplayConfig(active, ref paths, pathData, ref modes, modeData, IntPtr.Zero);
            if (result == 122) continue;
            if (result != 0) return null;
            var names = new string[paths];
            var targets = new string[paths];
            var color = new uint?[paths];
            var dpi = new uint?[paths];
            for (var i = 0; i < paths; i++)
            {
                var start = i * PathSize;
                var modeIndex = Read(pathData, start + 12);
                if (modeIndex >= modes || Read(modeData, (int)modeIndex * ModeSize) != 1) return null;
                var source = DeviceInfo(1, 84, pathData.AsSpan(start, 12));
                var target = DeviceInfo(2, 420, pathData.AsSpan(start + 20, 12));
                if (source is null || target is null) return null;
                names[i] = Decode(source, 20, 64);
                targets[i] = Decode(target, 164, 256);
                if (names[i].Length == 0 || targets[i].Length == 0) return null;
                var advanced = DeviceInfo(9, 32, pathData.AsSpan(start + 20, 12));
                color[i] = advanced is null ? null : Read(advanced, 20) & 7;
                var sourceMode = (int)modeIndex * ModeSize + 16;
                var position = new Point(unchecked((int)Read(modeData, sourceMode + 12)),
                    unchecked((int)Read(modeData, sourceMode + 16)));
                var monitor = MonitorFromPoint(position, 0);
                if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var effectiveDpi, out _) == 0)
                    dpi[i] = effectiveDpi;
            }
            return new(pathData[..((int)paths * PathSize)], modeData[..((int)modes * ModeSize)], names, targets, color, dpi);
        }
        return null;
    }

    private static string Decode(byte[] data, int offset, int length) =>
        System.Text.Encoding.Unicode.GetString(data, offset, length).Split('\0', 2)[0];

    private static byte[]? DeviceInfo(uint type, int size, ReadOnlySpan<byte> identity)
    {
        var packet = new byte[size];
        Write(packet, 0, type);
        Write(packet, 4, (uint)size);
        identity.CopyTo(packet.AsSpan(8));
        return DisplayConfigGetDeviceInfo(packet) == 0 ? packet : null;
    }

    public Rectangle Bounds(int path)
    {
        var start = Index(path) * ModeSize + 16;
        return new(unchecked((int)Read(Modes, start + 12)), unchecked((int)Read(Modes, start + 16)),
            checked((int)Read(Modes, start)), checked((int)Read(Modes, start + 4)));
    }

    public int FindSource(string device) => Array.FindIndex(Sources, source => source == device);

    public string Describe(int path)
    {
        var size = Bounds(path);
        int start = path * PathSize;
        var numerator = Read(Paths, start + 48);
        var denominator = Read(Paths, start + 52);
        return denominator == 0 ? $"{size.Width} × {size.Height}" :
            $"{size.Width} × {size.Height} · {(double)numerator / denominator:0.##} Hz";
    }

    public DisplayConfiguration? Propose(int path, double aspect)
    {
        if (Sources.Distinct().Count() != Count || Targets.Distinct().Count() != Count ||
            !CanApply(Validate)) return null;
        var before = Bounds(path);
        var available = new HashSet<Size>();
        for (var index = 0; index < 1024; index++)
        {
            var mode = new byte[220];
            BinaryPrimitives.WriteUInt16LittleEndian(mode.AsSpan(68), (ushort)mode.Length);
            if (!EnumDisplaySettings(Sources[path], index, mode)) break;
            var width = (int)Read(mode, 172);
            var height = (int)Read(mode, 176);
            if (width >= 960 && height >= 540 && width <= before.Width && height <= before.Height &&
                (width < before.Width || height < before.Height)) available.Add(new(width, height));
        }
        foreach (var mode in available.OrderBy(size =>
            Math.Abs(Math.Log((double)size.Width / size.Height / aspect)) +
            .25 * Math.Abs(Math.Log(size.Height / 800d))))
        {
            var changed = Modes.ToArray();
            var start = Index(path) * ModeSize + 16;
            Write(changed, start, (uint)mode.Width);
            Write(changed, start + 4, (uint)mode.Height);
            var paths = Paths.ToArray();
            Write(paths, path * PathSize + 44, 4); // Preserve aspect ratio when scaling to the original signal.
            var proposal = this with { Modes = changed, Paths = paths };
            if (proposal.CanApply(Validate)) return proposal;
        }
        return null;
    }

    public (DisplayConfiguration Mode, int Count, int FirstChanged) ProposeGroup(
        IEnumerable<int> authorized, double aspect)
    {
        var candidate = this;
        var count = 0;
        var first = -1;
        foreach (var index in authorized.Distinct())
        {
            if (index < 0 || index >= Count || candidate.Propose(index, aspect) is not { } next) continue;
            candidate = next;
            if (count == 0) first = index;
            count++;
        }
        return (candidate, count, first);
    }

    public bool SameTopology(DisplayConfiguration other)
    {
        if (Sources.Length != other.Sources.Length) return false;
        for (var i = 0; i < Count; i++)
        {
            var index = Array.IndexOf(other.Targets, Targets[i]);
            if (index < 0 || Sources[i] != other.Sources[index]) return false;
        }
        return true;
    }

    public bool Matches(DisplayConfiguration other)
        => Difference(other) is null;

    public bool MatchesProposal(DisplayConfiguration other, bool multiple = false)
        => Difference(other, allowDriverScaling: true, allowDriverPosition: multiple) is null;

    public int ChangedModes(DisplayConfiguration original) => Enumerable.Range(0, Count).Count(index =>
        Bounds(index).Size != original.Bounds(original.FindSource(Sources[index])).Size);

    internal string? Difference(DisplayConfiguration other, bool allowDriverScaling = false, bool allowDriverPosition = false)
    {
        if (!SameTopology(other)) return "topología";
        for (var i = 0; i < Count; i++)
        {
            var j = Array.IndexOf(other.Targets, Targets[i]);
            var a = Paths.AsSpan(i * PathSize);
            var b = other.Paths.AsSpan(j * PathSize);
            var expected = Bounds(i);
            var observed = other.Bounds(j);
            if (expected.Size != observed.Size || !allowDriverPosition && expected.Location != observed.Location)
                return $"{Sources[i]} dimensiones o posición ({expected} / {observed})";
            if (allowDriverPosition)
            {
                for (var k = 0; k < i; k++)
                {
                    var before = Bounds(k).Location;
                    var after = other.Bounds(Array.IndexOf(other.Targets, Targets[k])).Location;
                    if ((long)(expected.X - before.X) * (observed.X - after.X) < 0 ||
                        (long)(expected.Y - before.Y) * (observed.Y - after.Y) < 0)
                        return $"{Sources[i]} cambió de lado respecto de otro monitor";
                }
            }
            if (Color[i] != other.Color[j]) return $"{Sources[i]} color";
            if (Dpi[i] != other.Dpi[j]) return $"{Sources[i]} DPI ({Dpi[i]} / {other.Dpi[j]})";
            if (!a.Slice(40, 4).SequenceEqual(b.Slice(40, 4)) ||
                !a.Slice(48, 12).SequenceEqual(b.Slice(48, 12)) ||
                (!allowDriverScaling || Read(Paths, i * PathSize + 44) != 4) &&
                    !a.Slice(44, 4).SequenceEqual(b.Slice(44, 4)))
                return $"{Sources[i]} ruta de salida ({Convert.ToHexString(a.Slice(40, 20))} / {Convert.ToHexString(b.Slice(40, 20))})";
            if (!TargetSignal(i).SequenceEqual(other.TargetSignal(j))) return $"{Sources[i]} temporización de salida";
        }
        return null;
    }

    private ReadOnlySpan<byte> TargetSignal(int path)
    {
        var index = Read(Paths, path * PathSize + 32);
        return index < Modes.Length / ModeSize
            ? Modes.AsSpan((int)index * ModeSize + 16, 48)
            : ReadOnlySpan<byte>.Empty;
    }

    public bool Set() => CanApply(Apply);

    private bool CanApply(uint operation) =>
        SetDisplayConfig((uint)Count, Paths, (uint)(Modes.Length / ModeSize), Modes, Supplied | operation) == 0;

    private static uint Read(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static void Write(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] byte[] paths,
        ref uint modeCount, [Out] byte[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, byte[] paths, uint modeCount, byte[] modes, uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] request);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string device, int index, [In, Out] byte[] mode);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
}
