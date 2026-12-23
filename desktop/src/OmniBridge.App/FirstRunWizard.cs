using System.Diagnostics;
using OmniBridge.App.Ui;
using OmniBridge.Core.Agent;
using OmniBridge.Core.Communication;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.App;

/// <summary>
/// First-run setup: local identity, workspace selection, relay URL, connection and the first
/// single-use pairing code, followed by a plain-language security summary.
/// </summary>
internal sealed class FirstRunWizard : Form
{
    private static readonly string[] StepNames = ["Welcome", "Workspace", "Relay", "Connect & pair"];

    private readonly OmniBridgeAgent _agent;
    private readonly Panel[] _panels = new Panel[4];
    private readonly Panel _footer;
    private readonly Label _stepLabel;
    private readonly Label _errorLabel;
    private readonly Button _backBtn;
    private readonly Button _nextBtn;
    private readonly Button _cancelBtn;

    private readonly TextBox _nameBox;
    private readonly Label _deviceIdLabel;
    private readonly TextBox _workspaceBox;
    private readonly TextBox _relayBox;
    private readonly Button _testRelayBtn;
    private readonly Label _relayTestResult;
    private readonly Label _summaryDevice;
    private readonly Label _summaryWorkspace;
    private readonly Label _summaryRelay;
    private readonly Button _connectBtn;
    private readonly Label _connectStatus;
    private readonly RoundedPanel _codeCard;
    private readonly Label _codeLabel;
    private readonly Label _codeExpiry;
    private readonly Button _copyCodeBtn;

    private int _step;
    private bool _busy;
    private PairingCodeInfo? _code;

    public bool ConnectedDuringWizard { get; private set; }

    public FirstRunWizard(OmniBridgeAgent agent)
    {
        _agent = agent;

        Text = "OmniBridge - Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Base(9.5f);
        ClientSize = new Size(800, 680);
        Icon = AppIcon.Load();

        // ---------------------------------------------------------- header
        var header = new Panel { Dock = DockStyle.Top, Height = 82, BackColor = Theme.Sidebar };
        var brand = Widgets.Label("OMNIBRIDGE", 11f, Theme.Accent, FontStyle.Bold);
        brand.Location = new Point(36, 17);
        header.Controls.Add(brand);
        var tagline = Widgets.Label("Secure AI ↔ PC bridge", 9f, Theme.Muted);
        tagline.AutoSize = false;
        tagline.TextAlign = ContentAlignment.MiddleRight;
        tagline.Size = new Size(260, 22);
        tagline.Location = new Point(header.Width - 296, 16);
        tagline.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(tagline);
        _stepLabel = Widgets.Label("Step 1 of 4 · Welcome", 9.5f, Theme.Text);
        _stepLabel.Location = new Point(36, 45);
        header.Controls.Add(_stepLabel);

        // ---------------------------------------------------------- footer
        _footer = new Panel { Dock = DockStyle.Bottom, Height = 74, BackColor = Theme.Sidebar };
        _errorLabel = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Red,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
        };
        _footer.Controls.Add(_errorLabel);
        _cancelBtn = Widgets.Secondary("Cancel", 120);
        _cancelBtn.Location = new Point(24, 19);
        _cancelBtn.Click += (_, _) =>
        {
            if (_busy) return;
            DialogResult = DialogResult.Cancel;
            Close();
        };
        _backBtn = Widgets.Secondary("Back", 100);
        _backBtn.Click += (_, _) =>
        {
            if (_busy || _step <= 0) return;
            ShowStep(_step - 1);
        };
        _nextBtn = Widgets.Primary("Continue", 150);
        _nextBtn.Click += (_, _) => OnNext();
        _footer.Controls.Add(_cancelBtn);
        _footer.Controls.Add(_backBtn);
        _footer.Controls.Add(_nextBtn);

