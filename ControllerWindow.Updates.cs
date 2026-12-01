using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

internal sealed partial class ControllerWindow
{
    private static readonly Uri UpdateOrigin = new("https://pc-controller.jhondgomez.com");
    private static readonly Version InstalledVersion = typeof(ControllerWindow).Assembly.GetName().Version!;
    private static readonly HttpClient UpdateClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 16 * 1024,
    };
    private static readonly string UpdateFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCController", "updates");
    private static bool IsInstalled => File.Exists(Path.Combine(AppContext.BaseDirectory, "PCController.installed"));

    private readonly Button updateButton = ActionButton("Actualizar");
    private readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 30 * 60 * 1000 };
    private readonly System.Windows.Forms.Timer deferredUpdate = new() { Interval = 15_000 };
    private readonly CancellationTokenSource updateLifetime = new();
    private DesktopRelease? availableRelease;
    private DesktopRelease? downloadedRelease;
    private string[] restartArguments = [];
    private bool checkingUpdates;
    private bool installingUpdate;
    private Func<bool>? hasActiveController;

    internal void MonitorRemoteActivity(Func<bool> isActive) => hasActiveController = isActive;

    private async Task CheckForUpdatesAsync(bool manual = false)
    {
        if (checkingUpdates || installingUpdate) return;
        checkingUpdates = true;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(UpdateOrigin, "/updates.json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await UpdateClient.SendAsync(request, updateLifetime.Token);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(updateLifetime.Token));
            if (IsDisposed) return;
            var root = document.RootElement;
            if (root.GetProperty("schema").GetInt32() != 1) throw new JsonException("Unsupported catalog.");
            var release = DesktopRelease.Parse(root.GetProperty("windows"));
            availableRelease = release.Version > InstalledVersion ? release : null;
            updateButton.Visible = availableRelease is not null;
            if (availableRelease is null)
            {
                deferredUpdate.Stop();
                if (manual) MessageBox.Show(this, "Tienes la última versión disponible.", Text);
                return;
            }
            updateButton.Text = IsInstalled ? $"Actualizar a {release.Number}" :
                release.IsInstaller ? "Instalar PC Controller" : $"Actualizar a {release.Number}";
            if (IsInstalled) await ApplyAvailableUpdateAsync(manual);
            else if (manual) await ShowUpdateAsync();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            if (manual && !IsDisposed) MessageBox.Show(this, "No se pudo consultar la versión. Inténtalo más tarde.", Text);
        }
        finally { checkingUpdates = false; }
    }

    private async Task ShowUpdateAsync()
    {
        if (availableRelease is not { } release) return;
        if (IsInstalled)
        {
            await ApplyAvailableUpdateAsync(manual: true);
            return;
        }
        var question = release.IsInstaller
            ? "Descarga el instalador una vez para recibir las siguientes actualizaciones automáticamente."
            : "¿Descargar el nuevo ejecutable?";
        var message = $"Está disponible PC Controller {release.Number}.\n\n{release.Notes}\n\n{question}";
        if (MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { Process.Start(new ProcessStartInfo(DownloadAddress(release).AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { MessageBox.Show(this, "No se pudo abrir el navegador.", Text); }
    }

    private bool RemoteInUse() => pending is not null || hasActiveController?.Invoke() == true;

    private async Task ApplyAvailableUpdateAsync(bool manual = false)
    {
        if (installingUpdate || availableRelease is not { IsInstaller: true } release || !IsInstalled) return;
        var attempt = Path.Combine(UpdateFolder, $"attempt-{release.Number}");
        var package = Path.Combine(UpdateFolder, "PCController-Setup.exe");
        try
        {
            if (!manual && File.Exists(attempt) && DateTime.UtcNow - File.GetLastWriteTimeUtc(attempt) < TimeSpan.FromHours(2))
            {
                deferredUpdate.Stop();
                return;
            }
            if (RemoteInUse())
            {
                updateButton.Text = "Actualizar al desconectar";
                deferredUpdate.Start();
                return;
            }
            deferredUpdate.Stop();
            installingUpdate = true;
            updateButton.Enabled = false;
            updateButton.Text = "Descargando actualización…";
            if (downloadedRelease != release || !File.Exists(package))
            {
                await DesktopRelease.DownloadAsync(UpdateClient, DownloadAddress(release), release, package, updateLifetime.Token);
                downloadedRelease = release;
            }
            if (IsDisposed) return;
            if (RemoteInUse())
            {
                updateButton.Text = "Actualizar al desconectar";
                deferredUpdate.Start();
                return;
            }
            var start = new ProcessStartInfo(package) { UseShellExecute = false, CreateNoWindow = true };
            var arguments = Visible ? restartArguments : [.. restartArguments, "--tray"];
            foreach (var value in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART",
                $"/DIR={Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)}", $"/APP_PID={Environment.ProcessId}",
                $"/APP_ARGS={string.Join(" ", arguments)}" })
                start.ArgumentList.Add(value);
            File.WriteAllText(attempt, "");
            using var setup = Process.Start(start) ?? throw new InvalidOperationException("Installer did not start.");
            exiting = true;
            Close();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException
            or OperationCanceledException or Win32Exception or InvalidOperationException)
        {
            if (IsDisposed) return;
            updateButton.Text = "Reintentar actualización";
            if (manual) MessageBox.Show(this, "No se pudo preparar la actualización. Puedes reintentar.", Text);
        }
        finally
        {
            installingUpdate = false;
            if (!IsDisposed) updateButton.Enabled = true;
        }
    }

    private static Uri DownloadAddress(DesktopRelease release) => new(UpdateOrigin, $"/descargas/windows/{release.Number}");
}
