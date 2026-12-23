using OmniBridge.App.Ui;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.App.Pages;

/// <summary>Sessions, device credential rotation/revocation and the local audit log.</summary>
internal sealed class SecurityPage : UserControl
{
    private readonly MainForm _host;
    private readonly ListView _sessionsList;
    private readonly ListView _auditList;
    private readonly Label _tokenStatus;
    private readonly Button _revokeSelectedBtn;
    private readonly Button _revokeAllBtn;
    private readonly ToggleSwitch _rotateRevokesToggle;
    private readonly Button _rotateBtn;
    private readonly Button _revokeCredentialBtn;

    private readonly Dictionary<string, SessionSummary> _sessionRows = new(StringComparer.Ordinal);
    private string _auditSignature = "";
    private SessionSummary? _lastKnownSession;

    public SecurityPage(MainForm host)
    {
        _host = host;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Margin = new Padding(0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg, Margin = new Padding(0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 250));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        // ---------------------------------------------------------- sessions card
        var sessionsCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14) };
        sessionsCard.Controls.Add(Caption("AI SESSIONS", 18, 16));
        var sDesc = Widgets.Label("Each paired AI client gets its own session token. Revoking a session cuts the client off immediately.", 8.5f, Theme.Muted);
        sDesc.Location = new Point(112, 16);
        sessionsCard.Controls.Add(sDesc);

        _sessionsList = new ListView { Location = new Point(12, 44), Size = new Size(400, 130), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        Widgets.StyleListView(_sessionsList);
        _sessionsList.Columns.Add("Client", 150);
        _sessionsList.Columns.Add("Created", 140);
        _sessionsList.Columns.Add("Expires", 140);
        _sessionsList.Columns.Add("Last used", 140);
        _sessionsList.Columns.Add("Status", 90);
        _sessionsList.SelectedIndexChanged += (_, _) => UpdateButtons();
        sessionsCard.Controls.Add(_sessionsList);

        var refreshBtn = Widgets.Secondary("Refresh", 90);
        refreshBtn.Location = new Point(18, 202);
        refreshBtn.Height = 32;
        refreshBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        refreshBtn.Click += async (_, _) =>
        {
            await _host.RunActionAsync(async () =>
            {
                await _host.Agent.RefreshSessionsAsync();
                RefreshSessions();
            }, "Sessions refreshed.");
        };
        sessionsCard.Controls.Add(refreshBtn);

        _revokeSelectedBtn = Widgets.Secondary("Revoke selected", 132);
        _revokeSelectedBtn.Location = new Point(116, 202);
        _revokeSelectedBtn.Height = 32;
        _revokeSelectedBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _revokeSelectedBtn.Click += async (_, _) => await RevokeSelectedAsync();
        sessionsCard.Controls.Add(_revokeSelectedBtn);

        _revokeAllBtn = Widgets.Danger("Revoke all", 104);
        _revokeAllBtn.Location = new Point(256, 202);
        _revokeAllBtn.Height = 32;
        _revokeAllBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _revokeAllBtn.Click += async (_, _) => await RevokeAllAsync();
        sessionsCard.Controls.Add(_revokeAllBtn);
        root.Controls.Add(sessionsCard, 0, 0);

        // ---------------------------------------------------------- credential card
        var credCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14) };
        credCard.Controls.Add(Caption("DEVICE CREDENTIAL", 18, 16));
        var cDesc = new Label
        {
            Text = "The device credential is stored encrypted with Windows DPAPI and never shown. Rotate it if you suspect it leaked; revoking it ends every AI session.",
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(18, 40),
        };
        credCard.Controls.Add(cDesc);
        _tokenStatus = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Mono(8.5f),
            Location = new Point(18, 84),
            Size = new Size(600, 20),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        credCard.Controls.Add(_tokenStatus);

        _rotateBtn = Widgets.Secondary("Rotate credential", 150);
        _rotateBtn.Location = new Point(18, 116);
        _rotateBtn.Height = 34;
        _rotateBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _rotateBtn.Click += async (_, _) => await RotateAsync();
        credCard.Controls.Add(_rotateBtn);

        _revokeCredentialBtn = Widgets.Danger("Revoke credential", 150);
        _revokeCredentialBtn.Location = new Point(178, 116);
        _revokeCredentialBtn.Height = 34;
        _revokeCredentialBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _revokeCredentialBtn.Click += async (_, _) => await RevokeCredentialAsync();
        credCard.Controls.Add(_revokeCredentialBtn);

        _rotateRevokesToggle = new ToggleSwitch { Checked = true, Location = new Point(348, 122) };
        credCard.Controls.Add(_rotateRevokesToggle);
        var toggleLabel = Widgets.Label("also revoke all AI sessions", 9f, Theme.Muted);
        toggleLabel.Location = new Point(398, 124);
        credCard.Controls.Add(toggleLabel);
        root.Controls.Add(credCard, 0, 1);

        // ---------------------------------------------------------- audit card
        var auditCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        auditCard.Controls.Add(Caption("AUDIT LOG", 18, 16));
        var aDesc = Widgets.Label("Local, append-only record of security-relevant events (newest first). Never contains secrets or file contents.", 8.5f, Theme.Muted);
        aDesc.Location = new Point(100, 16);
        auditCard.Controls.Add(aDesc);
        _auditList = new ListView { Location = new Point(12, 44), Size = new Size(400, 160), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        Widgets.StyleListView(_auditList);
        _auditList.Columns.Add("Time", 140);
        _auditList.Columns.Add("Event", 190);
        _auditList.Columns.Add("Details", 460);
        auditCard.Controls.Add(_auditList);
        root.Controls.Add(auditCard, 0, 2);

        _host.AgentEventOnUi += ev =>
        {
            if (ev.Kind is AgentEventKind.SessionChanged or AgentEventKind.ConnectionChanged or AgentEventKind.PairingResult or AgentEventKind.PairingCode)
            {
                RefreshAll();
            }
        };
        _host.UiTick += () =>
        {
            // Keep the audit list fresh when new entries were written.
            if (Visible) RefreshAudit();
        };

        RefreshAll();
    }

    private static Label Caption(string text, int x, int y)
    {
        var l = Widgets.Label(text, 8.5f, Theme.Muted, FontStyle.Bold);
        l.Location = new Point(x, y);
        return l;
    }

    public void OnActivated()
    {
        RefreshAll();
        var agent = _host.Agent;
        if (agent.State == Core.Models.ConnectionState.Connected) _ = agent.RefreshSessionsAsync().ContinueWith(_ => _host.PostUi(RefreshAll), TaskScheduler.Default);
    }

    private void RefreshAll()
    {
        RefreshSessions();
        RefreshCredential();
        RefreshAudit();
    }

    private static string FormatLocal(string? iso, string format = "yyyy-MM-dd HH:mm")
    {
        var dt = Json.ParseIso(iso);
        return dt == DateTime.MinValue ? "—" : dt.ToLocalTime().ToString(format);
    }

    private void RefreshSessions()
    {
        var sessions = _host.Agent.GetSessions();
        var selectedId = _sessionsList.SelectedItems.Count > 0 ? _sessionsList.SelectedItems[0].Tag as string : null;
        _sessionRows.Clear();
        _sessionsList.BeginUpdate();
        _sessionsList.Items.Clear();
        foreach (var s in sessions)
        {
            var active = s.Active && (Json.ParseIso(s.ExpiresAt) == DateTime.MinValue || Json.ParseIso(s.ExpiresAt) > DateTime.UtcNow);
            var status = active ? "Active" : !string.IsNullOrEmpty(s.RevokedAt) ? "Revoked" : "Expired";
            var item = new ListViewItem([s.ClientName, FormatLocal(s.CreatedAt), FormatLocal(s.ExpiresAt), FormatLocal(s.LastUsedAt), status])
            {
                Tag = s.SessionId,
                ForeColor = active ? Theme.Text : Theme.Muted,
            };
            _sessionsList.Items.Add(item);
            _sessionRows[s.SessionId] = s;
            if (s.SessionId == selectedId) item.Selected = true;
        }
        if (sessions.Count == 0)
        {
            _sessionsList.Items.Add(new ListViewItem(["—", "no sessions", "", "", ""]) { ForeColor = Theme.Muted });
        }
        _sessionsList.EndUpdate();
        if (selectedId != null && _sessionRows.TryGetValue(selectedId, out var prev)) _lastKnownSession = prev;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var hasSelection = false;
        string? selectedId = null;
        if (_sessionsList.SelectedItems.Count > 0) selectedId = _sessionsList.SelectedItems[0].Tag as string;
        if (selectedId != null && _sessionRows.TryGetValue(selectedId, out var s))
        {
            hasSelection = s.Active;
            _lastKnownSession = s;
        }
        _revokeSelectedBtn.Enabled = hasSelection;
        var anyActive = _sessionRows.Values.Any(s => s.Active);
        _revokeAllBtn.Enabled = anyActive || _host.Agent.State == Core.Models.ConnectionState.Connected;
    }

    private void RefreshCredential()
    {
        var agent = _host.Agent;
        var identity = agent.HasIdentity;
        if (!identity)
        {
            _tokenStatus.Text = "No local identity yet";
            _tokenStatus.ForeColor = Theme.Muted;
        }
        else if (agent.HasDeviceToken)
        {
            _tokenStatus.Text = $"DPAPI-protected credential stored for device {Widgets.Shorten(agent.DeviceId, 8)} · relay {agent.RelayBase} · {agent.StatusText}";
            _tokenStatus.ForeColor = Theme.Text;
        }
        else
        {
            _tokenStatus.Text = $"Device {Widgets.Shorten(agent.DeviceId, 8)} has no relay credential. Connect to register one.";
            _tokenStatus.ForeColor = Theme.Yellow;
        }
        _rotateBtn.Enabled = agent.HasDeviceToken;
        _revokeCredentialBtn.Enabled = agent.HasDeviceToken;
    }

    private void RefreshAudit()
    {
        var entries = _host.Agent.RecentAudit(150);
        var signature = entries.Count == 0 ? "0" : $"{entries.Count}:{entries[0].Timestamp}:{entries[0].Event}";
        if (signature == _auditSignature) return;
        _auditSignature = signature;
        _auditList.BeginUpdate();
        _auditList.Items.Clear();
        if (entries.Count == 0)
        {
            _auditList.Items.Add(new ListViewItem(["—", "no events yet", ""]) { ForeColor = Theme.Muted });
        }
        else
        {
            foreach (var entry in entries)
            {
                var time = FormatLocal(entry.Timestamp, "yyyy-MM-dd HH:mm:ss");
                var detail = entry.Detail.HasValue ? entry.Detail.Value.GetRawText() : "";
                if (detail.Length > 300) detail = detail[..300] + "…";
                var item = new ListViewItem([time, entry.Event, detail]);
                if (entry.Event.StartsWith("approval", StringComparison.Ordinal)) item.ForeColor = Theme.Yellow;
                else if (entry.Event.Contains("failed", StringComparison.OrdinalIgnoreCase) || entry.Event.Contains("error", StringComparison.OrdinalIgnoreCase) || entry.Event.Contains("revoked", StringComparison.OrdinalIgnoreCase)) item.ForeColor = Theme.Red;
                else if (entry.Event.StartsWith("task.completed", StringComparison.Ordinal) || entry.Event.StartsWith("session.created", StringComparison.Ordinal) || entry.Event.StartsWith("connect.completed", StringComparison.Ordinal)) item.ForeColor = Theme.Green;
                _auditList.Items.Add(item);
            }
        }
        _auditList.EndUpdate();
    }

    // ------------------------------------------------------------------ actions

    private async Task RevokeSelectedAsync()
    {
        if (_sessionsList.SelectedItems.Count == 0) return;
        var id = _sessionsList.SelectedItems[0].Tag as string;
        if (string.IsNullOrEmpty(id)) return;
        var name = _sessionRows.TryGetValue(id, out var s) ? s.ClientName : "this client";
        if (!_host.Confirm("Revoke session", $"Revoke the session for '{name}'?\n\nThe AI client loses access immediately and must pair again.")) return;
        await _host.RunActionAsync(async () =>
        {
            var result = await _host.Agent.RevokeSessionsAsync(id);
            RefreshAll();
            if (result.RevokedSessionIds.Length == 0) throw new InvalidOperationException("That session was already inactive.");
        }, "Session revoked.");
        RefreshAll();
    }

    private async Task RevokeAllAsync()
    {
        if (!_host.Confirm("Revoke all AI sessions", "Revoke every active AI session?\n\nAll paired AI clients lose access immediately and must pair again.")) return;
        await _host.RunActionAsync(async () =>
        {
            var result = await _host.Agent.RevokeSessionsAsync(null);
            RefreshAll();
            if (result.RevokedSessionIds.Length == 0) throw new InvalidOperationException("There were no active sessions to revoke.");
        }, "All AI sessions revoked.");
        RefreshAll();
    }

    private async Task RotateAsync()
    {
        var revoke = _rotateRevokesToggle.Checked;
        var message = revoke
            ? "Rotate the device credential and revoke all AI sessions?\n\nThe device reconnects with a new credential and every AI client must pair again."
            : "Rotate the device credential?\n\nA new credential is issued and the connection is re-established; existing AI sessions stay valid.";
        if (!_host.Confirm("Rotate device credential", message)) return;
        await _host.RunActionAsync(async () =>
        {
            var result = await _host.Agent.RotateTokenAsync(revoke);
            RefreshAll();
        }, revoke ? "Credential rotated and AI sessions revoked." : "Credential rotated. Existing sessions stay valid.");
        RefreshAll();
    }

    private async Task RevokeCredentialAsync()
    {
        if (!_host.Confirm("Revoke device credential", "Revoke the device credential?\n\nEvery AI session is ended, the device disconnects, and the credential is deleted. Reconnect to register a new one.")) return;
        await _host.RunActionAsync(async () =>
        {
            await _host.Agent.RevokeCredentialAsync();
            RefreshAll();
        }, "Device credential revoked. Reconnect to register a new credential.");
        RefreshAll();
    }
}
