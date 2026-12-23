using System.Drawing;
using OmniBridge.App.Pages;
using OmniBridge.App.Ui;
using OmniBridge.Core.Agent;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.App;

/// <summary>Main window: sidebar navigation, four pages, tray integration and agent lifecycle.</summary>
internal sealed class MainForm : Form
{
    private readonly LaunchOptions _options;
    private readonly WinFormsInteraction _interaction;

    public OmniBridgeAgent Agent { get; }
    public string ConfigDirectory { get; }

    public event Action<AgentEvent>? AgentEventOnUi;
    public event Action? UiTick;

    private Pill _sideStatus = null!;
    private Label _sideDevice = null!;
    private Panel _activeMarker = null!;
    private Panel _pageHost = null!;
    private Label _pageTitle = null!;
    private Label _pageSubtitle = null!;
    private Label _toastLabel = null!;
    private NotifyIcon _tray = null!;
    private ToolStripMenuItem _trayConnectItem = null!;
    private System.Windows.Forms.Timer _timer = null!;
    private System.Windows.Forms.Timer _toastTimer = null!;
    private readonly Dictionary<string, Button> _navButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Control> _pages = new(StringComparer.Ordinal);

    private string _currentPage = "dashboard";
    private bool _exiting;
    private bool _connecting;
    private bool _autoCodeInFlight;
    private bool _trayHintShown;
    private int _tickCount;

    public MainForm(string configDir, LaunchOptions options)
    {
        ConfigDirectory = configDir;
        _options = options;
        _interaction = new WinFormsInteraction(this);
        Agent = new OmniBridgeAgent(configDir, _interaction);

        Text = "OmniBridge";
        Icon = AppIcon.Load();
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Base(9.5f);
        MinimumSize = new Size(1020, 700);
        ClientSize = new Size(1240, 800);
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        BuildUi();
        BuildTray();

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();

        _toastTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastLabel.Visible = false;
        };

        Agent.Event += ev => PostUi(() => HandleAgentEvent(ev));

