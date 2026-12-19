using System.Drawing.Drawing2D;
using SteamCall.UI;

namespace SteamCall.Sharing;

/// <summary>
/// Окно просмотра экрана собеседника. Внизу — громкость звука трансляции.
/// Двойной клик или F11 — полный экран, Esc — выход из него.
/// </summary>
internal sealed class ScreenViewerForm : Form
{
    private readonly ScreenReceiver _receiver;
    private readonly StreamAudioReceiver _audio;
    private readonly Canvas _canvas = new();
    private readonly Panel _bar = new();
    private readonly VolumeRow _volume = new("🔊  Звук трансляции", 160);
    private readonly Label _audioState = new();
    private FormWindowState _prevState;
    private FormBorderStyle _prevBorder;
    private bool _fullscreen;

    public event Action<int>? VolumeChanged;

    public ScreenViewerForm(ScreenReceiver receiver, StreamAudioReceiver audio, string peerName, int volume)
    {
        _receiver = receiver;
        _audio = audio;
        Text = $"Экран: {peerName}  —  двойной клик: полный экран";
        BackColor = Color.Black;
        ForeColor = Theme.TextMain;
        Font = Theme.Base;
        ClientSize = new Size(1280, 800);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        try { Icon = AppIcon.Get(32); } catch { }

        _canvas.Dock = DockStyle.Fill;
        _canvas.Paint += PaintCanvas;
        _canvas.DoubleClick += (_, _) => ToggleFullscreen();

        _bar.Dock = DockStyle.Bottom;
        _bar.Height = 40;
        _bar.BackColor = Theme.BgDark;
        _bar.Padding = new Padding(14, 5, 14, 5);
        _volume.Dock = DockStyle.Left;
        _volume.Width = 420;
        _volume.BackColor = Theme.BgDark;
        _volume.Slider.Value = volume;
        _volume.Slider.ValueChanged += (_, _) =>
        {
            _audio.Volume = _volume.Slider.Value / 100f;
            VolumeChanged?.Invoke(_volume.Slider.Value);
        };
        _audioState.Dock = DockStyle.Fill;
        _audioState.TextAlign = ContentAlignment.MiddleRight;
        _audioState.ForeColor = Theme.TextDim;
        _audioState.Font = Theme.Small;
        _bar.Controls.Add(_audioState);
        _bar.Controls.Add(_volume);

        Controls.Add(_canvas);
        Controls.Add(_bar);

        _receiver.FrameReady += OnFrame;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F11) ToggleFullscreen();
            else if (e.KeyCode == Keys.Escape && _fullscreen) ToggleFullscreen();
        };

        var t = new System.Windows.Forms.Timer { Interval = 500 };
        t.Tick += (_, _) => _audioState.Text = _audio.HasSound ? "звук идёт" : "без звука";
        t.Start();
        FormClosed += (_, _) => t.Dispose();
    }

    private void OnFrame()
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(_canvas.Invalidate);
    }

    private void PaintCanvas(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.Black);
        lock (_receiver.Decoder.Lock)
        {
            var canvas = _receiver.Decoder.Canvas;
            var area = _canvas.ClientRectangle;
            if (canvas == null || !_receiver.Active)
            {
                TextRenderer.DrawText(g, "Демонстрация экрана не идёт", Font, area, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            double k = Math.Min((double)area.Width / canvas.Width, (double)area.Height / canvas.Height);
            int w = (int)(canvas.Width * k), h = (int)(canvas.Height * k);
            var dst = new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);

            g.InterpolationMode = k < 1 ? InterpolationMode.HighQualityBilinear : InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(canvas, dst);
        }
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _prevState = WindowState;
            _prevBorder = FormBorderStyle;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            Bounds = System.Windows.Forms.Screen.FromControl(this).Bounds;
            _bar.Visible = false;
            _fullscreen = true;
        }
        else
        {
            FormBorderStyle = _prevBorder;
            WindowState = _prevState;
            _bar.Visible = true;
            _fullscreen = false;
            if (WindowState == FormWindowState.Normal) CenterToScreen();
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _receiver.FrameReady -= OnFrame;
        base.OnFormClosed(e);
    }

    private sealed class Canvas : Panel
    {
        public Canvas()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Black;
        }
    }
}