        var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        for (var i = 0; i < _panels.Length; i++)
        {
            _panels[i] = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Visible = false };
            body.Controls.Add(_panels[i]);
        }

        Controls.Add(body);
        Controls.Add(header);
        Controls.Add(_footer);

        // ========================================================== step 0: welcome
        var p0 = _panels[0];
        StepTitle(p0, "Welcome to OmniBridge", 26);
        StepText(p0, "OmniBridge connects an AI assistant to this Windows PC through a secure relay. The AI asks for tools; you decide what it is allowed to do.", 80);

        var identityCard = new RoundedPanel { Location = new Point(36, 136), Size = new Size(726, 232) };
        p0.Controls.Add(identityCard);
        identityCard.Controls.Add(Caption("THIS DEVICE", 22, 18));
        identityCard.Controls.Add(FieldLabel("Device name", 22, 46));
        _nameBox = Widgets.TextInput(Environment.MachineName);
        _nameBox.Location = new Point(22, 68);
        _nameBox.Width = 380;
        identityCard.Controls.Add(_nameBox);
        identityCard.Controls.Add(FieldLabel("Device ID (generated on this PC)", 22, 112, Theme.Muted));
        _deviceIdLabel = Widgets.Mono("", 9.5f, Theme.Text);
        _deviceIdLabel.Location = new Point(22, 134);
        identityCard.Controls.Add(_deviceIdLabel);
        var idNote = new Label
        {
            Text = "A unique device ID and a 256-bit enrollment key are generated on this PC and protected with Windows DPAPI for your user account. The enrollment key never leaves this machine - only its SHA-256 hash is sent to the relay.",
            AutoSize = true,
            MaximumSize = new Size(680, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
        };
        idNote.Location = new Point(22, 166);
        identityCard.Controls.Add(idNote);

        AddBullet(p0, 392, Theme.Green, "Approval-first.", "Level-2 actions wait for your click; level-3 actions are always refused.");
        AddBullet(p0, 426, Theme.Accent, "Workspace guard.", "File and program operations stay inside your chosen folder unless you approve otherwise.");
        AddBullet(p0, 460, Theme.Purple, "Revocable.", "Every AI client gets its own session that you can revoke at any time.");

        // ========================================================== step 1: workspace
        var p1 = _panels[1];
        StepTitle(p1, "Choose your workspace", 26);
        StepText(p1, "The AI works with files inside this folder. Paths outside it escalate to an approval request (or are refused), and sensitive files such as keys, .env files and credential stores are always restricted.", 80);
        p1.Controls.Add(FieldLabel("Workspace folder", 36, 154));
        _workspaceBox = Widgets.TextInput();
        _workspaceBox.Location = new Point(36, 178);
        _workspaceBox.Width = 590;
        p1.Controls.Add(_workspaceBox);
        var browse = Widgets.Secondary("Browse...", 110);
        browse.Location = new Point(636, 176);
        browse.Height = 30;
        browse.Click += (_, _) => BrowseWorkspace();
        p1.Controls.Add(browse);
        var wsNote = new Label
        {
            Text = "Pick a project folder or a dedicated folder. If the folder does not exist yet it will be created for you.",
            AutoSize = true,
            MaximumSize = new Size(716, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
        };
        wsNote.Location = new Point(36, 224);
        p1.Controls.Add(wsNote);

        AddLevelCard(p1, 282, Theme.Green, "Level 1 · Automatic", "Read files and metadata, build and test projects, read-only developer tools (when the category is enabled).");
        AddLevelCard(p1, 354, Theme.Yellow, "Level 2 · Approval required", "Create or edit files, delete, run terminal commands outside the allowlist, control apps. Every request asks you first.");
        AddLevelCard(p1, 426, Theme.Red, "Level 3 · Restricted", "Software installation and system configuration. Permanently restricted - remote clients can never run these.");

        // ========================================================== step 2: relay
        var p2 = _panels[2];
        StepTitle(p2, "Connect to a relay", 26);
        StepText(p2, "The relay forwards requests between your AI client and this device over TLS. OmniBridge only makes outbound connections - nothing connects to your PC.", 80);
        p2.Controls.Add(FieldLabel("Relay URL", 36, 154));
        _relayBox = Widgets.TextInput();
        _relayBox.Location = new Point(36, 178);
        _relayBox.Width = 590;
        p2.Controls.Add(_relayBox);
        _testRelayBtn = Widgets.Secondary("Test", 110);
        _testRelayBtn.Location = new Point(636, 176);
        _testRelayBtn.Height = 30;
        _testRelayBtn.Click += OnTestRelay;
        p2.Controls.Add(_testRelayBtn);
        _relayTestResult = new Label
        {
            Text = "",
            AutoSize = true,
            MaximumSize = new Size(716, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9.5f),
            Location = new Point(36, 224),
            Visible = false,
        };
        p2.Controls.Add(_relayTestResult);

        var relayCard = new RoundedPanel { Location = new Point(36, 292), Size = new Size(726, 168) };
        p2.Controls.Add(relayCard);
        relayCard.Controls.Add(Caption("ABOUT THE RELAY", 22, 18));
        relayCard.Controls.Add(BulletLine("Default: the OmniBridge public relay (omnibridge-relay-v1-e8cfab1d.cloud.mistral.run).", 22, 50));
        relayCard.Controls.Add(BulletLine("Self-hosting: deploy the server/ folder with Docker and point this URL at your own instance.", 22, 82));
        relayCard.Controls.Add(BulletLine("Transport: https:// is required (http:// is accepted only for localhost during testing).", 22, 114));

        // ========================================================== step 3: connect
        var p3 = _panels[3];
        StepTitle(p3, "Connect and pair your AI client", 22);

        var summaryCard = new RoundedPanel { Location = new Point(36, 74), Size = new Size(726, 114) };
        p3.Controls.Add(summaryCard);
        summaryCard.Controls.Add(Caption("DEVICE", 20, 14));
        summaryCard.Controls.Add(Caption("WORKSPACE", 20, 46));
        summaryCard.Controls.Add(Caption("RELAY", 20, 78));
        _summaryDevice = SummaryValue(20, 30, 686);
        _summaryWorkspace = SummaryValue(20, 62, 686);
        _summaryRelay = SummaryValue(20, 94, 686);
        summaryCard.Controls.Add(_summaryDevice);
        summaryCard.Controls.Add(_summaryWorkspace);
        summaryCard.Controls.Add(_summaryRelay);

        _connectBtn = Widgets.Primary("Connect & generate pairing code", 300);
        _connectBtn.Location = new Point(36, 204);
        _connectBtn.Click += OnConnectClicked;
        p3.Controls.Add(_connectBtn);

        _connectStatus = new Label
        {
            Text = "",
            AutoSize = true,
            MaximumSize = new Size(720, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9.5f),
            Location = new Point(36, 252),
        };
        p3.Controls.Add(_connectStatus);

        _codeCard = new RoundedPanel { Location = new Point(36, 300), Size = new Size(726, 182), Visible = false, BorderColor = Theme.AccentDark };
        p3.Controls.Add(_codeCard);
        _codeCard.Controls.Add(Caption("PAIRING CODE · SINGLE USE · EXPIRES IN 5 MINUTES", 22, 14, Theme.Accent));
        _codeLabel = new Label
        {
            Text = "---- ----",
            AutoSize = true,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Mono(30f, FontStyle.Bold),
            Location = new Point(20, 36),
        };
        _codeCard.Controls.Add(_codeLabel);
        _copyCodeBtn = Widgets.Secondary("Copy code", 120);
        _copyCodeBtn.Location = new Point(726 - 22 - 120, 52);
        _copyCodeBtn.Height = 32;
        _copyCodeBtn.Click += (_, _) => CopyCode();
        _codeCard.Controls.Add(_copyCodeBtn);
        _codeExpiry = Widgets.Label("", 9f, Theme.Muted);
        _codeExpiry.Location = new Point(24, 102);
        _codeCard.Controls.Add(_codeExpiry);
        var codeHint = new Label
        {
            Text = "Give this code to your AI client together with AI_INSTRUCTIONS.md. When the AI claims the code, this app asks you to approve the pairing before any session is created.",
            AutoSize = true,
            MaximumSize = new Size(676, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(24, 128),
        };
        _codeCard.Controls.Add(codeHint);

        // ---------------------------------------------------------- initial values
        try
        {
            var identity = _agent.EnsureIdentity();
            _deviceIdLabel.Text = identity.DeviceId;
        }
        catch (Exception ex)
        {
            _deviceIdLabel.Text = "(identity could not be created: " + ex.Message + ")";
        }
        var cfg = _agent.Config;
        _nameBox.Text = string.IsNullOrWhiteSpace(cfg.DeviceName) ? Environment.MachineName : cfg.DeviceName;
        _workspaceBox.Text = !string.IsNullOrWhiteSpace(cfg.WorkspacePath)
            ? cfg.WorkspacePath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OmniBridgeWorkspace");
        _relayBox.Text = !string.IsNullOrWhiteSpace(cfg.RelayUrl) ? cfg.RelayUrl : Program.DefaultRelayUrl;
    }

    // ------------------------------------------------------------------ helpers

    private static Label Caption(string text, int x, int y, Color? color = null)
    {
        var l = Widgets.Label(text, 8.5f, color ?? Theme.Muted, FontStyle.Bold);
        l.Location = new Point(x, y);
        return l;
    }

    private static Label FieldLabel(string text, int x, int y, Color? color = null)
    {
        var l = Widgets.Label(text, 9.5f, color ?? Theme.Text, FontStyle.Bold);
        l.Location = new Point(x, y);
        return l;
    }

    private static void StepTitle(Panel parent, string text, int y)
    {
        var l = Widgets.Label(text, 20f, Theme.Text, FontStyle.Bold);
        l.Location = new Point(36, y);
        parent.Controls.Add(l);
    }

    private static void StepText(Panel parent, string text, int y)
    {
        var l = new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(726, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(10.5f),
            Location = new Point(36, y),
        };
        parent.Controls.Add(l);
    }

    private static void AddBullet(Panel parent, int y, Color dotColor, string lead, string rest)
    {
        var dot = new Panel { Location = new Point(38, y + 7), Size = new Size(8, 8), BackColor = dotColor };
        parent.Controls.Add(dot);
        var l = new Label
        {
            Text = lead + "  " + rest,
            AutoSize = true,
            MaximumSize = new Size(700, 0),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Base(9.5f),
            Location = new Point(58, y),
        };
        parent.Controls.Add(l);
    }

    private static void AddLevelCard(Panel parent, int y, Color color, string title, string description)
    {
        var card = new RoundedPanel { Location = new Point(36, y), Size = new Size(726, 64) };
        parent.Controls.Add(card);
        var bar = new Panel { Location = new Point(0, 12), Size = new Size(4, 40), BackColor = color };
        card.Controls.Add(bar);
        var t = Widgets.Label(title, 10f, color, FontStyle.Bold);
        t.Location = new Point(20, 10);
        card.Controls.Add(t);
        var d = new Label
        {
            Text = description,
            AutoSize = true,
            MaximumSize = new Size(680, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(20, 33),
        };
        card.Controls.Add(d);
    }

    private static Label BulletLine(string text, int x, int y)
    {
        var l = new Label
        {
            Text = "•  " + text,
            AutoSize = true,
            MaximumSize = new Size(680, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9.5f),
            Location = new Point(x, y),
        };
        return l;
    }

    private static Label SummaryValue(int x, int y, int width)
    {
        return new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Mono(9.5f),
            Location = new Point(x + 118, y - 4),
            Size = new Size(width - 118, 22),
        };
    }

    // ------------------------------------------------------------------ flow

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseDarkTitleBar(this);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ShowStep(0);
    }

    private void ShowStep(int step)
    {
        _step = Math.Clamp(step, 0, 3);
        for (var i = 0; i < _panels.Length; i++) _panels[i].Visible = i == _step;
        _stepLabel.Text = $"Step {_step + 1} of 4 · {StepNames[_step]}";
        _errorLabel.ForeColor = Theme.Red;
        _errorLabel.Text = "";
        _backBtn.Visible = _step > 0;
        _nextBtn.Text = _step == 3 ? "Finish" : "Continue";
        _cancelBtn.Text = _step == 3 ? "Set up later" : "Cancel";
        if (_step == 3) FillSummary();
        LayoutFooter();
    }

    private void LayoutFooter()
    {
        _nextBtn.Location = new Point(_footer.ClientSize.Width - 24 - _nextBtn.Width, 19);
        _backBtn.Location = new Point(_nextBtn.Left - 10 - _backBtn.Width, 19);
        _errorLabel.Location = new Point(158, 19);
        _errorLabel.Size = new Size(Math.Max(80, _backBtn.Left - 158 - 12), 36);
    }

    private void FillSummary()
    {
        _summaryDevice.Text = $"{_nameBox.Text.Trim()}  ·  {Widgets.Shorten(_deviceIdLabel.Text, 18)}";
        _summaryWorkspace.Text = _workspaceBox.Text.Trim();
        _summaryRelay.Text = _relayBox.Text.Trim();
    }

    private void OnNext()
    {
        if (_busy) return;
        _errorLabel.Text = "";
        switch (_step)
        {
            case 0:
                if (!ValidateName()) return;
                ShowStep(1);
                break;
            case 1:
                if (!ValidateWorkspace()) return;
                ShowStep(2);
                break;
            case 2:
                if (!ValidateRelay()) return;
                ShowStep(3);
                break;
            default:
                FinishWizard();
                break;
        }
    }

    private bool Fail(string message)
    {
        _errorLabel.ForeColor = Theme.Red;
        _errorLabel.Text = message;
        return false;
    }

    private bool ValidateName()
    {
        var name = _nameBox.Text.Trim();
        if (name.Length == 0) return Fail("Enter a name for this device.");
        if (name.Length > 64) return Fail("Device name must be 64 characters or fewer.");
        _nameBox.Text = name;
        return true;
    }

    private bool ValidateWorkspace()
    {
        var raw = _workspaceBox.Text.Trim();
        if (raw.Length == 0) return Fail("Choose a workspace folder.");
        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch (Exception ex)
        {
            return Fail("That workspace path is not valid: " + ex.Message);
        }
        var root = Path.GetPathRoot(full) ?? "";
        if (string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Choose a folder inside a drive, not the drive root itself.");
        }
        if (!Directory.Exists(full))
        {
            try
            {
                Directory.CreateDirectory(full);
            }
            catch (Exception ex)
            {
                return Fail($"The folder '{full}' does not exist and could not be created: {ex.Message}");
            }
        }
        _workspaceBox.Text = PathGuard.NormalizeRoot(full);
        return true;
    }

    private bool TryNormalizeRelay(out string httpBase, out string error)
    {
        if (!RelayUrl.TryNormalize(_relayBox.Text, out httpBase, out _, out error)) return false;
        return true;
    }

    private bool ValidateRelay()
    {
        if (!TryNormalizeRelay(out var httpBase, out var error)) return Fail(error);
        _relayBox.Text = httpBase;
        return true;
    }

    private void BrowseWorkspace()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the OmniBridge workspace folder",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        var current = _workspaceBox.Text.Trim();
        if (current.Length > 0 && Directory.Exists(current)) dialog.SelectedPath = current;
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _workspaceBox.Text = dialog.SelectedPath;
            _errorLabel.Text = "";
        }
    }

    private async void OnTestRelay(object? sender, EventArgs e)
    {
        if (_busy) return;
        if (!TryNormalizeRelay(out var httpBase, out var error))
        {
            _relayTestResult.Visible = true;
            _relayTestResult.ForeColor = Theme.Red;
            _relayTestResult.Text = "✗ " + error;
            return;
        }
        _testRelayBtn.Enabled = false;
        _relayTestResult.Visible = true;
        _relayTestResult.ForeColor = Theme.Muted;
        _relayTestResult.Text = $"Testing {httpBase} …";
        var watch = Stopwatch.StartNew();
        try
        {
            var api = new RelayApi();
            api.SetBaseUrl(httpBase);
            var health = await api.GetHealthAsync();
            watch.Stop();
            _relayTestResult.ForeColor = Theme.Green;
            _relayTestResult.Text = $"✓ {health.Service} {health.Version} is reachable (protocol {health.ProtocolVersion}, {watch.ElapsedMilliseconds} ms). {health.DevicesRegistered} device(s) registered, {health.DevicesOnline} online.";
        }
        catch (Exception ex)
        {
            _relayTestResult.ForeColor = Theme.Red;
            _relayTestResult.Text = "✗ " + ex.Message + (ex is RelayApiException rex ? $" ({rex.Code})" : "");
        }
        finally
        {
            _testRelayBtn.Enabled = true;
        }
    }

    private async void OnConnectClicked(object? sender, EventArgs e)
    {
        if (_busy) return;
        _errorLabel.Text = "";
        if (!ValidateName() || !ValidateWorkspace() || !ValidateRelay()) return;
        var name = _nameBox.Text.Trim();
        var workspace = _workspaceBox.Text.Trim();
        var relay = _relayBox.Text.Trim();

        SetBusy(true);
        _connectStatus.ForeColor = Theme.Muted;
        _connectStatus.Text = "Registering this device and opening the secure connection…";
        try
        {
            _agent.EnsureIdentity();
            _agent.Configure(relay, workspace, name);
            FillSummary();
            await _agent.ConnectAsync();
            ConnectedDuringWizard = true;
            _connectStatus.ForeColor = Theme.Green;
            _connectStatus.Text = $"Connected to {_agent.RelayBase}  ·  device {Widgets.Shorten(_agent.DeviceId, 8)}  ·  workspace {Path.GetFileName(workspace)}";
            try
            {
                var code = await _agent.CreatePairingCodeAsync();
                ShowCode(code);
            }
            catch (Exception ex)
            {
                _errorLabel.Text = "Connected, but the pairing code could not be created: " + ex.Message;
            }
        }
        catch (RelayApiException ex)
        {
            _connectStatus.ForeColor = Theme.Red;
            _connectStatus.Text = $"{ex.Message} ({ex.Code}). You can retry, or click Finish and connect from the main window.";
        }
        catch (Exception ex)
        {
            _connectStatus.ForeColor = Theme.Red;
            _connectStatus.Text = $"{ex.Message}  You can retry, or click Finish and connect from the main window.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ShowCode(PairingCodeInfo info)
    {
        _code = info;
        _codeLabel.Text = info.Code;
        var expires = Json.ParseIso(info.ExpiresAt);
        _codeExpiry.Text = expires == DateTime.MinValue
            ? $"Valid for {info.TtlSeconds} seconds · single use"
            : $"Expires at {expires.ToLocalTime():HH:mm:ss} · single use · generating a new code invalidates this one";
        _codeCard.Visible = true;
    }

    private void CopyCode()
    {
        if (_code == null) return;
        try
        {
            Clipboard.SetText(_code.Code);
            _errorLabel.ForeColor = Theme.Green;
            _errorLabel.Text = "Pairing code copied to the clipboard.";
        }
        catch
        {
            _errorLabel.ForeColor = Theme.Red;
            _errorLabel.Text = "Could not access the clipboard.";
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _connectBtn.Enabled = !busy;
        _nextBtn.Enabled = !busy;
        _backBtn.Enabled = !busy;
        _cancelBtn.Enabled = !busy;
        UseWaitCursor = busy;
    }

    private void FinishWizard()
    {
        if (!ValidateName() || !ValidateWorkspace() || !ValidateRelay()) return;
        try
        {
            _agent.EnsureIdentity();
            _agent.Configure(_relayBox.Text.Trim(), _workspaceBox.Text.Trim(), _nameBox.Text.Trim());
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
    }
}
