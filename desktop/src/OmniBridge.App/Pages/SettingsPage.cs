using System.Diagnostics;
using OmniBridge.App.Ui;
using OmniBridge.Core.Communication;
using OmniBridge.Core.Models;
using OmniBridge.Core.Security;

namespace OmniBridge.App.Pages;

/// <summary>Connection settings, local permission policy toggles, update check and about.</summary>
internal sealed class SettingsPage : UserControl
{
    private static readonly Dictionary<string, string> CategoryDescriptions = new(StringComparer.Ordinal)
    {
        ["file_read"] = "List, stat, read, search and project reports",
        ["file_create"] = "Create folders and write new files",
        ["file_edit"] = "Edit existing files, rename, copy, move",
        ["file_delete"] = "Delete files and folders",
        ["project_build"] = "Build projects and run build scripts",
        ["project_test"] = "Run project test suites",
        ["app_interaction"] = "List, focus, launch and open desktop apps",
        ["terminal"] = "Run terminal commands and dev tool checks",
        ["network"] = "Commands that use the network (installs, downloads)",
        ["installation"] = "Install or uninstall software",
        ["system_config"] = "Change Windows or system settings",
    };

    private readonly MainForm _host;
    private readonly Panel _scroll;
    private readonly Panel _inner;
    private readonly RoundedPanel _cardConn;
    private readonly RoundedPanel _cardPerms;
    private readonly RoundedPanel _cardAbout;
    private readonly TextBox _relayBox;
    private readonly TextBox _nameBox;
    private readonly TextBox _workspaceBox;
    private readonly ToggleSwitch _startToggle;
    private readonly ToggleSwitch _trayToggle;
    private readonly Label _configLabel;
    private readonly Label _updateResult;
    private readonly List<(string Id, ToggleSwitch Toggle)> _permToggles = [];
    private bool _loading;

    public SettingsPage(MainForm host)
    {
        _host = host;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Margin = new Padding(0);

        _scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Bg };
        _inner = new Panel { Location = new Point(0, 0), Width = 700, BackColor = Theme.Bg };
        _scroll.Controls.Add(_inner);
        Controls.Add(_scroll);

        // ============================================================ connection card
        _cardConn = new RoundedPanel { Location = new Point(0, 0), Size = new Size(700, 304) };
        _inner.Controls.Add(_cardConn);
        _cardConn.Controls.Add(Caption("CONNECTION", 18, 16));

        _cardConn.Controls.Add(FieldLabel("Relay URL", 18, 44));
        _relayBox = Widgets.TextInput();
        _relayBox.Location = new Point(18, 64);
        _relayBox.Width = 664;
        _relayBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _cardConn.Controls.Add(_relayBox);

        _cardConn.Controls.Add(FieldLabel("Device name", 18, 104));
        _nameBox = Widgets.TextInput();
        _nameBox.Location = new Point(18, 124);
        _nameBox.Width = 300;
        _cardConn.Controls.Add(_nameBox);

        _cardConn.Controls.Add(FieldLabel("Workspace folder", 336, 104));
        _workspaceBox = Widgets.TextInput();
        _workspaceBox.Location = new Point(336, 124);
        _workspaceBox.Width = 246;
        _workspaceBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _cardConn.Controls.Add(_workspaceBox);
        var browse = Widgets.Secondary("Browse...", 92);
        browse.Location = new Point(590, 122);
        browse.Height = 30;
        browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        browse.Click += (_, _) => BrowseWorkspace();
        _cardConn.Controls.Add(browse);

        _startToggle = new ToggleSwitch { Location = new Point(18, 174) };
        _cardConn.Controls.Add(_startToggle);
        var startLabel = Widgets.Label("Start OmniBridge when I sign in to Windows", 9.5f, Theme.Text);
        startLabel.Location = new Point(68, 176);
        _cardConn.Controls.Add(startLabel);

        _trayToggle = new ToggleSwitch { Location = new Point(18, 208) };
        _cardConn.Controls.Add(_trayToggle);
        var trayLabel = Widgets.Label("Keep running in the notification area when I close the window", 9.5f, Theme.Text);
        trayLabel.Location = new Point(68, 210);
        _cardConn.Controls.Add(trayLabel);

        var saveBtn = Widgets.Primary("Save settings", 150);
        saveBtn.Location = new Point(18, 248);
        saveBtn.Height = 36;
        saveBtn.Click += OnSaveClicked;
        _cardConn.Controls.Add(saveBtn);