        UpdateSidebarStatus();
        Navigate("dashboard");
    }

    // ------------------------------------------------------------------ UI construction

    private void BuildUi()
    {
        var sidebar = new Panel { Dock = DockStyle.Left, Width = 232, BackColor = Theme.Sidebar };
        var edge = new Panel { Dock = DockStyle.Right, Width = 1, BackColor = Theme.Border };
        sidebar.Controls.Add(edge);

        // brand
        var iconBox = new PictureBox
        {
            Image = AppIcon.Load(new Size(32, 32)).ToBitmap(),
            SizeMode = PictureBoxSizeMode.Zoom,
            Location = new Point(20, 22),
            Size = new Size(34, 34),
            BackColor = Color.Transparent,
        };
        sidebar.Controls.Add(iconBox);
        var brand = new Label { Text = "OmniBridge", AutoSize = true, ForeColor = Theme.Text, BackColor = Color.Transparent, Font = Theme.Base(13f, FontStyle.Bold), Location = new Point(64, 20) };
        sidebar.Controls.Add(brand);
        var brandSub = new Label { Text = "AI ↔ PC bridge", AutoSize = true, ForeColor = Theme.Muted, BackColor = Color.Transparent, Font = Theme.Base(8.5f), Location = new Point(66, 44) };
        sidebar.Controls.Add(brandSub);

        // navigation
        _activeMarker = new Panel { Size = new Size(3, 26), BackColor = Theme.Accent, Location = new Point(0, 100) };
        sidebar.Controls.Add(_activeMarker);
        var navItems = new (string Key, string Label)[]
        {
            ("dashboard", "Dashboard"),
            ("tasks", "Tasks"),
            ("security", "Security"),
            ("settings", "Settings"),
        };
        var y = 96;
        foreach (var (key, label) in navItems)
        {
            var btn = new Button
            {
                Text = "   " + label,
                FlatStyle = FlatStyle.Flat,
                BackColor = Theme.Sidebar,
                ForeColor = Theme.Muted,
                Font = Theme.Base(10f),
                TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(8, y),
                Size = new Size(212, 42),
                Cursor = Cursors.Hand,
                TabStop = false,
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(22, 31, 54);
            btn.FlatAppearance.MouseDownBackColor = Color.FromArgb(26, 38, 66);
            var k = key;
            btn.Click += (_, _) => Navigate(k);
            sidebar.Controls.Add(btn);
            _navButtons[key] = btn;
            y += 46;
        }

        // bottom status
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 100, BackColor = Theme.Sidebar };
        _sideStatus = new Pill { Location = new Point(18, 12), Size = new Size(150, 28), BackColor = Theme.Sidebar };
        bottom.Controls.Add(_sideStatus);
        _sideDevice = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(8.5f),
            Location = new Point(18, 46),
            Size = new Size(196, 18),
        };
        bottom.Controls.Add(_sideDevice);
        var version = new Label
        {
            Text = $"v{Program.AppVersion} · outbound-only",
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(8.5f),
            Location = new Point(18, 66),
            Size = new Size(196, 18),
        };
        bottom.Controls.Add(version);
        sidebar.Controls.Add(bottom);

        // content
        var content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(28, 20, 28, 18) };

        var header = new Panel { Dock = DockStyle.Top, Height = 62, BackColor = Theme.Bg };
        _pageTitle = new Label { Text = "Dashboard", AutoSize = true, ForeColor = Theme.Text, BackColor = Color.Transparent, Font = Theme.Base(19f, FontStyle.Bold), Location = new Point(0, 0) };
        header.Controls.Add(_pageTitle);
        _pageSubtitle = new Label { Text = "", AutoSize = true, ForeColor = Theme.Muted, BackColor = Color.Transparent, Font = Theme.Base(9.5f), Location = new Point(2, 36) };
        header.Controls.Add(_pageSubtitle);
        _toastLabel = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Theme.Green,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f, FontStyle.Bold),
            Size = new Size(430, 24),
            Location = new Point(440, 16),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Visible = false,
        };
        header.Controls.Add(_toastLabel);
        header.Resize += (_, _) => _toastLabel.Location = new Point(Math.Max(0, header.ClientSize.Width - _toastLabel.Width), 16);

        _pageHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };

        var pages = new Dictionary<string, Control>(StringComparer.Ordinal)
        {
            ["dashboard"] = new DashboardPage(this),
            ["tasks"] = new TasksPage(this),
            ["security"] = new SecurityPage(this),
            ["settings"] = new SettingsPage(this),
        };
        foreach (var (key, page) in pages)
        {
            page.Dock = DockStyle.Fill;
            page.Visible = false;
            _pageHost.Controls.Add(page);
            _pages[key] = page;
        }

        content.Controls.Add(_pageHost);
        content.Controls.Add(header);

        Controls.Add(content);
        Controls.Add(sidebar);
    }

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Open OmniBridge");
        openItem.Click += (_, _) => RestoreFromTray();
        menu.Items.Add(openItem);
        _trayConnectItem = new ToolStripMenuItem("Connect");
        _trayConnectItem.Click += async (_, _) => await ToggleConnectionAsync();
        menu.Items.Add(_trayConnectItem);
        menu.Items.Add(new ToolStripSeparator());
        var exitItem = new ToolStripMenuItem("Exit OmniBridge");
        exitItem.Click += async (_, _) => await ExitApplicationAsync();
        menu.Items.Add(exitItem);

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Load(SystemInformation.SmallIconSize),
            Text = "OmniBridge",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseDarkTitleBar(this);
    }

    // ------------------------------------------------------------------ navigation

    public void Navigate(string key)
    {
        if (!_pages.ContainsKey(key)) return;
        _currentPage = key;
        foreach (var (k, page) in _pages) page.Visible = k == key;
        foreach (var (k, btn) in _navButtons)
        {
            var active = k == key;
            btn.BackColor = active ? Color.FromArgb(24, 38, 70) : Theme.Sidebar;
            btn.ForeColor = active ? Color.White : Theme.Muted;
            btn.Font = Theme.Base(10f, active ? FontStyle.Bold : FontStyle.Regular);
            if (active) _activeMarker.Top = btn.Top + (btn.Height - _activeMarker.Height) / 2;
        }
        (_pageTitle.Text, _pageSubtitle.Text) = key switch
        {
            "dashboard" => ("Dashboard", "Connection, pairing code and recent activity"),
            "tasks" => ("Tasks", "Requests received from paired AI clients, in real time"),
            "security" => ("Security", "AI sessions, device credential and the local audit trail"),
            "settings" => ("Settings", "Relay, workspace, local permissions and updates"),
            _ => (key, ""),
        };
        switch (_pages[key])
        {
            case DashboardPage d: d.OnActivated(); break;
            case TasksPage t: t.OnActivated(); break;
            case SecurityPage s: s.OnActivated(); break;
            case SettingsPage st: st.OnActivated(); break;
        }
    }

    private void RestoreFromTray()
    {
        PostUi(() =>
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            try { Native.SetForegroundWindow(Handle); } catch { /* ignore */ }
        });
    }

    /// <summary>Brings the window back when a prompt (approval / pairing) needs the user's attention.</summary>
    public void RestoreForPrompt()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(RestoreForPrompt)); } catch { /* shutting down */ }
            return;
        }
        if (!Visible || WindowState == FormWindowState.Minimized)
        {
            if (!Visible) Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }
        try { Native.SetForegroundWindow(Handle); } catch { /* ignore */ }
    }

    // ------------------------------------------------------------------ helpers used by pages

    public void PostUi(Action action)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch
        {
            // form is closing
        }
    }

    public void ShowToast(string message, bool error = false)
    {
        PostUi(() =>
        {
            if (IsDisposed) return;
            _toastLabel.ForeColor = error ? Theme.Red : Theme.Green;
            _toastLabel.Text = message.Length > 110 ? message[..109] + "…" : message;
            _toastLabel.Visible = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    public bool Confirm(string title, string text)
    {
        if (InvokeRequired)
        {
            var result = false;
            Invoke(new Action(() => result = Confirm(title, text)));
            return result;
        }
        RestoreForPrompt();
        return MessageBox.Show(this, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    public async Task<bool> RunActionAsync(Func<Task> action, string? successToast = null)
    {
        try
        {
            await action();
            if (successToast != null) ShowToast(successToast);
            return true;
        }
        catch (RelayApiException ex)
        {
            ShowToast($"{ex.Message} ({ex.Code})", error: true);
            return false;
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, error: true);
            return false;
        }
        finally
        {
            UpdateSidebarStatus();
        }
    }

    public async Task EnsurePairingCodeAsync(bool force = false)
    {
        if (_autoCodeInFlight) return;
        var agent = Agent;
        if (agent.State != ConnectionState.Connected)
        {
            ShowToast("Connect to the relay first to generate a pairing code.", error: true);
            return;
        }
        var current = agent.CurrentPairingCode;
        if (!force && current != null && Json.ParseIso(current.ExpiresAt) > DateTime.UtcNow.AddSeconds(5))
        {
            Navigate("dashboard");
            return;
        }
        _autoCodeInFlight = true;
        try
        {
            await agent.CreatePairingCodeAsync();
            ShowToast("Pairing code generated · valid for 5 minutes · single use.");
        }
        catch (RelayApiException ex)
        {
            ShowToast($"{ex.Message} ({ex.Code})", error: true);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, error: true);
        }
        finally
        {
            _autoCodeInFlight = false;
        }
    }

    // ------------------------------------------------------------------ startup / lifecycle

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        UpdateSidebarStatus();
        BeginInvoke(new Action(async () => await StartupAsync()));
    }

    private bool IsConfigured()
    {
        var cfg = Agent.Config;
        if (string.IsNullOrWhiteSpace(cfg.RelayUrl) || string.IsNullOrWhiteSpace(cfg.WorkspacePath)) return false;
        return RelayUrl.TryNormalize(cfg.RelayUrl, out _, out _, out _) && Directory.Exists(cfg.WorkspacePath);
    }

    private async Task StartupAsync()
    {
        var wizardRan = false;
        if (!IsConfigured())
        {
            wizardRan = true;
            var ok = await RunSetupWizardAsync(fromSettings: false);
            if (!ok)
            {
                await ExitApplicationAsync();
                return;
            }
        }
        if (_options.StartMinimized && !wizardRan && Agent.Config.MinimizeToTray)
        {
            Hide();
        }
        if (IsConfigured()) await ConnectInitialAsync();
    }

    public async Task<bool> RunSetupWizardAsync(bool fromSettings)
    {
        if (InvokeRequired)
        {
            var tcs = new TaskCompletionSource<bool>();
            BeginInvoke(new Action(async () => tcs.TrySetResult(await RunSetupWizardAsync(fromSettings))));
            return await tcs.Task;
        }
        if (fromSettings) RestoreForPrompt();
        using var wizard = new FirstRunWizard(Agent);
        var owner = Visible && WindowState != FormWindowState.Minimized ? this : null;
        var result = owner != null ? wizard.ShowDialog(owner) : wizard.ShowDialog();
        if (result != DialogResult.OK) return false;
        UpdateSidebarStatus();
        if (IsConfigured())
        {
            await ConnectInitialAsync();
            RefreshPages();
        }
        return true;
    }

    private async Task ConnectInitialAsync()
    {
        if (_connecting) return;
        _connecting = true;
        try
        {
            await Agent.ConnectAsync();
            await Agent.RefreshSessionsAsync();
            var code = Agent.CurrentPairingCode;
            if (code == null || Json.ParseIso(code.ExpiresAt) <= DateTime.UtcNow.AddSeconds(5))
            {
                try { await Agent.CreatePairingCodeAsync(); }
                catch (Exception ex) { ShowToast("Connected, but no pairing code could be created: " + ex.Message, error: true); }
            }
            ShowToast("Connected to the relay.");
        }
        catch (RelayApiException ex)
        {
            ShowToast($"{ex.Message} ({ex.Code})", error: true);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, error: true);
        }
        finally
        {
            _connecting = false;
            UpdateSidebarStatus();
            RefreshPages();
        }
    }

    private void RefreshPages()
    {
        switch (_pages.GetValueOrDefault(_currentPage))
        {
            case DashboardPage d: d.OnActivated(); break;
            case TasksPage t: t.OnActivated(); break;
            case SecurityPage s: s.OnActivated(); break;
            case SettingsPage st: st.OnActivated(); break;
        }
    }

    private async Task ToggleConnectionAsync()
    {
        var agent = Agent;
        if (agent.State == ConnectionState.Connected)
        {
            await RunActionAsync(() => agent.DisconnectAsync(revokeSessions: false), "Disconnected from the relay. AI sessions are kept; revoke them in Security.");
        }
        else
        {
            await RunActionAsync(async () =>
            {
                await agent.ConnectAsync();
                await agent.RefreshSessionsAsync();
                await EnsurePairingCodeAsync(force: false);
            }, "Connected to the relay.");
        }
        UpdateSidebarStatus();
    }

    private async Task ExitApplicationAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _timer.Stop();
        _toastTimer.Stop();
        try { _tray.Visible = false; } catch { /* ignore */ }
        try { await Agent.StopAsync(); } catch { /* ignore */ }
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && Agent.Config.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                try { _tray.ShowBalloonTip(3500, "OmniBridge is still running", "The bridge keeps working in the notification area. Right-click the tray icon to exit.", ToolTipIcon.Info); } catch { /* ignore */ }
            }
            return;
        }
        _exiting = true;
        _timer.Stop();
        _toastTimer.Stop();
        try { _tray.Visible = false; } catch { /* ignore */ }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try { _timer.Dispose(); } catch { /* ignore */ }
        try { _toastTimer.Dispose(); } catch { /* ignore */ }
        try { _tray.Dispose(); } catch { /* ignore */ }
        try { var task = Agent.DisposeAsync().AsTask(); task.Wait(4000); } catch { /* ignore */ }
        base.OnFormClosed(e);
    }

    // ------------------------------------------------------------------ agent events

    private void HandleAgentEvent(AgentEvent ev)
    {
        if (IsDisposed) return;
        try
        {
            switch (ev.Kind)
            {
                case AgentEventKind.ConnectionChanged:
                    UpdateSidebarStatus();
                    if (Agent.State == ConnectionState.Connected)
                    {
                        _ = Agent.RefreshSessionsAsync();
                        _ = EnsurePairingCodeAsync(force: false);
                    }
                    break;
                case AgentEventKind.IdentityChanged:
                    UpdateSidebarStatus();
                    break;
                case AgentEventKind.PairingRequest:
                    if (ev.Data is PairingRequestInfo info)
                    {
                        try
                        {
                            _tray.ShowBalloonTip(4000, "Pairing request", $"'{info.ClientName}' wants to pair with this PC. Review the request in the OmniBridge window.", ToolTipIcon.Info);
                        }
                        catch { /* ignore */ }
                    }
                    break;
                case AgentEventKind.PairingResult:
                    ShowToast(ev.Message ?? "Pairing updated.", error: ev.Data is PairingDecisionEvent { Approved: not true });
                    break;
                case AgentEventKind.Error:
                    ShowToast(ev.Message ?? "Relay error.", error: true);
                    break;
                case AgentEventKind.SessionChanged:
                    UpdateSidebarStatus();
                    break;
            }
            AgentEventOnUi?.Invoke(ev);
        }
        catch
        {
            // UI listeners must never break the event pump
        }
    }

    private void UpdateSidebarStatus()
    {
        if (IsDisposed) return;
        var agent = Agent;
        _sideStatus.Text = agent.StatusText;
        _sideStatus.PillColor = agent.State switch
        {
            ConnectionState.Connected => Theme.Green,
            ConnectionState.Connecting or ConnectionState.Authenticating => Theme.Accent,
            ConnectionState.Reconnecting => Theme.Yellow,
            _ => Theme.Muted,
        };
        _sideStatus.Invalidate();
        var id = agent.DeviceId;
        var shortId = id.Length > 8 ? id[..8] : id;
        _sideDevice.Text = agent.HasIdentity ? $"{agent.Config.DeviceName} · {shortId}" : agent.Config.DeviceName;
        if (_tray != null)
        {
            _trayConnectItem.Text = agent.State == ConnectionState.Connected ? "Disconnect" : "Connect";
            var text = $"OmniBridge - {agent.StatusText}";
            _tray.Text = text.Length > 63 ? text[..63] : text;
        }
    }

    private void OnTimerTick()
    {
        if (IsDisposed) return;
        _tickCount++;
        try { UiTick?.Invoke(); } catch { /* page refresh must not kill the timer */ }
        if (_tickCount % 20 == 0 && Agent.State == ConnectionState.Connected)
        {
            _ = Agent.RefreshSessionsAsync();
        }
    }
}
