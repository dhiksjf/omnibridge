using System.Text.Json;
using OmniBridge.App.Ui;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;

namespace OmniBridge.App.Pages;

/// <summary>Dashboard: connection state, pairing code, sessions summary, recent activity and quick guide.</summary>
internal sealed class DashboardPage : UserControl
{
    private readonly MainForm _host;

    private readonly Pill _statusPill;
    private readonly Label _relayLabel;
    private readonly Label _deviceLabel;
    private readonly Button _connectBtn;

    private readonly Label _codeLabel;
    private readonly Label _codeExpiry;
    private readonly Button _newCodeBtn;
    private readonly Button _copyBtn;

    private readonly Label _sessionBig;
    private readonly Label _sessionSub;

    private readonly ListView _activityList;
    private readonly Label _guideBody;

    private int _ticks;
    private string _lastActivitySignature = "";

    public DashboardPage(MainForm host)
    {
        _host = host;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Margin = new Padding(0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg, Margin = new Padding(0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 208));
        Controls.Add(root);

        // ---------------------------------------------------------- top row: 3 cards
        var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0), BackColor = Theme.Bg };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // ---- connection card
        var connCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 14, 14) };
        connCard.Controls.Add(Caption("CONNECTION", 18, 16));
        _statusPill = new Pill { Location = new Point(18, 38), Size = new Size(150, 28) };
        connCard.Controls.Add(_statusPill);
        _relayLabel = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Mono(8.5f),
            Location = new Point(18, 74),
            Size = new Size(260, 20),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        connCard.Controls.Add(_relayLabel);
        _deviceLabel = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(18, 96),
            Size = new Size(260, 20),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        connCard.Controls.Add(_deviceLabel);
        _connectBtn = Widgets.Secondary("Connect", 118);
        _connectBtn.Location = new Point(18, 122);
        _connectBtn.Height = 32;
        _connectBtn.Click += async (_, _) =>
        {
            var agent = _host.Agent;
            if (agent.State == ConnectionState.Connected)
            {
                await _host.RunActionAsync(async () =>
                {
                    await agent.DisconnectAsync(revokeSessions: false);
                }, "Disconnected from the relay. AI sessions are kept; revoke them in Security.");
            }
            else
            {
                await _host.RunActionAsync(async () =>
                {
                    await agent.ConnectAsync();
                    await agent.RefreshSessionsAsync();
                }, "Connected to the relay.");
            }
            RefreshAll();
        };
        connCard.Controls.Add(_connectBtn);
        top.Controls.Add(connCard, 0, 0);

        // ---- pairing code card
        var codeCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 14, 14) };
        codeCard.Controls.Add(Caption("PAIRING CODE", 18, 16));
        _codeLabel = new Label
        {
            Text = "---- ----",
            AutoSize = true,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Mono(25f, FontStyle.Bold),
            Location = new Point(15, 36),
        };
        codeCard.Controls.Add(_codeLabel);
        _codeExpiry = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(18, 94),
            Size = new Size(260, 20),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        codeCard.Controls.Add(_codeExpiry);
        _newCodeBtn = Widgets.Primary("New code", 112);
        _newCodeBtn.Location = new Point(18, 122);
        _newCodeBtn.Height = 32;
        _newCodeBtn.Font = Theme.Base(9f, FontStyle.Bold);
        _newCodeBtn.Click += async (_, _) => await _host.EnsurePairingCodeAsync(force: true);
        codeCard.Controls.Add(_newCodeBtn);
        _copyBtn = Widgets.Secondary("Copy", 86);
        _copyBtn.Location = new Point(138, 122);
        _copyBtn.Height = 32;
        _copyBtn.Font = Theme.Base(9f, FontStyle.Bold);
        _copyBtn.Click += (_, _) => CopyCode();
        codeCard.Controls.Add(_copyBtn);
        top.Controls.Add(codeCard, 1, 0);

        // ---- sessions card
        var sessCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14) };
        sessCard.Controls.Add(Caption("AI SESSIONS", 18, 16));
        _sessionBig = Widgets.Label("0 active", 22f, Theme.Muted, FontStyle.Bold);
        _sessionBig.Location = new Point(18, 36);
        sessCard.Controls.Add(_sessionBig);
        _sessionSub = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(9f),
            Location = new Point(18, 86),
            Size = new Size(260, 20),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        sessCard.Controls.Add(_sessionSub);
        var revokeAll = Widgets.Secondary("Revoke all", 96);
        revokeAll.Location = new Point(18, 122);
        revokeAll.Height = 32;
        revokeAll.Font = Theme.Base(9f, FontStyle.Bold);
        revokeAll.Click += async (_, _) => await RevokeAllAsync();
        sessCard.Controls.Add(revokeAll);
        var manage = Widgets.Secondary("Manage →", 96);
        manage.Location = new Point(122, 122);
        manage.Height = 32;
        manage.Font = Theme.Base(9f, FontStyle.Bold);
        manage.Click += (_, _) => _host.Navigate("security");
        sessCard.Controls.Add(manage);
        top.Controls.Add(sessCard, 2, 0);

        root.Controls.Add(top, 0, 0);

        // ---------------------------------------------------------- recent activity
        var activityCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14) };
        activityCard.Controls.Add(Caption("RECENT ACTIVITY", 18, 16));
        _activityList = new ListView { Location = new Point(14, 44), Size = new Size(400, 200), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        Widgets.StyleListView(_activityList);
        _activityList.Columns.Add("Time", 90);
        _activityList.Columns.Add("Event", 180);
        _activityList.Columns.Add("Details", 420);
        activityCard.Controls.Add(_activityList);
        root.Controls.Add(activityCard, 0, 1);

        // ---------------------------------------------------------- quick guide
        var guideCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        guideCard.Controls.Add(Caption("PAIR YOUR AI CLIENT", 18, 16));
        _guideBody = new Label
        {
            Text = "",
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Base(9.5f),
            Location = new Point(20, 44),
        };
        guideCard.Controls.Add(_guideBody);
        guideCard.Resize += (_, _) =>
        {
            _guideBody.MaximumSize = new Size(Math.Max(200, guideCard.ClientSize.Width - 40), 0);
        };
        root.Controls.Add(guideCard, 0, 2);

        _host.AgentEventOnUi += OnAgentEvent;
        _host.UiTick += OnTick;
        RefreshAll();
    }

    private static Label Caption(string text, int x, int y)
    {
        var l = Widgets.Label(text, 8.5f, Theme.Muted, FontStyle.Bold);
        l.Location = new Point(x, y);
        return l;
    }

    // ------------------------------------------------------------------ events

    private void OnAgentEvent(AgentEvent ev)
    {
        switch (ev.Kind)
        {
            case AgentEventKind.ConnectionChanged:
            case AgentEventKind.PairingCode:
            case AgentEventKind.SessionChanged:
            case AgentEventKind.TaskUpdated:
            case AgentEventKind.PairingResult:
                RefreshAll();
                break;
        }
    }

    private void OnTick()
    {
        _ticks++;
        RefreshCode();
        if (_ticks % 15 == 0)
        {
            var agent = _host.Agent;
            if (agent.State == ConnectionState.Connected) _ = agent.RefreshSessionsAsync();
            RefreshSessions();
            RefreshActivity();
        }
    }

    public void OnActivated()
    {
        RefreshAll();
    }

    public void RefreshAll()
    {
        RefreshConnection();
        RefreshCode();
        RefreshSessions();
        RefreshActivity();
        RefreshGuide();
    }

    // ------------------------------------------------------------------ refresh

    private void RefreshConnection()
    {
        var agent = _host.Agent;
        var state = agent.State;
        _statusPill.Text = agent.StatusText;
        _statusPill.PillColor = state switch
        {
            ConnectionState.Connected => Theme.Green,
            ConnectionState.Connecting or ConnectionState.Authenticating => Theme.Accent,
            ConnectionState.Reconnecting => Theme.Yellow,
            _ => Theme.Muted,
        };
        _relayLabel.Text = string.IsNullOrEmpty(agent.RelayBase) ? "No relay configured" : agent.RelayBase;
        _deviceLabel.Text = $"{agent.Config.DeviceName}  ·  {Widgets.Shorten(agent.DeviceId, 8)}";
        _connectBtn.Text = state == ConnectionState.Connected ? "Disconnect" : "Connect";
        _connectBtn.Enabled = state is not (ConnectionState.Connecting or ConnectionState.Authenticating);
    }

    private void RefreshCode()
    {
        var agent = _host.Agent;
        var code = agent.CurrentPairingCode;
        if (code == null)
        {
            _codeLabel.Text = "---- ----";
            _codeLabel.ForeColor = Theme.Muted;
            _codeExpiry.Text = agent.IsConnected ? "No active code. Click New code." : "Connect to generate a pairing code.";
            return;
        }
        _codeLabel.Text = code.Code;
        var exp = Json.ParseIso(code.ExpiresAt);
        var remaining = exp - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _codeLabel.ForeColor = Theme.Muted;
            _codeExpiry.Text = "Expired · click New code";
        }
        else
        {
            _codeLabel.ForeColor = Theme.Text;
            _codeExpiry.Text = $"Expires in {(int)remaining.TotalMinutes}:{remaining.Seconds:00} · single use · code #{code.PairingId[..Math.Min(4, code.PairingId.Length)]}";
        }
    }

    private void RefreshSessions()
    {
        var sessions = _host.Agent.GetSessions();
        var active = sessions.Count(IsActive);
        _sessionBig.Text = active == 0 ? "0 active" : $"{active} active";
        _sessionBig.ForeColor = active > 0 ? Theme.Text : Theme.Muted;
        if (sessions.Count == 0)
        {
            _sessionSub.Text = "No AI clients paired yet";
        }
        else
        {
            var inactive = sessions.Count - active;
            _sessionSub.Text = $"{sessions.Count} paired · {inactive} inactive or expired";
        }
    }

    private static bool IsActive(SessionSummary s)
    {
        if (!s.Active) return false;
        var exp = Json.ParseIso(s.ExpiresAt);
        return exp == DateTime.MinValue || exp > DateTime.UtcNow;
    }

    private void RefreshActivity()
    {
        var entries = _host.Agent.RecentAudit(60);
        var signature = entries.Count == 0 ? "0" : $"{entries.Count}:{entries[0].Timestamp}:{entries[0].Event}";
        if (signature == _lastActivitySignature) return;
        _lastActivitySignature = signature;

        _activityList.BeginUpdate();
        _activityList.Items.Clear();
        if (entries.Count == 0)
        {
            _activityList.Items.Add(new ListViewItem(["—", "no activity yet", ""]) { ForeColor = Theme.Muted });
        }
        else
        {
            foreach (var entry in entries)
            {
                var time = Json.ParseIso(entry.Timestamp).ToLocalTime().ToString("HH:mm:ss");
                var detail = entry.Detail.HasValue ? entry.Detail.Value.GetRawText() : "";
                if (detail.Length > 220) detail = detail[..220] + "…";
                var item = new ListViewItem([time, entry.Event, detail]);
                if (entry.Event.StartsWith("approval", StringComparison.Ordinal)) item.ForeColor = Theme.Yellow;
                else if (entry.Event.StartsWith("task.failed", StringComparison.Ordinal) || entry.Event.StartsWith("connect.failed", StringComparison.Ordinal) || entry.Event.Contains("error", StringComparison.OrdinalIgnoreCase)) item.ForeColor = Theme.Red;
                else if (entry.Event.StartsWith("task.completed", StringComparison.Ordinal) || entry.Event.StartsWith("session.created", StringComparison.Ordinal)) item.ForeColor = Theme.Green;
                _activityList.Items.Add(item);
            }
        }
        _activityList.EndUpdate();
    }

    private void RefreshGuide()
    {
        var agent = _host.Agent;
        var connected = agent.State == ConnectionState.Connected;
        _guideBody.Text =
            $"1.  {(connected ? "Copy the pairing code above (click Copy)." : "Connect to the relay, then generate a pairing code.")}\n" +
            "2.  Give AI_INSTRUCTIONS.md and the code to your AI client — it claims the code at the relay.\n" +
            "3.  Approve the pairing prompt on this PC. The AI then gets its own revocable session token.\n" +
            "Level-2 actions still ask for your approval here; see Security to manage sessions.";
    }

    private void CopyCode()
    {
        var code = _host.Agent.CurrentPairingCode;
        if (code == null)
        {
            _host.ShowToast("No pairing code to copy yet.", error: true);
            return;
        }
        try
        {
            Clipboard.SetText(code.Code);
            _host.ShowToast($"Pairing code {code.Code} copied to the clipboard.");
        }
        catch
        {
            _host.ShowToast("Could not access the clipboard.", error: true);
        }
    }

    private async Task RevokeAllAsync()
    {
        if (!_host.Confirm("Revoke all AI sessions", "Revoke every paired AI session?\n\nAll AI clients will lose access immediately and must pair again.")) return;
        await _host.RunActionAsync(async () =>
        {
            var result = await _host.Agent.RevokeSessionsAsync(null);
            RefreshSessions();
            if (result.RevokedSessionIds.Length == 0) throw new InvalidOperationException("There were no active sessions to revoke.");
        }, "All AI sessions revoked.");
        RefreshSessions();
    }
}