        // ============================================================ permissions card
        var cats = Catalog.Categories;
        const int rowsTop = 96;
        const int rowH = 42;
        _cardPerms = new RoundedPanel { Location = new Point(0, 0), Size = new Size(700, rowsTop + cats.Count * rowH + 10) };
        _inner.Controls.Add(_cardPerms);
        _cardPerms.Controls.Add(Caption("PERMISSIONS ON THIS DEVICE", 18, 16));
        var pDesc = new Label
        {
            Text = "Evaluation happens on this PC, not on the relay. Levels are fixed per category: level 1 runs automatically, level 2 asks you for approval on every request, level 3 is always refused for remote clients. Disabling a category refuses its operations entirely.",
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(18, 40),
        };
        _cardPerms.Controls.Add(pDesc);

        for (var i = 0; i < cats.Count; i++)
        {
            var cat = cats[i];
            var y = rowsTop + i * rowH;
            var level = cat.DefaultLevel;
            var levelColor = level >= 3 ? Theme.Red : level == 2 ? Theme.Yellow : Theme.Green;
            var levelText = level >= 3 ? "Level 3 · restricted — always refused remotely" : level == 2 ? "Level 2 · asks for approval" : "Level 1 · automatic";

            var name = Widgets.Label(cat.Name, 9.5f, Theme.Text, FontStyle.Bold);
            name.Location = new Point(18, y + 3);
            _cardPerms.Controls.Add(name);
            var lvl = Widgets.Label(levelText, 8f, levelColor, FontStyle.Bold);
            lvl.Location = new Point(18, y + 21);
            _cardPerms.Controls.Add(lvl);

            var descText = CategoryDescriptions.TryGetValue(cat.Id, out var d) ? d : cat.Id;
            var desc = Widgets.Label($"{descText}  ({cat.Id})", 8.5f, Theme.Muted);
            desc.Location = new Point(300, y + 13);
            _cardPerms.Controls.Add(desc);

            var toggle = new ToggleSwitch
            {
                Location = new Point(700 - 18 - 42, y + 10),
                Enabled = level < 3,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
            };
            var id = cat.Id;
            toggle.CheckedChanged += (_, _) =>
            {
                if (_loading) return;
                var target = Catalog.Category(id);
                if (target == null) return;
                var wanted = toggle.Checked;
                if (target.DefaultLevel >= 3)
                {
                    ReloadFromConfig();
                    return;
                }
                if (wanted == PermissionPolicy.IsEnabled(_host.Agent.Config, target))
                {
                    ReloadFromConfig();
                    return;
                }
                _host.Agent.SetPermission(id, wanted);
                _host.ShowToast($"{target.Name}: {(wanted ? "enabled" : "disabled")}.");
            };
            _cardPerms.Controls.Add(toggle);
            _permToggles.Add((id, toggle));

            var sep = new Panel
            {
                Location = new Point(18, y + rowH - 1),
                Size = new Size(700 - 36, 1),
                BackColor = Theme.Border,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            _cardPerms.Controls.Add(sep);
        }

        // ============================================================ about card
        _cardAbout = new RoundedPanel { Location = new Point(0, 0), Size = new Size(700, 214) };
        _inner.Controls.Add(_cardAbout);
        _cardAbout.Controls.Add(Caption("UPDATES & ABOUT", 18, 16));
        var version = Widgets.Label($"OmniBridge {Program.AppVersion} · desktop agent · protocol {Catalog.ProtocolVersion} · {Catalog.Tools.Count} tools", 9.5f, Theme.Text, FontStyle.Bold);
        version.Location = new Point(18, 42);
        _cardAbout.Controls.Add(version);
        _configLabel = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Mono(8.5f),
            Location = new Point(18, 66),
            Size = new Size(664, 18),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        _cardAbout.Controls.Add(_configLabel);
        _updateResult = new Label
        {
            Text = "Update checks compare this build with the latest public GitHub release.",
            AutoSize = true,
            MaximumSize = new Size(650, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(18, 92),
        };
        _cardAbout.Controls.Add(_updateResult);

        var checkUpdates = Widgets.Secondary("Check for updates", 150);
        checkUpdates.Location = new Point(18, 154);
        checkUpdates.Height = 34;
        checkUpdates.Click += OnCheckUpdates;
        _cardAbout.Controls.Add(checkUpdates);

        var openFolder = Widgets.Secondary("Open config folder", 150);
        openFolder.Location = new Point(176, 154);
        openFolder.Height = 34;
        openFolder.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{_host.ConfigDirectory}\"", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _host.ShowToast(ex.Message, error: true);
            }
        };
        _cardAbout.Controls.Add(openFolder);

        var wizardBtn = Widgets.Secondary("Re-run setup wizard", 170);
        wizardBtn.Location = new Point(334, 154);
        wizardBtn.Height = 34;
        wizardBtn.Click += async (_, _) =>
        {
            await _host.RunSetupWizardAsync(fromSettings: true);
            ReloadFromConfig();
        };
        _cardAbout.Controls.Add(wizardBtn);

        _scroll.Resize += (_, _) => LayoutCards();
        _host.AgentEventOnUi += ev =>
        {
            if (ev.Kind == AgentEventKind.IdentityChanged) ReloadFromConfig();
        };

