using System.Drawing.Drawing2D;

namespace OmniBridge.App.Ui;

/// <summary>Dark palette and small control factory helpers shared by every window.</summary>
internal static class Theme
{
    public static readonly Color Bg = Color.FromArgb(10, 14, 24);
    public static readonly Color Sidebar = Color.FromArgb(13, 18, 32);
    public static readonly Color Card = Color.FromArgb(20, 27, 45);
    public static readonly Color CardHover = Color.FromArgb(28, 38, 62);
    public static readonly Color Border = Color.FromArgb(38, 50, 78);
    public static readonly Color Text = Color.FromArgb(226, 232, 240);
    public static readonly Color Muted = Color.FromArgb(139, 152, 178);
    public static readonly Color Accent = Color.FromArgb(59, 130, 246);
    public static readonly Color AccentDark = Color.FromArgb(37, 99, 235);
    public static readonly Color Green = Color.FromArgb(52, 211, 153);
    public static readonly Color Yellow = Color.FromArgb(250, 204, 21);
    public static readonly Color Red = Color.FromArgb(248, 113, 113);
    public static readonly Color Purple = Color.FromArgb(167, 139, 250);
    public static readonly Color Cyan = Color.FromArgb(34, 211, 238);
    public static readonly Color InputBg = Color.FromArgb(13, 19, 33);

    public static Font Base(float size = 9.5f, FontStyle style = FontStyle.Regular) =>
        new("Segoe UI", size, style, GraphicsUnit.Point);

    public static Font Mono(float size = 9.5f, FontStyle style = FontStyle.Regular) =>
        new("Consolas", size, style, GraphicsUnit.Point);

    public static Color WithAlpha(Color c, int alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
}

/// <summary>Rounded dark card with a subtle border.</summary>
internal class RoundedPanel : Panel
{
    public int CornerRadius { get; set; } = 12;
    public Color BorderColor { get; set; } = Theme.Border;
    public Color FillColor { get; set; } = Theme.Card;

    public RoundedPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        BackColor = Theme.Card;
        ForeColor = Theme.Text;
    }

    public static GraphicsPath RoundPath(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0 || rect.Width <= 0 || rect.Height <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }
        var d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = RoundPath(rect, CornerRadius);
        using var fill = new SolidBrush(FillColor);
        e.Graphics.FillPath(fill, path);
        using var pen = new Pen(BorderColor, 1f);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>Small rounded status pill with a coloured dot and text.</summary>
internal sealed class Pill : Control
{
    private Color _pillColor = Theme.Muted;

    public Color PillColor
    {
        get => _pillColor;
        set { _pillColor = value; Invalidate(); }
    }

    public Pill()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Theme.Sidebar;
        ForeColor = Theme.Text;
        Font = Theme.Base(9f, FontStyle.Bold);
        Size = new Size(128, 28);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = RoundedPanel.RoundPath(rect, Height / 2);
        using var fill = new SolidBrush(Color.FromArgb(38, _pillColor));
        e.Graphics.FillPath(fill, path);
        using var pen = new Pen(Color.FromArgb(110, _pillColor), 1f);
        e.Graphics.DrawPath(pen, path);
        var d = 8;
        var dotX = 12;
        var dotY = (Height - d) / 2;
        using var dotBrush = new SolidBrush(_pillColor);
        e.Graphics.FillEllipse(dotBrush, dotX, dotY, d, d);
        using var textBrush = new SolidBrush(_pillColor);
        using var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        var textRect = new Rectangle(dotX + d + 6, 0, Width - dotX - d - 14, Height);
        e.Graphics.DrawString(Text, Font, textBrush, textRect, sf);
    }
}

