using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using SteamCall.UI;

namespace SteamCall.Sharing;

/// <summary>
/// Курсор зрителя поверх рабочего стола того, кто показывает экран: стрелка с именем и «пинг» по щелчку.
/// Окно прозрачное, не перехватывает мышь и исключено из захвата экрана (WDA_EXCLUDEFROMCAPTURE),
/// поэтому зритель не видит свой курсор дважды.
/// </summary>
internal sealed class PointerOverlay : Form
{
    private static readonly Color Key = Color.FromArgb(255, 0, 255);
    private static readonly Color CursorColor = Color.FromArgb(255, 120, 40);

    private readonly string _name;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30 };
    private Point? _pos;
    private DateTime _lastMove;
    private readonly List<(Point P, DateTime Start)> _pings = new();

    public PointerOverlay(Rectangle screenBounds, string viewerName)
    {
        _name = viewerName;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = screenBounds;
        BackColor = Key;
        TransparencyKey = Key;
        DoubleBuffered = true;
        _timer.Tick += (_, _) => Animate();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_LAYERED | WS_EX_TRANSPARENT (клики сквозь) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST
            cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000 | 0x8;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { SetWindowDisplayAffinity(Handle, 0x11 /* WDA_EXCLUDEFROMCAPTURE */); } catch { }
    }

    /// <summary>Позиция курсора, доли экрана 0…1.</summary>
    public void MovePointer(double nx, double ny)
    {
        _pos = ToPoint(nx, ny);
        _lastMove = DateTime.Now;
        EnsureShown();
    }

    public void HidePointer()
    {
        _pos = null;
        Invalidate();
    }

    public void Ping(double nx, double ny)
    {
        _pings.Add((ToPoint(nx, ny), DateTime.Now));
        EnsureShown();
    }

    private Point ToPoint(double nx, double ny) =>
        new((int)(Math.Clamp(nx, 0, 1) * ClientSize.Width), (int)(Math.Clamp(ny, 0, 1) * ClientSize.Height));

    private void EnsureShown()
    {
        if (!Visible) Show();
        if (!_timer.Enabled) _timer.Start();
        Invalidate();
    }

    private void Animate()
    {
        var now = DateTime.Now;
        _pings.RemoveAll(p => (now - p.Start).TotalMilliseconds > 1200);
        if (_pos != null && now - _lastMove > TimeSpan.FromSeconds(4)) _pos = null; // курсор «уснул»
        if (_pos == null && _pings.Count == 0) _timer.Stop();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Key);
        g.SmoothingMode = SmoothingMode.None; // без сглаживания: иначе по краям будет розовая кайма

        var now = DateTime.Now;
        foreach (var (p, start) in _pings)
        {
            double t = (now - start).TotalMilliseconds / 1200.0;
            for (int ring = 0; ring < 2; ring++)
            {
                double tt = t - ring * 0.25;
                if (tt is < 0 or > 1) continue;
                int r = (int)(12 + tt * 60);
                using var pen = new Pen(CursorColor, Math.Max(2, (int)(5 * (1 - tt))));
                g.DrawEllipse(pen, p.X - r, p.Y - r, r * 2, r * 2);
            }
            using var dot = new SolidBrush(CursorColor);
            g.FillEllipse(dot, p.X - 6, p.Y - 6, 12, 12);
        }

        if (_pos is { } pos)
        {
            // стрелка курсора
            Point[] arrow =
            [
                new(pos.X, pos.Y), new(pos.X, pos.Y + 22), new(pos.X + 6, pos.Y + 17),
                new(pos.X + 10, pos.Y + 26), new(pos.X + 14, pos.Y + 24), new(pos.X + 10, pos.Y + 15), new(pos.X + 17, pos.Y + 15)
            ];
            using (var fill = new SolidBrush(CursorColor)) g.FillPolygon(fill, arrow);
            using (var border = new Pen(Color.White, 2)) g.DrawPolygon(border, arrow);

            // подпись с именем
            var size = TextRenderer.MeasureText(_name, Theme.Small);
            var label = new Rectangle(pos.X + 16, pos.Y + 24, size.Width + 12, size.Height + 4);
            using (var bg = new SolidBrush(CursorColor)) g.FillRectangle(bg, label);
            TextRenderer.DrawText(g, _name, Theme.Small, label, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
