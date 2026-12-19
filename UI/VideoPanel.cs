using System.Drawing.Drawing2D;
using SteamCall.Sharing;

namespace SteamCall.UI;

/// <summary>
/// Видео в звонке: камера собеседника крупно, своё превью — маленьким окошком в углу.
/// Двойной клик — крупнее/компактнее.
/// </summary>
internal sealed class VideoPanel : Control
{
    private CameraReceiver? _remote;
    private CameraSender? _local;
    private bool _big;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string PeerName { get; set; } = "";

    public event Action? SizeToggled;

    public VideoPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Black;
        Height = 300;
    }

    public bool Big => _big;

    public void Bind(CameraReceiver? remote, CameraSender? local)
    {
        if (_remote != null) _remote.FrameReady -= OnFrame;
        if (_local != null) _local.PreviewUpdated -= OnFrame;
        _remote = remote;
        _local = local;
        if (_remote != null) _remote.FrameReady += OnFrame;
        if (_local != null) _local.PreviewUpdated += OnFrame;
        Invalidate();
    }

    private void OnFrame()
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(Invalidate);
    }

    protected override void OnDoubleClick(EventArgs e)
    {
        base.OnDoubleClick(e);
        _big = !_big;
        SizeToggled?.Invoke();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.Black);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        var area = ClientRectangle;

        bool remoteDrawn = false;
        if (_remote is { Active: true } r)
        {
            lock (r.Lock)
            {
                if (r.Frame is { } f)
                {
                    g.DrawImage(f, Fit(f.Size, area));
                    remoteDrawn = true;
                }
            }
        }

        if (!remoteDrawn)
        {
            var text = _local != null ? $"Ваша камера включена · камера {PeerName} выключена" : $"Камера {PeerName} выключена";
            TextRenderer.DrawText(g, text, Theme.Small, new Rectangle(0, area.Bottom - 28, area.Width, 24), Theme.TextDim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        if (_local != null)
        {
            lock (_local.PreviewLock)
            {
                if (_local.Preview is { } p)
                {
                    // если камера собеседника выключена — своё превью крупно по центру
                    Rectangle dst;
                    if (!remoteDrawn) dst = Fit(p.Size, Rectangle.Inflate(area, -40, -36));
                    else
                    {
                        int w = Math.Max(120, area.Width / 5);
                        int h = w * p.Height / Math.Max(1, p.Width);
                        dst = new Rectangle(area.Right - w - 12, area.Bottom - h - 12, w, h);
                    }
                    g.DrawImage(p, dst);
                    using var pen = new Pen(Theme.Accent, 2);
                    g.DrawRectangle(pen, dst);
                }
            }
        }
    }

    private static Rectangle Fit(Size img, Rectangle area)
    {
        double k = Math.Min((double)area.Width / img.Width, (double)area.Height / img.Height);
        int w = (int)(img.Width * k), h = (int)(img.Height * k);
        return new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
    }
}
