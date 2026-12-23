using OmniBridge.App.Ui;
using OmniBridge.Core.Models;
using OmniBridge.Core.Tasks;

namespace OmniBridge.App.Pages;

/// <summary>Live view of every task received from the relay, with status, progress and details.</summary>
internal sealed class TasksPage : UserControl
{
    private readonly MainForm _host;
    private readonly ListView _list;
    private readonly Label _detailTitle;
    private readonly Label _detailStatus;
    private readonly Label _detailMeta;
    private readonly TextBox _detailBody;

    private string _selectedId = "";
    private string _signature = "";

    public TasksPage(MainForm host)
    {
        _host = host;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Margin = new Padding(0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg, Margin = new Padding(0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57f));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        // ---- list card
        var listCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 14, 0) };
        var caption = Widgets.Label("TASKS", 8.5f, Theme.Muted, FontStyle.Bold);
        caption.Location = new Point(18, 16);
        listCard.Controls.Add(caption);
        var hint = Widgets.Label("Updates arrive in real time. Level-2 operations open an approval dialog.", 8.5f, Theme.Muted);
        hint.Location = new Point(80, 16);
        listCard.Controls.Add(hint);

        _list = new ListView { Location = new Point(12, 42), Size = new Size(380, 300), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        Widgets.StyleListView(_list);
        _list.Columns.Add("Time", 68);
        _list.Columns.Add("Operation", 116);
        _list.Columns.Add("Client", 84);
        _list.Columns.Add("Status", 150);
        _list.Columns.Add("Duration", 66);
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (_list.SelectedItems.Count > 0 && _list.SelectedItems[0].Tag is string id)
            {
                _selectedId = id;
                RefreshDetail();
            }
        };
        listCard.Controls.Add(_list);
        root.Controls.Add(listCard, 0, 0);

        // ---- detail card
        var detailCard = new RoundedPanel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        var dCaption = Widgets.Label("TASK DETAILS", 8.5f, Theme.Muted, FontStyle.Bold);
        dCaption.Location = new Point(18, 16);
        detailCard.Controls.Add(dCaption);
        _detailTitle = new Label
        {
            Text = "No task selected",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Base(14f, FontStyle.Bold),
            Location = new Point(18, 42),
            Size = new Size(320, 30),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        detailCard.Controls.Add(_detailTitle);
        _detailStatus = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Base(10f, FontStyle.Bold),
            Location = new Point(18, 74),
            Size = new Size(320, 22),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        detailCard.Controls.Add(_detailStatus);
        _detailMeta = new Label
        {
            Text = "",
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Muted,
            BackColor = Color.Transparent,
            Font = Theme.Mono(8.5f),
            Location = new Point(18, 98),
            Size = new Size(320, 18),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        detailCard.Controls.Add(_detailMeta);
        _detailBody = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Theme.InputBg,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.None,
            Font = Theme.Mono(9f),
            Location = new Point(18, 126),
            Size = new Size(300, 280),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
        };
        detailCard.Controls.Add(_detailBody);
        root.Controls.Add(detailCard, 1, 0);

        _host.AgentEventOnUi += ev =>
        {
            if (ev.Kind == AgentEventKind.TaskUpdated) RefreshListIfChanged();
        };
        _host.UiTick += () => RefreshListIfChanged();

        RefreshListIfChanged();
        RefreshDetail();
    }

    public void OnActivated() => RefreshListIfChanged();

    private static readonly Dictionary<string, Color> StatusColors = new(StringComparer.Ordinal)
    {
        ["QUEUED"] = Theme.Purple,
        ["WAITING_FOR_APPROVAL"] = Theme.Yellow,
        ["RUNNING"] = Theme.Accent,
        ["COMPLETED"] = Theme.Green,
        ["FAILED"] = Theme.Red,
        ["CANCELLED"] = Theme.Muted,
        ["EXPIRED"] = Theme.Muted,
    };

    private static string FormatDuration(long? ms)
    {
        if (ms == null) return "—";
        if (ms < 1000) return $"{ms} ms";
        if (ms < 60_000) return $"{ms / 1000.0:0.0} s";
        return $"{(int)(ms / 60_000)}m {(int)((ms % 60_000) / 1000)}s";
    }

    private void RefreshListIfChanged()
    {
        var snapshots = _host.Agent.Engine.GetSnapshots();
        var signature = string.Join("|", snapshots.Select(s => $"{s.TaskId}:{s.Status}:{s.Progress}:{s.Approval?.State}:{s.ProgressMessage}"));
        if (signature == _signature)
        {
            if (_selectedId.Length > 0) RefreshDetail();
            return;
        }
        _signature = signature;
        if (_selectedId.Length > 0 && snapshots.All(s => s.TaskId != _selectedId)) _selectedId = "";
        if (_selectedId.Length == 0 && snapshots.Count > 0) _selectedId = snapshots[0].TaskId;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var snap in snapshots)
        {
            var item = new ListViewItem([snap.CreatedAtUtc.ToLocalTime().ToString("HH:mm:ss"), snap.Operation, snap.ClientName, snap.Status, FormatDuration(snap.DurationMs)])
            {
                Tag = snap.TaskId,
                ForeColor = StatusColors.GetValueOrDefault(snap.Status, Theme.Text),
            };
            _list.Items.Add(item);
            if (snap.TaskId == _selectedId) item.Selected = true;
        }
        if (_list.SelectedItems.Count == 0 && _list.Items.Count > 0) _list.Items[0].Selected = true;
        _list.EndUpdate();
        RefreshDetail();
    }

    private TaskSnapshot? FindSnapshot(string taskId) =>
        _host.Agent.Engine.GetSnapshots().FirstOrDefault(s => s.TaskId == taskId);

    private void RefreshDetail()
    {
        var snap = _selectedId.Length == 0 ? null : FindSnapshot(_selectedId);
        if (snap == null)
        {
            _detailTitle.Text = "No task selected";
            _detailStatus.Text = "";
            _detailStatus.ForeColor = Theme.Muted;
            _detailMeta.Text = "";
            _detailBody.Text = "Tasks sent by paired AI clients appear here as soon as they reach this device.\r\n\r\nSelect a task to see its approval history, error details and output preview.";
            return;
        }
        _detailTitle.Text = $"{snap.Operation}";
        var statusText = snap.Status;
        if (snap.Status == "RUNNING" && snap.Progress.HasValue) statusText += $" · {snap.Progress}%";
        if (snap.Status == "WAITING_FOR_APPROVAL") statusText += " · waiting for you";
        if (snap.CancelRequested && snap.Status is "RUNNING" or "WAITING_FOR_APPROVAL") statusText += " · cancel requested";
        _detailStatus.Text = statusText;
        _detailStatus.ForeColor = StatusColors.GetValueOrDefault(snap.Status, Theme.Text);
        _detailMeta.Text = $"{snap.TaskId}  ·  from {snap.ClientName}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Status      {snap.Status}");
        sb.AppendLine($"Received    {snap.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} (local)");
        if (snap.StartedAtUtc.HasValue) sb.AppendLine($"Started     {snap.StartedAtUtc.Value.ToLocalTime():HH:mm:ss}");
        if (snap.CompletedAtUtc.HasValue) sb.AppendLine($"Finished    {snap.CompletedAtUtc.Value.ToLocalTime():HH:mm:ss}");
        sb.AppendLine($"Duration    {FormatDuration(snap.DurationMs)}");
        if (snap.Stage != null) sb.AppendLine($"Stage       {snap.Stage}");
        if (!string.IsNullOrWhiteSpace(snap.Reason)) sb.AppendLine($"Reason      {snap.Reason}");
        if (!string.IsNullOrWhiteSpace(snap.ProgressMessage) && snap.Status == "RUNNING") sb.AppendLine($"Progress    {snap.ProgressMessage}");
        if (snap.Approval != null)
        {
            var a = snap.Approval;
            sb.AppendLine();
            sb.AppendLine("-- approval --------------------------------------------------");
            sb.AppendLine($"Level       {a.PermissionLevel}  ({a.Category ?? "n/a"})");
            sb.AppendLine($"State       {a.State}");
            if (!string.IsNullOrWhiteSpace(a.What)) sb.AppendLine($"What        {a.What}");
            if (a.Affected.Length > 0)
            {
                sb.AppendLine("Affected");
                foreach (var item in a.Affected) sb.AppendLine($"  • {item}");
            }
            if (!string.IsNullOrWhiteSpace(a.Consequences)) sb.AppendLine($"Consequences {a.Consequences}");
            sb.AppendLine($"Reversible  {(a.Reversible == true ? "yes" : a.Reversible == false ? "no" : "n/a")}");
            if (!string.IsNullOrWhiteSpace(a.DecidedAt)) sb.AppendLine($"Decided     {a.DecidedAt}");
        }
        if (!string.IsNullOrWhiteSpace(snap.ErrorCode) || !string.IsNullOrWhiteSpace(snap.ErrorMessage))
        {
            sb.AppendLine();
            sb.AppendLine("-- error -----------------------------------------------------");
            if (!string.IsNullOrWhiteSpace(snap.ErrorCode)) sb.AppendLine($"Code        {snap.ErrorCode}");
            if (!string.IsNullOrWhiteSpace(snap.ErrorMessage)) sb.AppendLine(snap.ErrorMessage);
        }
        if (!string.IsNullOrWhiteSpace(snap.OutputPreview))
        {
            sb.AppendLine();
            sb.AppendLine("-- output preview --------------------------------------------");
            sb.AppendLine(snap.OutputPreview);
        }
        _detailBody.Text = sb.ToString();
    }
}
