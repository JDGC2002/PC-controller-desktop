using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

internal sealed partial class ControllerWindow
{
    private static readonly Uri UpdateOrigin = new("https://pc-controller.jhondgomez.com");
    private static readonly Version InstalledVersion = typeof(ControllerWindow).Assembly.GetName().Version!;
    private static readonly HttpClient UpdateClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 16 * 1024,
    };
    private static readonly string UpdateCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCController", "updates.json");

    private readonly Button updateButton = ActionButton("Actualizar");
    private readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 30 * 60 * 1000 };
    private UpdateCache updateCache = ReadUpdateCache();
    private bool checkingUpdates;

    private async Task CheckForUpdatesAsync(bool manual = false)
    {
        if (checkingUpdates) return;
        checkingUpdates = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (manual || now < updateCache.CheckedAt || now - updateCache.CheckedAt >= TimeSpan.FromDays(1))
            {
                using var response = await UpdateClient.GetAsync(new Uri(UpdateOrigin, "/updates.json"));
                if (IsDisposed) return;
                if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = document.RootElement;
                if (root.GetProperty("schema").GetInt32() != 1) throw new JsonException();
                var release = root.GetProperty("windows");
                var version = release.GetProperty("version").GetString();
                if (!TryGetDownload(version, out _)) throw new JsonException();
                updateCache = new(now, version, release.GetProperty("notes").GetString());
                SaveUpdateCache();
            }

            var available = HasUpdate();
            updateButton.Visible = available;
            if (available) updateButton.Text = $"Actualizar a {updateCache.Version}";
            if (manual)
            {
                if (available) ShowUpdate();
                else MessageBox.Show(this, "Tienes la última versión disponible.", Text);
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            if (manual && !IsDisposed) MessageBox.Show(this, "No se pudo consultar la versión. Inténtalo más tarde.", Text);
        }
        finally { checkingUpdates = false; }
    }

    private bool HasUpdate() => TryGetDownload(updateCache.Version, out _) &&
        Version.Parse(updateCache.Version! + ".0") > InstalledVersion;

    private void ShowUpdate()
    {
        if (!HasUpdate() || !TryGetDownload(updateCache.Version, out var download)) return;
        var notes = updateCache.Notes;
        var message = $"Está disponible PC Controller {updateCache.Version}.\n\n{notes}\n\n¿Descargar el nuevo ejecutable?";
        if (MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { Process.Start(new ProcessStartInfo(download!.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { MessageBox.Show(this, "No se pudo abrir el navegador.", Text); }
    }

    private static bool TryGetDownload(string? version, out Uri? url)
    {
        url = null;
        if (version == null || !Version.TryParse(version, out var parsed) || parsed.Build < 0 ||
            parsed.Revision >= 0 || parsed.ToString(3) != version) return false;
        url = new Uri(UpdateOrigin, $"/descargas/windows/{version}");
        return true;
    }

    private static UpdateCache ReadUpdateCache()
    {
        try { return JsonSerializer.Deserialize<UpdateCache>(File.ReadAllText(UpdateCachePath)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void SaveUpdateCache()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UpdateCachePath)!);
            File.WriteAllText(UpdateCachePath, JsonSerializer.Serialize(updateCache));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed record UpdateCache(DateTimeOffset CheckedAt = default, string? Version = null, string? Notes = null);
}
