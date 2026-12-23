using System.Drawing.Drawing2D;

namespace OmniBridge.App.Ui;

/// <summary>Small dark-friendly toggle switch (replaces the system CheckBox in cards).</summary>
internal sealed class ToggleSwitch : Control
{
    private bool _checked;
    private bool _hover;

    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        Size = new Size(42, 22);
        Cursor = Cursors.Hand;
        TabStop = false;
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (Enabled) Checked = !Checked;
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new Rectangle(0, (Height - 20) / 2, Width - 1, 20);
        using var trackPath = RoundedPanel.RoundPath(track, 10);
        var trackColor = !Enabled
            ? Theme.Border
            : Checked
                ? (_hover ? Theme.Accent : Theme.AccentDark)
                : (_hover ? Color.FromArgb(54, 68, 100) : Theme.Border);
        using var fill = new SolidBrush(trackColor);
        e.Graphics.FillPath(fill, trackPath);
        const int d = 14;
        var knobX = Checked ? track.Right - d - 3 : track.X + 3;
        var knobY = track.Y + (track.Height - d) / 2;
        using var knob = new SolidBrush(Enabled ? Color.White : Theme.Muted);
        e.Graphics.FillEllipse(knob, knobX, knobY, d, d);
    }
}

/// <summary>Top-down absolute stacker for scrollable dialogs (deterministic heights, no layout surprises).</summary>
internal sealed class StackLayout
{
    private readonly Panel _host;
    private readonly int _pad;
    private readonly int _rightReserve;
    private int _y;

    public StackLayout(Panel host, int pad = 20, int rightReserve = 24)
    {
        _host = host;
        _pad = pad;
        _rightReserve = rightReserve;
        _y = pad;
    }

    public int ContentWidth => Math.Max(140, _host.ClientSize.Width - _pad * 2 - _rightReserve);

    public void Add(Control c, int gapAfter = 10)
    {
        c.Location = new Point(_pad, _y);
        _host.Controls.Add(c);
        _y += c.Height + gapAfter;
    }

    public Label AddLabel(string text, float size = 9.5f, Color? color = null, FontStyle style = FontStyle.Regular, int gapAfter = 8, bool mono = false, bool wrap = true)
    {
        var l = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = color ?? Theme.Text,
            BackColor = Color.Transparent,
            Font = mono ? Theme.Mono(size) : Theme.Base(size, style),
            Margin = new Padding(0),
        };
        if (wrap) l.MaximumSize = new Size(ContentWidth, 0);
        Add(l, gapAfter);
        return l;
    }

    public void Finish() => _host.AutoScrollMinSize = new Size(0, _y + _pad);
}

/// <summary>Vertical scrolling host: keeps an inner top-anchored panel at the viewport width.</summary>
internal sealed class ScrollHost : Panel
{
    public Panel Inner { get; }

    public ScrollHost()
    {
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = Theme.Bg;
        Inner = new Panel { Location = new Point(0, 0), BackColor = Theme.Bg };
        Controls.Add(Inner);
        Resize += (_, _) => SyncWidth();
    }

    public void SyncWidth()
    {
        var w = Math.Max(200, ClientSize.Width - (VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0) - 1);
        if (Inner.Width != w) Inner.Width = w;
    }

    public void FitHeight()
    {
        var max = 0;
        foreach (Control c in Inner.Controls) max = Math.Max(max, c.Bottom);
        Inner.Height = max + 4;
        SyncWidth();
    }
}
