using OmniBridge.App.Ui;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;

namespace OmniBridge.App.Dialogs;

/// <summary>Modal prompt shown when an AI-requested operation needs local approval (level 2+).</summary>
internal sealed class ApprovalDialog : Form
{
    private readonly TaskApprovalRequest _request;
    private readonly Label _errorLabel;

    public ApprovalOutcome Outcome { get; private set; } = ApprovalOutcome.Rejected;
    public bool CancelledBySystem { get; set; }

    public ApprovalDialog(TaskApprovalRequest request)
    {
        _request = request;
        var t = request.Task;
        var a = request.Approval;

        Text = "OmniBridge - Approval required";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Base(9.5f);
        ClientSize = new Size(640, 600);

        var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, AutoScroll = true };

        var header = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Theme.Card };
        var title = Widgets.Label("Approval required", 15f, Theme.Text, FontStyle.Bold);
        title.Location = new Point(22, 14);
        header.Controls.Add(title);
        var sub = Widgets.Label($"{t.ClientName} wants to run  {t.Operation}   ·   task {Widgets.Shorten(t.TaskId, 8)}", 9f, Theme.Muted);
        sub.Location = new Point(24, 46);
        header.Controls.Add(sub);
        var levelText = a.PermissionLevel >= 3
            ? "LEVEL 3 · RESTRICTED"
            : a.PermissionLevel == 2 ? "LEVEL 2 · APPROVAL REQUIRED" : "LEVEL 1 · AUTOMATIC";
        var levelColor = a.PermissionLevel >= 3 ? Theme.Red : a.PermissionLevel == 2 ? Theme.Yellow : Theme.Green;
        var level = Widgets.Label(levelText, 8.5f, levelColor, FontStyle.Bold);
        level.AutoSize = false;
        level.TextAlign = ContentAlignment.MiddleRight;
        level.Size = new Size(280, 24);
        level.Location = new Point(header.Width - 302, 16);
        level.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(level);
        var cat = Widgets.Label($"permission category: {(a.Category ?? t.Operation)}", 8.5f, Theme.Muted);
        cat.AutoSize = false;
        cat.TextAlign = ContentAlignment.MiddleRight;
        cat.Size = new Size(280, 20);
        cat.Location = new Point(header.Width - 302, 42);
        cat.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(cat);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 68, BackColor = Theme.Sidebar };
        var auditNote = Widgets.Label("Approved and rejected requests are recorded in the local audit log.", 8.5f, Theme.Muted);
        auditNote.Location = new Point(22, 26);
        footer.Controls.Add(auditNote);
        var approve = Widgets.Button("Approve", Theme.Accent, Color.White, 150, 38, Theme.AccentDark);
        approve.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        approve.Location = new Point(footer.Width - 150 - 20, 15);
        approve.Click += (_, _) =>
        {
            Outcome = ApprovalOutcome.Approved;
            DialogResult = DialogResult.OK;
            Close();
        };
        var reject = Widgets.Button("Reject", Color.FromArgb(69, 26, 32), Color.FromArgb(254, 202, 202), 130, 38, Color.FromArgb(94, 34, 42), Color.FromArgb(127, 45, 55));
        reject.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        reject.Location = new Point(footer.Width - 150 - 130 - 32, 15);
        reject.Click += (_, _) =>
        {
            Outcome = ApprovalOutcome.Rejected;
            DialogResult = DialogResult.Cancel;
            Close();
        };
        footer.Controls.Add(approve);
        footer.Controls.Add(reject);

        Controls.Add(body);
        Controls.Add(header);
        Controls.Add(footer);

        // ---- scrollable body content
        var stack = new StackLayout(body, 24);
        stack.AddLabel("WHAT WILL HAPPEN", 8.5f, Theme.Muted, FontStyle.Bold, 6);
        stack.AddLabel(string.IsNullOrWhiteSpace(a.What) ? t.Operation : a.What!, 11.5f, Theme.Text, FontStyle.Bold, 16);

        var why = string.IsNullOrWhiteSpace(a.Why) ? t.Reason : a.Why;
        if (!string.IsNullOrWhiteSpace(why))
        {
            stack.AddLabel("WHY THE AI SAYS IT NEEDS THIS", 8.5f, Theme.Muted, FontStyle.Bold, 6);
            stack.AddLabel("“" + why.Trim() + "”", 10f, Color.FromArgb(203, 213, 225), FontStyle.Italic, 16);
        }

        if (a.Affected is { Length: > 0 })
        {
            stack.AddLabel("AFFECTED", 8.5f, Theme.Muted, FontStyle.Bold, 6);
            foreach (var item in a.Affected.Take(12))
            {
                var text = item.Length > 400 ? item[..400] + "…" : item;
                stack.AddLabel("•  " + text, 9.5f, Theme.Text, FontStyle.Regular, 3, mono: true);
            }
            if (a.Affected.Length > 12)
            {
                stack.AddLabel($"… and {a.Affected.Length - 12} more item(s)", 9f, Theme.Muted, gapAfter: 3);
            }
            stack.AddLabel("", 4f, gapAfter: 8);
        }

        if (!string.IsNullOrWhiteSpace(a.Consequences))
        {
            stack.AddLabel("CONSEQUENCES", 8.5f, Theme.Muted, FontStyle.Bold, 6);
            stack.AddLabel(a.Consequences!, 10f, Theme.Text, FontStyle.Regular, 16);
        }

        var reversible = a.Reversible == true
            ? "Reversible: yes - the change can be undone."
            : a.Reversible == false ? "Reversible: no - this action cannot be undone automatically." : "Reversibility: not specified.";
        stack.AddLabel(reversible, 9f, a.Reversible == false ? Theme.Yellow : Theme.Green, FontStyle.Bold, 10);

        _errorLabel = stack.AddLabel("", 9f, Theme.Red, FontStyle.Regular, 6);
        _errorLabel.Visible = false;
        stack.Finish();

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
            Outcome = ApprovalOutcome.Rejected;
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing through X counts as a rejection unless the engine cancelled the request.
        if (DialogResult == DialogResult.None && !CancelledBySystem)
        {
            Outcome = ApprovalOutcome.Rejected;
        }
        base.OnFormClosing(e);
    }
}
