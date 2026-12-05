using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        var args = Environment.GetCommandLineArgs()[1..];
        if (args is ["--display-guardian"])
        {
            DisplayRestoration.Guard();
            return;
        }
        var selection = AccessSelection.Load();
        AccessNetwork network;
        try { network = AccessNetwork.Parse(args, selection, resolveAddresses: false); }
        catch (ArgumentException error)
        {
            MessageBox.Show(error.Message, "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        using var mutex = new Mutex(true, $@"Local\PCController.Desktop.{network.Port}", out var first);
        if (!first) return;
        DisplayRestoration.LaunchRecovery();

        try { DesktopPreferences.MigrateStartAtSignIn(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }

        var store = new PairingStore();
        using var window = new ControllerWindow(store, network, selection);
        using var desktop = new ApplicationContext(window);
        using var host = new NetworkHost(store, window);
        using var shutdown = new CancellationTokenSource();
        using var refresh = new SemaphoreSlim(0, 1);
        AccessSelection? displayed = null;
        window.MonitorRemoteActivity(() => host.HasActiveController);
        window.SelectionChanged += updated =>
        {
            Volatile.Write(ref selection, updated);
            if (refresh.CurrentCount == 0) refresh.Release();
        };
        var networkTask = Task.Run(async () =>
        {
            try
            {
                while (!shutdown.IsCancellationRequested)
                {
                    var requested = Volatile.Read(ref selection);
                    try
                    {
                        var next = AccessNetwork.Parse(args, requested);
                        var status = host.Update(next, requested != Volatile.Read(ref displayed), shutdown.Token);
                        if (status is not null && !shutdown.IsCancellationRequested)
                        {
                            window.BeginInvoke(() =>
                            {
                                if (!window.IsDisposed && requested == Volatile.Read(ref selection))
                                {
                                    window.UpdateNetwork(status.Network, status.Listening, status.Discovered);
                                    Volatile.Write(ref displayed, requested);
                                }
                            });
                        }
                    }
                    catch (Exception error) when (error is NetworkInformationException or SocketException)
                    {
                        // Windows can remove an adapter while its addresses are being queried.
                        System.Diagnostics.Trace.TraceWarning("PC Controller network refresh: {0}", error.Message);
                    }
                    catch (InvalidOperationException) when (window.IsDisposed || window.Disposing)
                    {
                        return;
                    }
                    await refresh.WaitAsync(TimeSpan.FromSeconds(3), shutdown.Token);
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        });
        if (!network.StartInTray) window.Show();
        // Application.Run(Form) would show the window even when Windows starts it at sign-in.
        try { Application.Run(desktop); }
        finally
        {
            shutdown.Cancel();
            networkTask.GetAwaiter().GetResult();
        }
    }
}

internal sealed partial class ControllerWindow : Form
{
    private readonly PairingStore store;
    private readonly DesktopPreferences preferences = new();
    private AccessSelection selection;
    public event Action<AccessSelection>? SelectionChanged;
    private readonly Label request = Caption("Esperando solicitudes…");
    private readonly Label pairingCode = Caption("", 16, "Consolas");
    private readonly Label pairingHint = Caption("Comprueba que el código es igual al del celular.");
    private readonly ListBox devices = new()
    {
        Height = 86, DisplayMember = nameof(PairedDevice.DisplayName), BorderStyle = BorderStyle.None,
        IntegralHeight = false, HorizontalScrollbar = true,
    };
    private readonly Button accept = ActionButton("Aceptar vínculo", primary: true);
    private readonly Button reject = ActionButton("Rechazar");
    private readonly Label discoveryStatus = Caption("Buscando red local…");
    private TaskCompletionSource<bool>? pending;
    private readonly System.Windows.Forms.Timer pairingExpiry = new() { Interval = 60_000 };
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem stopSharing = new("Detener vista de pantalla") { Enabled = false };
    private readonly CheckBox allowScreen = new ScreenPermissionCheckBox() { Text = "Permitir ver el monitor principal", AutoSize = true };
    private readonly Label sharingStatus = Caption("Vista de pantalla inactiva");
    private int sharingCount;
    private long previewEpoch;
    public long PreviewEpoch => Interlocked.Read(ref previewEpoch);
    private readonly CheckBox allowPower = new() { Text = "Permitir apagar, reiniciar y suspender desde el móvil", AutoSize = true };
    private readonly CheckBox rememberPower = new() { Text = "Recordar este permiso en el PC", AutoSize = true };
    // Each change increments the revision. The low bit also represents the current permission.
    private long powerState;
    public long PowerState => Interlocked.Read(ref powerState);
    public bool PowerEnabled => (PowerState & 1) != 0;
    private bool exiting;

    public ControllerWindow(PairingStore store, AccessNetwork network, AccessSelection selection)
    {
        this.store = store;
        this.selection = selection;
        restartArguments = network.LaunchArguments;
        Text = "PC Controller";
        Icon = BrandIcon;
        BuildInterface(network);
        accept.Click += (_, _) => CompletePending(true);
        reject.Click += (_, _) => CompletePending(false);
        pairingExpiry.Tick += (_, _) => CompletePending(false);
        store.Changed += () =>
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)RefreshDevices);
        };
        RefreshDevices();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir", null, (_, _) => Reveal());
        stopSharing.Click += (_, _) => Interlocked.Increment(ref previewEpoch);
        menu.Items.Add(stopSharing);
        menu.Items.Add("Buscar actualizaciones", null, async (_, _) =>
        {
            Reveal(checkUpdate: false);
            await CheckForUpdatesAsync(manual: true);
        });
        menu.Items.Add("Salir", null, (_, _) => { exiting = true; Close(); });
        tray = new NotifyIcon { Icon = BrandIcon, Text = "PC Controller", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => Reveal();
        FormClosing += (_, args) =>
        {
            if (!exiting && args.CloseReason == CloseReason.UserClosing) { args.Cancel = true; Hide(); }
        };
        FormClosed += (_, _) =>
        {
            updateTimer.Dispose();
            deferredUpdate.Dispose();
            updateLifetime.Cancel();
            updateLifetime.Dispose();
            CompletePending(false);
            pairingExpiry.Dispose();
            tray.Dispose();
        };
        _ = Handle;
        updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync();
        deferredUpdate.Tick += async (_, _) => await ApplyAvailableUpdateAsync();
        BeginInvoke((Action)(() => _ = CheckForUpdatesAsync()));
        updateTimer.Start();
    }

    private void SetPowerPreferences()
    {
        if (PowerEnabled != allowPower.Checked) Interlocked.Increment(ref powerState);
        try
        {
            if (preferences.RememberPower || rememberPower.Checked)
                preferences.SavePower(rememberPower.Checked, allowPower.Checked);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "No se pudo guardar el permiso de energía. Revisa los permisos de almacenamiento.",
                "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ConfigureSignIn(CheckBox start, AccessNetwork network)
    {
        try
        {
            start.Checked = DesktopPreferences.StartAtSignIn;
            start.Click += (_, _) =>
            {
                try { DesktopPreferences.SetStartAtSignIn(start.Checked, network); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
                {
                    start.Checked = !start.Checked;
                    MessageBox.Show(this, "Windows no pudo cambiar el inicio al entrar.",
                        "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            start.Enabled = false;
        }
    }

    public async Task<bool> ApproveAsync(string name, string code, CancellationToken cancellation)
    {
        if (IsDisposed) return false;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await InvokeAsync(() =>
        {
            if (pending != null || cancellation.IsCancellationRequested) { answer.TrySetResult(false); return; }
            pending = answer;
            pairingExpiry.Start();
            request.Text = $"{name} solicita acceso";
            pairingCode.Text = code;
            SetPairingVisible(true);
            Reveal();
        }, cancellation);
        try { return await answer.Task.WaitAsync(cancellation); }
        finally
        {
            if (!IsDisposed)
                BeginInvoke(() => { if (pending == answer) CompletePending(false); });
        }
    }

    private void CompletePending(bool approved)
    {
        var current = pending;
        pending = null;
        pairingExpiry.Stop();
        SetPairingVisible(false);
        request.Text = "Esperando solicitudes…";
        current?.TrySetResult(approved);
    }

    private void Reveal(bool checkUpdate = true)
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        if (checkUpdate) _ = CheckForUpdatesAsync();
    }
    private void RefreshDevices()
    {
        var selected = devices.SelectedItem as PairedDevice;
        var paired = store.Devices;
        devices.Items.Clear();
        devices.Items.AddRange(paired.Cast<object>().ToArray());
        if (selected is not null)
            devices.SelectedIndex = Array.FindIndex(paired, device => device.TokenHash == selected.TokenHash ||
                selected.InstallationId is not null && device.InstallationId == selected.InstallationId);
    }

    public void UpdateSharing(int change)
    {
        Interlocked.Add(ref sharingCount, change);
        if (!IsHandleCreated || IsDisposed) return;
        try
        {
            BeginInvoke(() =>
            {
                var active = Volatile.Read(ref sharingCount) > 0;
                stopSharing.Enabled = active;
                tray.Text = active ? "PC Controller · pantalla compartida" : "PC Controller";
                sharingStatus.Text = active ? "Compartiendo un monitor" : "Vista de pantalla inactiva";
                sharingStatus.ForeColor = active ? Accent : Muted;
            });
        }
        catch (InvalidOperationException) { }
    }
}
