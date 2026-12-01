using System.Text.Json;
using Microsoft.Win32;

internal sealed class DesktopPreferences
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "PCController";
    private readonly string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppName, "preferences.json");

    public bool RememberPower { get; private set; }
    public bool InitialPower { get; private set; }

    public DesktopPreferences()
    {
        try
        {
            if (!File.Exists(file)) return;
            var data = JsonSerializer.Deserialize<PowerPreference>(File.ReadAllText(file));
            RememberPower = data?.Remember == true;
            InitialPower = RememberPower && data?.Enabled == true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // The safe default requires local permission for this run.
        }
    }

    public void SavePower(bool remember, bool enabled)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(new PowerPreference(remember, remember && enabled)));
        File.Move(file + ".tmp", file, overwrite: true);
        RememberPower = remember;
        InitialPower = remember && enabled;
    }

    public static bool StartAtSignIn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(AppName) is string;
        }
    }

    public static void SetStartAtSignIn(bool value, AccessNetwork network)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!value)
        {
            key.DeleteValue(AppName, throwOnMissingValue: false);
            return;
        }
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Ruta del ejecutable no disponible.");
        var arguments = network.LaunchArguments;
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments = [$"\"{typeof(DesktopPreferences).Assembly.Location}\"", .. arguments];
        key.SetValue(AppName, string.Join(" ", [$"\"{executable}\"", .. arguments, "--tray"]));
    }

    private sealed record PowerPreference(bool Remember, bool Enabled);
}
