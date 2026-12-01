using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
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
    private readonly Button updateButton = ActionButton("Actualizar");
    private readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 30 * 60 * 1000 };
    private string? availableVersion;
    private string? availableNotes;
    private string? notifiedVersion;
    private bool checkingUpdates;

    private async Task CheckForUpdatesAsync(bool manual = false)
    {
        if (checkingUpdates) return;
        checkingUpdates = true;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(UpdateOrigin, "/updates.json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await UpdateClient.SendAsync(request);
            if (IsDisposed) return;
            if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (IsDisposed) return;
            var root = document.RootElement;
            if (root.GetProperty("schema").GetInt32() != 1) throw new JsonException();
            var release = root.GetProperty("windows");
            var version = release.GetProperty("version").GetString();
            if (!TryGetDownload(version, out _)) throw new JsonException();
            availableNotes = release.GetProperty("notes").GetString();
            availableVersion = version;

            var available = HasUpdate();
            updateButton.Visible = available;
            if (available)
            {
                updateButton.Text = $"Actualizar a {availableVersion}";
                if (!Visible && notifiedVersion != availableVersion)
                {
                    notifiedVersion = availableVersion;
                    tray.ShowBalloonTip(5000, "Actualización de PC Controller",
                        $"Ya puedes descargar la versión {availableVersion}.", ToolTipIcon.Info);
                }
            }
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

    private bool HasUpdate() => TryGetDownload(availableVersion, out _) &&
        Version.Parse(availableVersion! + ".0") > InstalledVersion;

    private void ShowUpdate()
    {
        if (!HasUpdate() || !TryGetDownload(availableVersion, out var download)) return;
        var message = $"Está disponible PC Controller {availableVersion}.\n\n{availableNotes}\n\n¿Descargar el nuevo ejecutable?";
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

}
