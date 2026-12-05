using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

internal sealed class DisplayRestoration : IDisposable
{
    internal sealed record Journal(string Id, int Owner, long OwnerStarted, DisplayConfiguration Original,
        DisplayConfiguration Proposed, DisplayConfiguration? Applied = null);

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCController", "display-restoration");
    private static readonly string Pending = Path.Combine(Folder, "pending.json");
    private const string RecoveryStartup = "PCControllerDisplayRecovery";
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string id;
    private readonly Process supervisor;
    private long lastRenewed;
    private bool stopped;

    private DisplayRestoration(string id, Process supervisor)
    {
        this.id = id;
        this.supervisor = supervisor;
    }

    public bool Running => !stopped && !supervisor.HasExited;
    public string Id => id;

    private static string SignalPath(string id, string name) => Path.Combine(Folder, id + "." + name);

    public static async Task<DisplayRestoration?> StartAsync(string id, DisplayConfiguration original,
        DisplayConfiguration proposed, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Folder);
        using var owner = Process.GetCurrentProcess();
        var journal = new Journal(id, owner.Id, owner.StartTime.ToUniversalTime().Ticks, original, proposed);
        var draft = SignalPath(id, "draft");
        Write(draft, journal);
        try { File.Move(draft, Pending); }
        catch (IOException) when (File.Exists(Pending))
        {
            File.Delete(draft);
            return null;
        }
        var supervisor = Launch();
        if (supervisor is null)
        {
            File.Delete(Pending);
            return null;
        }
        var restoration = new DisplayRestoration(id, supervisor);
        var adopted = false;
        try
        {
            // No change is allowed until the child has verified its recovery record.
            for (var i = 0; i < 32 && restoration.Running; i++)
            {
                if (File.Exists(SignalPath(id, "ready")))
                {
                    restoration.Renew();
                    File.WriteAllText(SignalPath(id, "start"), "");
                    for (var step = 0; step < 48 && restoration.Running; step++)
                    {
                        if (File.Exists(SignalPath(id, "applied")))
                        {
                            cancellation.ThrowIfCancellationRequested();
                            adopted = true;
                            return restoration;
                        }
                        await Task.Delay(125, cancellation);
                        restoration.Renew();
                    }
                    break;
                }
                await Task.Delay(125, cancellation);
            }
            return null;
        }
        finally
        {
            if (!adopted) restoration.Dispose();
        }
    }

    public void Renew()
    {
        var now = Environment.TickCount64;
        if (!Running || now - Interlocked.Read(ref lastRenewed) < 650) return;
        Interlocked.Exchange(ref lastRenewed, now);
        Touch("lease");
    }

    public void Confirm() => Touch("confirmed");

    private void Touch(string signal)
    {
        try { File.WriteAllText(SignalPath(id, signal), ""); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (stopped) return;
        stopped = true;
        Touch("stop");
        if (supervisor.HasExited) LaunchRecovery();
        supervisor.Dispose();
    }

    public static void LaunchRecovery()
    {
        if (File.Exists(Pending)) Launch()?.Dispose();
    }

    private static Process? Launch()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return null;
            var process = new ProcessStartInfo(exe) { CreateNoWindow = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                process.ArgumentList.Add(FrameworkEntry());
            process.ArgumentList.Add("--display-guardian");
            return Process.Start(process);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static void Write(string path, Journal journal)
    {
        var temporary = path + ".tmp";
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, journal);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    public static void Guard()
    {
        using var gate = new Mutex(true, @"Local\PCController.DisplayGuard." + Environment.UserName, out var first);
        if (!first) return;
        try
        {
            if (!File.Exists(Pending)) return;
            var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(Pending));
            if (journal is null || !Guid.TryParseExact(journal.Id, "N", out _)) return;
            var id = journal.Id;
            bool Signal(string signal) => File.Exists(SignalPath(id, signal));
            void Mark(string signal) => File.WriteAllText(SignalPath(id, signal), "");
            void Record(string detail) => Trace.TraceWarning("PC Controller display recovery: {0}", detail);
            if (journal.Applied is null && !Signal("changing") && OwnerAlive(journal))
            {
                if (!Signal("stop") && DisplayConfiguration.Current() is { } current && journal.Original.Matches(current))
                {
                    Mark("ready");
                    var start = Stopwatch.StartNew();
                    while (start.ElapsedMilliseconds < 5000 && OwnerAlive(journal) && !Signal("stop") && !Signal("start"))
                        Thread.Sleep(100);
                    if (Signal("start") && !Signal("stop") && OwnerAlive(journal) && ScreenPreview.IsInteractive() &&
                        DisplayConfiguration.Current() is { } before && journal.Original.Matches(before) && ArmStartup())
                    {
                        // Persist intent before the physical monitor can change.
                        journal = journal with { Applied = journal.Proposed };
                        Write(Pending, journal);
                        Mark("changing");
                        var changed = journal.Proposed.Set();
                        if (changed && DisplayConfiguration.Current() is { } live &&
                            journal.Original.SameTopology(live))
                        {
                            journal = journal with { Applied = live };
                            Write(Pending, journal);
                            var multiple = journal.Proposed.ChangedModes(journal.Original) > 1;
                            if (journal.Proposed.MatchesProposal(live, multiple))
                            {
                                Mark("applied");
                                var trial = Stopwatch.StartNew();
                                while (OwnerAlive(journal) && !Signal("stop") && ScreenPreview.IsInteractive() &&
                                    HasLease(File.GetLastWriteTimeUtc(SignalPath(id, "lease")), DateTime.UtcNow) &&
                                    (Signal("confirmed") || trial.ElapsedMilliseconds < 20000))
                                {
                                    if (DisplayConfiguration.Current() is not { } active || !live.Matches(active)) break;
                                    Thread.Sleep(250);
                                }
                            }
                            else
                            {
                                var difference = journal.Proposed.Difference(live, allowDriverScaling: true,
                                    allowDriverPosition: multiple);
                                Record($"El controlador ajustó la configuración: {difference}.");
                                File.WriteAllText(Path.Combine(Folder, "last-problem.txt"), difference ?? "");
                            }
                        }
                        else File.WriteAllText(Path.Combine(Folder, "last-problem.txt"),
                            "El controlador no aplicó el modo propuesto o cambió la topología.");
                    }
                    else File.WriteAllText(Path.Combine(Folder, "last-problem.txt"), "La configuración o la autorización cambió antes de iniciar.");
                }
                else File.WriteAllText(Path.Combine(Folder, "last-problem.txt"), "La configuración original cambió antes de preparar el supervisor.");
            }
            // Keep the journal when the original monitors are unavailable, including across restarts.
            for (;;)
            {
                if (DisplayConfiguration.Current() is { } current && journal.Original.SameTopology(current))
                {
                    if (journal.Original.Matches(current) || journal.Applied is null)
                        break;
                    if (!journal.Applied.Matches(current))
                    {
                        File.Move(Pending, SignalPath(id, "conflict.json"), overwrite: true);
                        ClearStartup();
                        Cleanup(id);
                        return;
                    }
                    if (journal.Original.Set() && DisplayConfiguration.Current() is { } restored && journal.Original.Matches(restored))
                        break;
                }
                Thread.Sleep(700);
            }
            File.Delete(Pending);
            ClearStartup();
            Cleanup(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Trace.TraceWarning("PC Controller display recovery: {0}", error.Message);
        }
    }

    private static bool ArmStartup()
    {
        var executable = Environment.ProcessPath;
        if (executable is null) return false;
        var framework = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $" \"{FrameworkEntry()}\"" : "";
        using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
        if (key is null) return false;
        key.SetValue(RecoveryStartup, $"\"{executable}\"{framework} --display-guardian");
        return true;
    }

    private static string FrameworkEntry() => Path.GetFullPath(Environment.GetCommandLineArgs()[0]);

    private static void ClearStartup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupKey, writable: true);
        key?.DeleteValue(RecoveryStartup, throwOnMissingValue: false);
    }

    internal static bool HasLease(DateTime written, DateTime now) =>
        written <= now && now - written < TimeSpan.FromSeconds(8);

    private static bool OwnerAlive(Journal journal)
    {
        try
        {
            using var owner = Process.GetProcessById(journal.Owner);
            return !owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == journal.OwnerStarted;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void Cleanup(string id)
    {
        foreach (var signal in new[] { "ready", "start", "changing", "applied", "confirmed", "stop", "lease" })
            File.Delete(SignalPath(id, signal));
    }
}
