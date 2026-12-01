internal sealed partial class ControllerWindow
{
    private static readonly Color Canvas = Color.FromArgb(16, 20, 27);
    private static readonly Color Side = Color.FromArgb(17, 24, 35);
    private static readonly Color Line = Color.FromArgb(40, 50, 65);
    private static readonly Color TextColor = Color.FromArgb(244, 246, 250);
    private static readonly Color Muted = Color.FromArgb(174, 187, 207);
    private static readonly Color Accent = Color.FromArgb(168, 201, 255);
    private static readonly Icon BrandIcon = LoadBrandIcon();
    private readonly FlowLayoutPanel pairingActions = ButtonRow();
    private readonly Label lanAddress = Caption("", 10, "Consolas");
    private readonly Label vpnAddress = Caption("", 10, "Consolas");
    private readonly Button copyLan = ActionButton("Copiar dirección");
    private readonly Button copyVpn = ActionButton("Copiar dirección privada");

    private void BuildInterface(AccessNetwork network)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(720, 618);
        MinimumSize = new Size(710, 450);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Canvas;
        ForeColor = TextColor;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var sidebar = Stack(Side);
        var content = Stack(Canvas);
        layout.Controls.Add(sidebar, 0, 0);
        layout.Controls.Add(content, 1, 0);
        Controls.Add(layout);

        using var mark = new Icon(BrandIcon, 32, 32);
        var logo = mark.ToBitmap();
        var brand = new PictureBox
        {
            Image = logo, Size = new Size(32, 32), Margin = new Padding(0, 0, 0, 12),
            SizeMode = PictureBoxSizeMode.Zoom, AccessibleName = "PC Controller",
        };
        brand.Disposed += (_, _) => logo.Dispose();
        sidebar.Controls.Add(brand);
        sidebar.Controls.Add(Section("EQUIPO LOCAL"));
        var machine = Caption(Environment.MachineName, 22);
        machine.AutoSize = false;
        machine.AutoEllipsis = true;
        machine.UseMnemonic = false;
        var mainNameFont = machine.Font;
        var compactNameFont = new Font(mainNameFont.FontFamily, 16, mainNameFont.Style);
        var nameTip = new ToolTip();
        nameTip.SetToolTip(machine, machine.Text);
        machine.Disposed += (_, _) => { nameTip.Dispose(); mainNameFont.Dispose(); compactNameFont.Dispose(); };
        sidebar.Controls.Add(machine);
        discoveryStatus.ForeColor = Accent;
        sidebar.Controls.Add(discoveryStatus);
        sidebar.Controls.Add(Section("DIRECCIÓN LOCAL", 23));
        sidebar.Controls.AddRange([lanAddress, copyLan]);
        var configure = ActionButton("Configurar conexión", primary: true);
        configure.Click += (_, _) => ConfigureNetwork(network.LaunchArguments);
        sidebar.Controls.Add(configure);
        sidebar.Controls.Add(Section("RED PRIVADA", 16));
        sidebar.Controls.AddRange([vpnAddress, copyVpn]);
        WireCopy(lanAddress, copyLan);
        WireCopy(vpnAddress, copyVpn);
        updateButton.Visible = false;
        updateButton.Click += async (_, _) => await ShowUpdateAsync();
        sidebar.Controls.Add(updateButton);

        content.Controls.Add(Section("VINCULACIÓN"));
        request.Font = new Font("Segoe UI", 13);
        request.MaximumSize = new Size(390, 0);
        pairingCode.ForeColor = Accent;
        pairingHint.ForeColor = Muted;
        content.Controls.AddRange([request, pairingHint, pairingCode, pairingActions]);
        pairingActions.Controls.AddRange([reject, accept]);
        SetPairingVisible(false);

        content.Controls.Add(Section("DISPOSITIVOS VINCULADOS", 19));
        devices.BackColor = Canvas;
        devices.ForeColor = TextColor;
        devices.AccessibleName = "Celulares vinculados";
        var deviceDetails = Caption("Selecciona un celular.");
        deviceDetails.ForeColor = Muted;
        content.Controls.Add(devices);
        content.Controls.Add(deviceDetails);
        var alias = ActionButton("Cambiar alias");
        var revoke = ActionButton("Quitar acceso");
        alias.Enabled = revoke.Enabled = false;
        allowScreen.Enabled = false;
        allowScreen.ForeColor = TextColor;
        var otherScreens = new ScreenPermissionCheckBox
        {
            Text = "Permitir también otros monitores", Enabled = false, AutoSize = true, ForeColor = TextColor,
        };
        var syncingScreenPermission = false;
        void SyncScreenPermission(PairedDevice? device)
        {
            syncingScreenPermission = true;
            allowScreen.Checked = device?.ShareScreen == true;
            otherScreens.Enabled = allowScreen.Checked;
            otherScreens.Checked = device?.ShareOtherScreens == true && allowScreen.Checked;
            syncingScreenPermission = false;
        }
        devices.SelectedIndexChanged += (_, _) =>
        {
            var selected = devices.SelectedItem as PairedDevice;
            alias.Enabled = revoke.Enabled = allowScreen.Enabled = selected is not null;
            SyncScreenPermission(selected);
            deviceDetails.Text = selected is null ? "Selecciona un celular." : selected.LastSeen is { } seen
                ? $"Última conexión: {seen.ToLocalTime():g}"
                : "Aún no se registró una conexión para este vínculo.";
        };
        alias.Click += (_, _) =>
        {
            if (devices.SelectedItem is PairedDevice selected) EditAlias(selected);
        };
        allowScreen.CheckedChanged += (_, _) =>
        {
            if (syncingScreenPermission || devices.SelectedItem is not PairedDevice device) return;
            try { store.SetScreenPermission(device.TokenHash, allowScreen.Checked); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SyncScreenPermission(device);
                MessageBox.Show(this, "No se pudo guardar el permiso de pantalla.",
                    "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        otherScreens.CheckedChanged += (_, _) =>
        {
            if (syncingScreenPermission || devices.SelectedItem is not PairedDevice device) return;
            try { store.SetOtherScreensPermission(device.TokenHash, otherScreens.Checked); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SyncScreenPermission(device);
                MessageBox.Show(this, "No se pudo guardar el permiso de pantalla.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        revoke.Click += (_, _) =>
        {
            if (devices.SelectedItem is PairedDevice device) store.Revoke(device.TokenHash);
        };
        var deviceActions = ButtonRow();
        deviceActions.Controls.AddRange([alias, revoke]);
        content.Controls.Add(deviceActions);
        sharingStatus.ForeColor = Muted;
        content.Controls.AddRange([allowScreen, otherScreens, sharingStatus]);

        content.Controls.Add(Section("ENERGÍA", 17));
        allowPower.Text = "Permitir controles de energía";
        allowPower.ForeColor = TextColor;
        allowPower.Margin = new Padding(0, 1, 0, 4);
        powerState = preferences.InitialPower ? 1 : 0;
        allowPower.Checked = PowerEnabled;
        rememberPower.Checked = preferences.RememberPower;
        rememberPower.ForeColor = TextColor;
        allowPower.CheckedChanged += (_, _) => SetPowerPreferences();
        rememberPower.CheckedChanged += (_, _) => SetPowerPreferences();
        content.Controls.AddRange([allowPower, rememberPower]);
        var hint = Caption("Suspender, reiniciar o apagar desde el celular.");
        hint.ForeColor = Muted;
        content.Controls.Add(hint);
        content.Controls.Add(Section("INICIO", 14));
        var start = new CheckBox { Text = "Abrir en la bandeja al entrar en Windows", AutoSize = true, ForeColor = TextColor };
        ConfigureSignIn(start, network);
        content.Controls.Add(start);
        var exit = ActionButton("Salir de PC Controller");
        exit.Margin = new Padding(0, 12, 0, 0);
        exit.Click += (_, _) => { exiting = true; Close(); };
        content.Controls.Add(exit);

        void ResizeColumns()
        {
            var sideWidth = Math.Clamp(layout.ClientSize.Width / 3, LogicalToDeviceUnits(220), LogicalToDeviceUnits(360));
            var column = layout.ColumnStyles[0];
            if (column.Width != sideWidth) column.Width = sideWidth;
        }
        layout.SizeChanged += (_, _) => ResizeColumns();
        void ResizeSidebarLabels()
        {
            var width = Math.Max(1, sidebar.ClientSize.Width - sidebar.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
            discoveryStatus.MaximumSize = new Size(width, 0);
            machine.Font = TextRenderer.MeasureText(machine.Text, mainNameFont).Width <= width ? mainNameFont : compactNameFont;
            machine.Size = new Size(width, TextRenderer.MeasureText("Mg", machine.Font).Height + LogicalToDeviceUnits(2));
        }
        sidebar.ClientSizeChanged += (_, _) => ResizeSidebarLabels();
        content.ClientSizeChanged += (_, _) =>
        {
            var width = Math.Max(1, content.ClientSize.Width - content.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
            request.MaximumSize = deviceDetails.MaximumSize = new Size(width, 0);
            devices.Width = width;
        };
        ResizeColumns();
        ResizeSidebarLabels();

        static void WireCopy(Label address, Button copy)
        {
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(address.Text); copy.Text = "Dirección copiada"; }
                catch (System.Runtime.InteropServices.ExternalException) { copy.Text = "Volver a copiar"; }
            };
        }
    }

    private void EditAlias(PairedDevice device)
    {
        using var dialog = new Form
        {
            Text = "Cambiar alias",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            ClientSize = new Size(420, 188),
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi, BackColor = Canvas, ForeColor = TextColor, Font = Font,
        };
        var content = Stack(Canvas);
        var input = new TextBox
        {
            Width = 350, MaxLength = 48, Text = device.Alias ?? "", PlaceholderText = device.Name,
            AccessibleName = "Alias del celular", BackColor = Side, ForeColor = TextColor,
        };
        var cancel = ActionButton("Cancelar");
        cancel.DialogResult = DialogResult.Cancel;
        var save = ActionButton("Guardar alias", primary: true);
        save.DialogResult = DialogResult.OK;
        var actions = ButtonRow();
        actions.Controls.AddRange([cancel, save]);
        content.Controls.AddRange([Caption("Alias del celular"), input, Caption("Déjalo vacío para usar el nombre original."), actions]);
        dialog.Controls.Add(content);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = input;
        input.SelectAll();
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { store.SetAlias(device.TokenHash, input.Text); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, "No se pudo guardar el alias.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private sealed class ScreenPermissionCheckBox : CheckBox
    {
        public ScreenPermissionCheckBox()
        {
            FlatStyle = FlatStyle.Flat;
            UseVisualStyleBackColor = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            CheckedChanged += (_, _) => Invalidate();
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var size = base.GetPreferredSize(proposedSize);
            return new Size(size.Width + LogicalToDeviceUnits(10), size.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var size = LogicalToDeviceUnits(14);
            var box = new Rectangle(1, (Height - size) / 2, size, size);
            var contrast = SystemInformation.HighContrast;
            e.Graphics.Clear(contrast ? SystemColors.Window : BackColor);
            var text = contrast ? SystemColors.WindowText : Enabled ? TextColor : Muted;
            var mark = contrast ? SystemColors.Highlight : Accent;
            using var border = new Pen(Enabled ? mark : text);
            using var fill = new SolidBrush(mark);
            if (Checked)
            {
                e.Graphics.FillRectangle(fill, box);
                using var check = new Pen(contrast ? SystemColors.HighlightText : Canvas, LogicalToDeviceUnits(2));
                e.Graphics.DrawLines(check,
                    [new(box.Left + size / 5, box.Top + size / 2), new(box.Left + size / 2, box.Bottom - size / 4),
                     new(box.Right - size / 6, box.Top + size / 4)]);
            }
            else e.Graphics.DrawRectangle(border, box);
            var left = box.Right + LogicalToDeviceUnits(6);
            var label = new Rectangle(left, 0, Math.Max(0, Width - left), Height);
            TextRenderer.DrawText(e.Graphics, Text, Font, label, text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, label);
        }
    }

    public void UpdateNetwork(AccessNetwork network, bool listening, bool discovered)
    {
        lanAddress.Text = network.Lan is { } lan ? $"{lan.Address}:{network.Port}" :
            network.Loopback ? $"127.0.0.1:{network.Port}" : "Sin IPv4 local";
        vpnAddress.Text = network.Vpn is { } vpn ? $"{vpn.Address}:{network.Port}" :
            selection.VpnAdapterId is not null || network.LaunchArguments.Contains("--vpn") ? "Esperando adaptador" : "Desactivada";
        copyLan.Enabled = listening && (network.Lan is not null || network.Loopback);
        copyVpn.Enabled = listening && network.Vpn is not null;
        copyLan.Text = "Copiar dirección";
        copyVpn.Text = "Copiar dirección privada";
        discoveryStatus.Text = discovered ? "Disponible en la red local" :
            listening ? "Conexión por dirección IP" : network.Lan is null && network.Vpn is null && !network.Loopback ?
            "Selecciona una red local" : $"Esperando el puerto {network.Port}";
    }

    private sealed record AdapterOption(string Label, string? Id)
    {
        public override string ToString() => Label;
    }

    private void ConfigureNetwork(string[] arguments)
    {
        using var dialog = new Form
        {
            Text = "Configurar conexión",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(520, 475),
            BackColor = Canvas,
            ForeColor = TextColor,
            Font = Font,
        };
        var content = Stack(Canvas);
        var addresses = AccessNetwork.Addresses();
        var local = Choose("Automática", selection.LanAdapterId, addresses.Where(item => item.Lan));
        var vpn = Choose("Desactivada", selection.VpnAdapterId, addresses.Where(item => item.Vpn));
        vpn.AccessibleName = "Adaptador de red privada";
        local.AccessibleName = "Adaptador local";
        local.Enabled = !arguments.Contains("--lan");
        vpn.Enabled = !arguments.Contains("--vpn");
        var cancel = ActionButton("Cancelar");
        cancel.DialogResult = DialogResult.Cancel;
        var save = ActionButton("Guardar", primary: true);
        save.DialogResult = DialogResult.OK;
        var actions = ButtonRow();
        actions.Controls.AddRange([cancel, save]);
        content.Controls.AddRange([
            Caption("Wi-Fi de casa o del celular", 15),
            Step("Para compartir datos, activa el punto de acceso Wi-Fi en el celular y conecta este PC a ese Wi-Fi. En Android abre PC Controller y toca Compartir datos."),
            Step("Si el PC está conectado por cable y por Wi-Fi al mismo tiempo, elige Wi-Fi abajo y guarda. Usa Dirección local si Android no encuentra el equipo."),
            Section(local.Enabled ? "ADAPTADOR LOCAL" : "ADAPTADOR LOCAL CONFIGURADO CON --LAN", 8),
            local,
            Caption("Desde otra red", 15),
            Step("Vincula primero el celular en una red local. Conecta Tailscale en ambos dispositivos con la misma cuenta, elige Tailscale abajo y guarda. En Android abre Configurar red privada y pega la dirección privada del PC."),
            Section(vpn.Enabled ? "ADAPTADOR PRIVADO · TAILSCALE" : "ADAPTADOR PRIVADO CONFIGURADO CON --VPN", 10),
            vpn,
        ]);
        if (!addresses.Any(item => item.Vpn))
            content.Controls.Add(Step("Tailscale aún no aparece. Conéctalo y vuelve a abrir esta ventana."));
        content.Controls.Add(actions);
        dialog.Controls.Add(content);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var updated = new AccessSelection(((AdapterOption)local.SelectedItem!).Id,
            ((AdapterOption)vpn.SelectedItem!).Id);
        if (updated == selection) return;
        try
        {
            updated.Save();
            selection = updated;
            SelectionChanged?.Invoke(updated);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "No se pudo guardar la configuración de red.",
                "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        static ComboBox Choose(string first, string? selected, IEnumerable<AccessNetwork.AddressChoice> addresses)
        {
            var result = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 385, Margin = new Padding(0, 0, 0, 8) };
            var items = new List<AdapterOption> { new(first, null) };
            items.AddRange(addresses.GroupBy(item => item.Route.AdapterId).Select(group =>
                new AdapterOption($"{group.First().Name} · {string.Join(", ", group.Select(item => item.Route.Address))}", group.Key)));
            if (selected is not null && items.All(item => item.Id != selected))
                items.Add(new AdapterOption("Adaptador guardado · no disponible", selected));
            result.Items.AddRange(items.Cast<object>().ToArray());
            result.SelectedIndex = items.FindIndex(item => item.Id == selected);
            return result;
        }

        static Label Step(string text)
        {
            var label = Caption(text);
            label.MaximumSize = new Size(455, 0);
            label.ForeColor = Muted;
            return label;
        }
    }

    private void SetPairingVisible(bool visible)
    {
        pairingActions.Visible = pairingCode.Visible = pairingHint.Visible = visible;
        accept.Enabled = reject.Enabled = visible;
    }

    private static Icon LoadBrandIcon()
    {
        using var stream = typeof(ControllerWindow).Assembly.GetManifestResourceStream("PCController.Brand.ico")
            ?? throw new InvalidOperationException("PC Controller icon resource is missing.");
        return new Icon(stream);
    }

    private static Label Caption(string text, int size = 10, string family = "Segoe UI") =>
        new() { Text = text, Font = new Font(family, size), AutoSize = true, ForeColor = TextColor, Margin = new Padding(0, 0, 0, 7) };

    private static Label Section(string text, int top = 0)
    {
        var label = Caption(text, 9, "Consolas");
        label.ForeColor = Muted;
        label.Margin = new Padding(0, top, 0, 7);
        return label;
    }

    private static Button ActionButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Color.Transparent,
            ForeColor = primary ? Canvas : TextColor,
            Padding = new Padding(7, 4, 7, 4),
            Margin = new Padding(0, 0, 7, 5),
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderColor = Line;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        return button;
    }

    private static FlowLayoutPanel Stack(Color surface) => new()
    {
        Dock = DockStyle.Fill, Padding = new Padding(22), Margin = Padding.Empty,
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
        BackColor = surface, ForeColor = TextColor,
    };

    private static FlowLayoutPanel ButtonRow() => new()
    {
        AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
        Margin = Padding.Empty,
    };
}