/// <summary>Control factory helpers.</summary>
internal static class Widgets
{
    public static Label Label(string text, float size = 9.5f, Color? color = null, FontStyle style = FontStyle.Regular)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = color ?? Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Base(size, style),
            Margin = new Padding(0),
        };
    }

    public static Label Mono(string text, float size = 9.5f, Color? color = null)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = color ?? Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Mono(size),
            Margin = new Padding(0),
        };
    }

    public static Label Wrap(string text, float size = 9.5f, Color? color = null, FontStyle style = FontStyle.Regular)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(100, 0),
            ForeColor = color ?? Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Base(size, style),
            Margin = new Padding(0),
        };
    }

    public static Button Button(string text, Color back, Color fore, int width = 120, int height = 34, Color? hover = null, Color? border = null)
    {
        var b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = back,
            ForeColor = fore,
            Font = Theme.Base(9.5f, FontStyle.Bold),
            Size = new Size(width, height),
            Cursor = Cursors.Hand,
            TabStop = false,
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = border.HasValue ? 1 : 0;
        if (border.HasValue) b.FlatAppearance.BorderColor = border.Value;
        b.FlatAppearance.MouseOverBackColor = hover ?? ControlPaint.Light(back, 0.12f);
        b.FlatAppearance.MouseDownBackColor = hover ?? ControlPaint.Dark(back, 0.05f);
        return b;
    }

    public static Button Primary(string text, int width = 130) =>
        Button(text, Theme.Accent, Color.White, width, 36, Theme.AccentDark);

    public static Button Secondary(string text, int width = 130) =>
        Button(text, Theme.CardHover, Theme.Text, width, 36, Color.FromArgb(38, 52, 84), Theme.Border);

    public static Button Danger(string text, int width = 130) =>
        Button(text, Color.FromArgb(69, 26, 32), Color.FromArgb(254, 202, 202), width, 36, Color.FromArgb(94, 34, 42), Color.FromArgb(127, 45, 55));

    public static Button LinkButton(string text)
    {
        var b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Card,
            ForeColor = Theme.Accent,
            Font = Theme.Base(9f, FontStyle.Bold),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Cursor = Cursors.Hand,
            TabStop = false,
            Padding = new Padding(6, 2, 6, 2),
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
        return b;
    }

    public static TextBox TextInput(string? text = null, bool mono = false, bool readOnly = false)
    {
        return new TextBox
        {
            Text = text ?? "",
            BackColor = Theme.InputBg,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = mono ? Theme.Mono(9.5f) : Theme.Base(10f),
            ReadOnly = readOnly,
            Height = 30,
        };
    }

    public static CheckBox Check(string text, bool value, Color? fore = null)
    {
        return new CheckBox
        {
            Text = text,
            Checked = value,
            AutoSize = true,
            ForeColor = fore ?? Theme.Text,
            BackColor = Color.Transparent,
            Font = Theme.Base(9.5f),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
        };
    }

    public static RoundedPanel Card(int padding = 18)
    {
        var p = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(padding), Margin = new Padding(0) };
        return p;
    }

    public static void StyleListView(ListView lv)
    {
        lv.BackColor = Theme.Card;
        lv.ForeColor = Theme.Text;
        lv.BorderStyle = BorderStyle.None;
        lv.Font = Theme.Base(9.5f);
        lv.FullRowSelect = true;
        lv.HideSelection = false;
        lv.MultiSelect = false;
        lv.OwnerDraw = true;
        lv.View = View.Details;
        lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        lv.DrawColumnHeader += (_, e) =>
        {
            using var bg = new SolidBrush(Theme.Card);
            e.Graphics.FillRectangle(bg, e.Bounds);
            using var line = new Pen(Theme.Border);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            using var fg = new SolidBrush(Theme.Muted);
            using var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            e.Graphics.DrawString(e.Header?.Text ?? "", Theme.Base(8.5f, FontStyle.Bold), fg, new RectangleF(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height), sf);
        };
        lv.DrawItem += (_, e) => { e.DrawDefault = false; };
        lv.DrawSubItem += (_, e) =>
        {
            var selected = e.Item?.Selected == true;
            using var bg = new SolidBrush(selected ? Theme.CardHover : Theme.Card);
            e.Graphics.FillRectangle(bg, e.Bounds);
            using var fg = new SolidBrush(e.Item?.ForeColor ?? Theme.Text);
            using var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            e.Graphics.DrawString(e.SubItem?.Text ?? "", e.Item?.Font ?? lv.Font, fg, new RectangleF(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height), sf);
        };
    }

    public static string TimeAgo(string? iso)
    {
        var dt = OmniBridge.Core.Protocol.Json.ParseIso(iso);
        if (dt == DateTime.MinValue) return "—";
        var delta = DateTime.UtcNow - dt;
        if (delta.TotalSeconds < 0) return "just now";
        if (delta.TotalSeconds < 60) return $"{(int)delta.TotalSeconds}s ago";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes}m ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours}h ago";
        return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    public static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
