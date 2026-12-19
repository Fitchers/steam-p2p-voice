using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace SteamCall.UI;

/// <summary>Тёмный ползунок громкости 0–200%. Колёсико мыши — шаг 5%, двойной клик — 100%.</summary>
internal sealed class VolumeSlider : Control
{
    private int _value = 100;
    private bool _drag;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Maximum { get; set; } = 200;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, 0, Maximum);
            if (value == _value) return;
            _value = value;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? ValueChanged;

    public VolumeSlider()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Height = 22;
        Cursor = Cursors.Hand;
        BackColor = Color.Transparent;
    }

    private Rectangle Track => new(8, Height / 2 - 2, Width - 16, 4);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var t = Track;
        using (var bg = new SolidBrush(Theme.Grey)) g.FillRectangle(bg, t);

        int x = t.X + (int)(t.Width * (double)_value / Maximum);
        var color = _value > 100 ? Theme.Away : Theme.Accent;
        using (var fg = new SolidBrush(color)) g.FillRectangle(fg, t.X, t.Y, x - t.X, t.Height);

        // отметка 100%
        int mark = t.X + (int)(t.Width * 100.0 / Maximum);
        using (var mp = new Pen(Theme.TextDim)) g.DrawLine(mp, mark, t.Y - 4, mark, t.Bottom + 4);

        using var knob = new SolidBrush(Color.White);
        g.FillEllipse(knob, x - 7, Height / 2 - 7, 14, 14);
    }

    private void SetFromX(int x)
    {
        var t = Track;
        var v = (int)Math.Round((x - t.X) * (double)Maximum / Math.Max(1, t.Width));
        if (Math.Abs(v - 100) <= 4) v = 100; // «прилипание» к 100%
        Value = v;
    }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _drag = true; SetFromX(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (_drag) SetFromX(e.X); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _drag = false; }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Value += Math.Sign(e.Delta) * 5; }
    protected override void OnDoubleClick(EventArgs e) { base.OnDoubleClick(e); Value = 100; }
}

/// <summary>Строка «подпись — ползунок — проценты».</summary>
internal sealed class VolumeRow : Panel
{
    public VolumeSlider Slider { get; } = new() { Dock = DockStyle.Fill };
    private readonly Label _caption = new() { Dock = DockStyle.Left, Width = 150, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.TextMain };
    private readonly Label _pct = new() { Dock = DockStyle.Right, Width = 48, TextAlign = ContentAlignment.MiddleRight, ForeColor = Theme.TextDim };

    public VolumeRow(string caption, int captionWidth = 150)
    {
        Height = 30;
        _caption.Text = caption;
        _caption.Width = captionWidth;
        Controls.Add(Slider);
        Controls.Add(_caption);
        Controls.Add(_pct);
        Slider.ValueChanged += (_, _) => _pct.Text = $"{Slider.Value}%";
        _pct.Text = $"{Slider.Value}%";
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Caption { get => _caption.Text; set => _caption.Text = value; }
}
