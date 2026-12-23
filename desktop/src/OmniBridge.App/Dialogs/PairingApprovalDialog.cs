using OmniBridge.App.Ui;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;

namespace OmniBridge.App.Dialogs;

/// <summary>
/// Modal prompt for a pairing request. The AI is never granted access automatically:
/// a live local approval is required for every new client session.
/// </summary>
internal sealed class PairingApprovalDialog : Form
{
    private readonly PairingRequestInfo _request;

    public bool Approved { get; private set; }
    public bool CancelledBySystem { get; set; }

    public PairingApprovalDialog(PairingRequestInfo request)
    {
        _request = request;

        Text = "OmniBridge - Pairing request";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Base(9.5f);
        ClientSize = new Size(580, 470);

        var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };

        var header = new Panel { Dock = DockStyle.Top, Height = 74, BackColor = Theme.Card };
        var title = Widgets.Label("Pairing request", 15f, Theme.Text, FontStyle.Bold);
        title.Location = new Point(22, 14);
        header.Controls.Add(title);
        var sub = Widgets.Label("A new AI client wants to pair with this PC", 9f, Theme.Muted);
        sub.Location = new Point(24, 45);
        header.Controls.Add(sub);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 68, BackColor = Theme.Sidebar };
        var approve = Widgets.Button("Approve pairing", Theme.Accent, Color.White, 170, 38, Theme.AccentDark);
        approve.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        approve.Location = new Point(footer.Width - 170 - 20, 15);
        approve.Click += (_, _) =>
        {
            Approved = true;
            DialogResult = DialogResult.OK;
            Close();
        };
        var reject = Widgets.Button("Reject", Color.FromArgb(69, 26, 32), Color.FromArgb(254, 202, 202), 130, 38, Color.FromArgb(94, 34, 42), Color.FromArgb(127, 45, 55));
        reject.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        reject.Location = new Point(footer.Width - 170 - 130 - 32, 15);
        reject.Click += (_, _) =>
        {
            Approved = false;
            DialogResult = DialogResult.Cancel;
            Close();
        };
        footer.Controls.Add(approve);
        footer.Controls.Add(reject);

        Controls.Add(body);
        Controls.Add(header);
        Controls.Add(footer);

        var stack = new StackLayout(body, 24);

        var card = new RoundedPanel { FillColor = Theme.Card, BorderColor = Theme.Border, CornerRadius = 10, Padding = new Padding(16) };
        card.Width = stack.ContentWidth;
        card.Height = 150;
        var cardTitle = Widgets.Label("CLIENT NAME", 8.5f, Theme.Muted, FontStyle.Bold);
        cardTitle.Location = new Point(16, 14);
        card.Controls.Add(cardTitle);
        var client = Widgets.Label(string.IsNullOrWhiteSpace(request.ClientName) ? "(unnamed client)" : request.ClientName, 17f, Theme.Text, FontStyle.Bold);
        client.Location = new Point(16, 36);
        client.MaximumSize = new Size(stack.ContentWidth - 36, 0);
        card.Controls.Add(client);
        var claim = Widgets.Label($"claim {request.ClaimId}", 8.5f, Theme.Muted);
        claim.Location = new Point(16, 82);
        claim.AutoSize = false;
        claim.Size = new Size(stack.ContentWidth - 32, 18);
        claim.AutoEllipsis = true;
        card.Controls.Add(claim);
        var requested = Json.ParseIso(request.RequestedAt);
        var expires = Json.ParseIso(request.ExpiresAt);
        var times = $"requested {requested.ToLocalTime():HH:mm:ss}   ·   expires {expires.ToLocalTime():HH:mm:ss}";
        var timesLabel = Widgets.Label(times, 8.5f, Theme.Muted);
        timesLabel.Location = new Point(16, 104);
        card.Controls.Add(timesLabel);
        stack.Add(card, 18);

        stack.AddLabel("Only approve if you are pairing this AI client right now using the pairing code shown in OmniBridge.", 10.5f, Theme.Text, FontStyle.Bold, 10);
        stack.AddLabel("Approving creates a session that can run the tools you have enabled on this PC. Operations that need approval will still ask you first, and you can revoke the session at any time from the Security page.", 9.5f, Theme.Muted, FontStyle.Regular, 10);
        stack.AddLabel("If you did not expect this request, reject it. The pairing code stays secret unless you shared it.", 9f, Theme.Yellow, FontStyle.Bold, 10);

        Shown += (_, _) =>
        {
            Native.SetForegroundWindow(Handle);
            reject.Focus();
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseDarkTitleBar(this);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Approved = false;
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (DialogResult == DialogResult.None && !CancelledBySystem)
        {
            Approved = false;
        }
        base.OnFormClosing(e);
    }
}
