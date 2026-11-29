using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Makaretu.Dns;
using Microsoft.AspNetCore.Server.Kestrel.Core;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var args = Environment.GetCommandLineArgs();
        var port = args.Length == 3 && args[1] == "--port" &&
            int.TryParse(args[2], out var requestedPort) && requestedPort is >= 1024 and <= 65535
            ? requestedPort : 45873;
        using var mutex = new Mutex(true, $@"Local\PCController.Desktop.{port}", out var first);
        if (!first) return;

        ApplicationConfiguration.Initialize();
        var store = new PairingStore();
        using var window = new ControllerWindow(store, port);
        var server = new ControllerServer(store, window);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxConcurrentConnections = 24;
            options.Listen(IPAddress.Any, port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                listener.UseHttps(store.Certificate);
            });
        });
        var app = builder.Build();
        app.UseWebSockets();
        app.Map("/control", server.ConnectAsync);
        try
        {
            app.StartAsync().GetAwaiter().GetResult();
        }
        catch (IOException)
        {
            MessageBox.Show($"No se pudo abrir el puerto {port}. Comprueba que solo haya una instancia abierta.",
                "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        using var discovery = new ServiceDiscovery();
        try
        {
            if (port == 45873)
                discovery.Advertise(new ServiceProfile(Environment.MachineName, "_pccontroller._tcp", (ushort)port));
        }
        catch (SocketException)
        {
            window.ShowDiscoveryUnavailable();
        }
        try
        {
            Application.Run(window);
        }
        finally
        {
            server.Stop();
            app.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

internal sealed class ControllerWindow : Form
{
    private readonly PairingStore store;
    private readonly Label request = new() { AutoSize = true, Text = "Esperando solicitudes…" };
    private readonly ListBox devices = new() { Width = 425, Height = 100, DisplayMember = "Name" };
    private readonly Button accept = new() { Text = "Aceptar", Enabled = false };
    private readonly Button reject = new() { Text = "Rechazar", Enabled = false };
    private readonly Label discoveryStatus = new() { AutoSize = true, Text = "Descubrimiento en la red local activo" };
    private TaskCompletionSource<bool>? pending;
    private readonly System.Windows.Forms.Timer pairingExpiry = new() { Interval = 60_000 };
    private readonly NotifyIcon tray;
    private readonly CheckBox allowPower = new() { Text = "Permitir apagar, reiniciar y suspender desde el móvil", AutoSize = true };
    private volatile bool powerEnabled;
    public bool PowerEnabled => powerEnabled;
    private bool exiting;

    public ControllerWindow(PairingStore store, int port)
    {
        this.store = store;
        Text = "PC Controller";
        ClientSize = new Size(490, 450);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 11);
        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            Padding = new Padding(22), WrapContents = false, AutoScroll = true
        };
        layout.Controls.Add(new Label { Text = Environment.MachineName, Font = new Font(Font, FontStyle.Bold), AutoSize = true });
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        layout.Controls.Add(new Label { Text = $"Conexión manual: {string.Join(" / ", addresses)} · puerto {port}", AutoSize = true, MaximumSize = new Size(435, 0) });
        layout.Controls.Add(discoveryStatus);
        layout.Controls.Add(request);
        var actions = new FlowLayoutPanel { AutoSize = true };
        actions.Controls.AddRange([accept, reject]);
        layout.Controls.Add(actions);
        layout.Controls.Add(new Label { Text = "Celulares vinculados", AutoSize = true });
        layout.Controls.Add(devices);
        var revoke = new Button { Text = "Quitar acceso", AutoSize = true };
        revoke.Click += (_, _) =>
        {
            if (devices.SelectedItem is PairedDevice device) store.Revoke(device.TokenHash);
        };
        layout.Controls.Add(revoke);
        layout.Controls.Add(allowPower);
        allowPower.CheckedChanged += (_, _) => powerEnabled = allowPower.Checked;
        var exit = new Button { Text = "Salir de PC Controller", AutoSize = true };
        exit.Click += (_, _) => { exiting = true; Close(); };
        layout.Controls.Add(exit);
        Controls.Add(layout);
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
        menu.Items.Add("Salir", null, (_, _) => { exiting = true; Close(); });
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "PC Controller", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => Reveal();
        FormClosing += (_, args) =>
        {
            if (!exiting && args.CloseReason == CloseReason.UserClosing) { args.Cancel = true; Hide(); }
        };
        FormClosed += (_, _) =>
        {
            CompletePending(false);
            pairingExpiry.Dispose();
            tray.Dispose();
        };
        _ = Handle;
    }

    public void ShowDiscoveryUnavailable() => discoveryStatus.Text = "Usa la dirección IP para conectar.";

    public async Task<bool> ApproveAsync(string name, string code, CancellationToken cancellation)
    {
        if (IsDisposed) return false;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await InvokeAsync(() =>
        {
            if (pending != null || cancellation.IsCancellationRequested) { answer.TrySetResult(false); return; }
            pending = answer;
            pairingExpiry.Start();
            request.Text = $"{name} solicita acceso.\nComprueba el código: {code}";
            accept.Enabled = reject.Enabled = true;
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
        accept.Enabled = reject.Enabled = false;
        request.Text = "Esperando solicitudes…";
        current?.TrySetResult(approved);
    }

    private void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    private void RefreshDevices()
    {
        devices.Items.Clear();
        devices.Items.AddRange(store.Devices.Cast<object>().ToArray());
    }
}