        ReloadFromConfig();
        LayoutCards();
    }

    private static Label Caption(string text, int x, int y)
    {
        var l = Widgets.Label(text, 8.5f, Theme.Muted, FontStyle.Bold);
        l.Location = new Point(x, y);
        return l;
    }

    private static Label FieldLabel(string text, int x, int y)
    {
        var l = Widgets.Label(text, 9f, Theme.Text, FontStyle.Bold);
        l.Location = new Point(x, y);
        return l;
    }

    private void LayoutCards()
    {
        var scrollbar = _scroll.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
        var width = Math.Max(320, _scroll.ClientSize.Width - scrollbar - 1);
        if (_inner.Width != width) _inner.Width = width;
        var y = 0;
        foreach (var card in new[] { _cardConn, _cardPerms, _cardAbout })
        {
            card.Location = new Point(0, y);
            card.Width = width;
            y += card.Height + 14;
        }
        _inner.Height = y;
    }

    public void OnActivated()
    {
        ReloadFromConfig();
        LayoutCards();
    }

    public void ReloadFromConfig()
    {
        _loading = true;
        try
        {
            var cfg = _host.Agent.Config;
            _relayBox.Text = cfg.RelayUrl;
            _nameBox.Text = cfg.DeviceName;
            _workspaceBox.Text = cfg.WorkspacePath;
            _startToggle.Checked = cfg.StartWithWindows;
            _trayToggle.Checked = cfg.MinimizeToTray;
            foreach (var (id, toggle) in _permToggles)
            {
                var cat = Catalog.Category(id);
                toggle.Checked = cat != null && PermissionPolicy.IsEnabled(cfg, cat);
            }
            _configLabel.Text = _host.ConfigDirectory;
        }
        finally
        {
            _loading = false;
        }
    }

    private void BrowseWorkspace()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the OmniBridge workspace folder",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (Directory.Exists(_workspaceBox.Text)) dialog.SelectedPath = _workspaceBox.Text;
        if (dialog.ShowDialog(this) == DialogResult.OK) _workspaceBox.Text = dialog.SelectedPath;
    }

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        var agent = _host.Agent;
        var relay = _relayBox.Text.Trim();
        var name = _nameBox.Text.Trim();
        var workspace = _workspaceBox.Text.Trim();
        if (name.Length == 0)
        {
            _host.ShowToast("Device name is required.", error: true);
            return;
        }
        if (!RelayUrl.TryNormalize(relay, out var httpBase, out _, out var urlError))
        {
            _host.ShowToast(urlError, error: true);
            return;
        }
        if (workspace.Length == 0 || !Directory.Exists(workspace))
        {
            _host.ShowToast("The workspace folder does not exist. Choose an existing folder.", error: true);
            return;
        }
        var oldRelay = agent.RelayBase;
        var oldWorkspace = PathGuard.NormalizeRoot(agent.Config.WorkspacePath);
        var newWorkspace = PathGuard.NormalizeRoot(workspace);
        var relayChanged = !string.Equals(httpBase, oldRelay, StringComparison.OrdinalIgnoreCase);

        await _host.RunActionAsync(async () =>
        {
            agent.Configure(relay, workspace, name, startWithWindows: _startToggle.Checked, minimizeToTray: _trayToggle.Checked);
            AutoStart.Apply(agent.Config.StartWithWindows);
            ReloadFromConfig();
            if (relayChanged)
            {
                if (agent.State != ConnectionState.Disconnected) await agent.DisconnectAsync(revokeSessions: false);
                await agent.ConnectAsync();
                await agent.RefreshSessionsAsync();
            }
            else if (agent.State == ConnectionState.Connected)
            {
                // Re-announce workspace / device name to the relay.
                agent.UpdateConfig(_ => { });
            }
            else
            {
                await agent.ConnectAsync();
                await agent.RefreshSessionsAsync();
            }
        }, "Settings saved.");
        ReloadFromConfig();
    }

    private async void OnCheckUpdates(object? sender, EventArgs e)
    {
        _updateResult.ForeColor = Theme.Muted;
        _updateResult.Text = "Checking GitHub releases…";
        var info = await RelayApi.CheckForUpdatesAsync(Program.AppVersion);
        if (!string.IsNullOrEmpty(info.Error))
        {
            _updateResult.ForeColor = Theme.Red;
            _updateResult.Text = "Update check failed: " + info.Error;
        }
        else if (info.UpdateAvailable)
        {
            _updateResult.ForeColor = Theme.Accent;
            _updateResult.Text = $"Update available: v{info.LatestVersion} (you have v{info.CurrentVersion}). Download: {info.ReleaseUrl}";
        }
        else
        {
            _updateResult.ForeColor = Theme.Green;
            _updateResult.Text = $"You are running the latest version (v{info.CurrentVersion}).";
        }
    }
}
