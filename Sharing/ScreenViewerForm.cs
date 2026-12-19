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
    private Rectangle _imageRect;
    private bool _pointerOn = true;
    private DateTime _lastPointerSent;
    private readonly Button _pointerBtn = new();

    public event Action<int>? VolumeChanged;

    /// <summary>Курсор зрителя: доли картинки 0…1 (движение, уход мыши, щелчок-«пинг»).</summary>
    public event Action<double, double>? PointerMoved;
    public event Action? PointerLeft;
    public event Action<double, double>? PointerClicked;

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
        _canvas.MouseMove += (_, e) => SendPointer(e.Location, click: false);
        _canvas.MouseLeave += (_, _) => { if (_pointerOn) PointerLeft?.Invoke(); };
        _canvas.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) SendPointer(e.Location, click: true); };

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
        Theme.StyleButton(_pointerBtn, Theme.Grey);
        _pointerBtn.Dock = DockStyle.Right;
        _pointerBtn.Width = 190;
        _pointerBtn.Font = Theme.Small;
        _pointerBtn.Click += (_, _) => { _pointerOn = !_pointerOn; UpdatePointerBtn(); if (!_pointerOn) PointerLeft?.Invoke(); };
        UpdatePointerBtn();
        _bar.Controls.Add(_pointerBtn);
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
            _imageRect = dst;

            g.InterpolationMode = k < 1 ? InterpolationMode.HighQualityBilinear : InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(canvas, dst);
        }
    }

    private void UpdatePointerBtn()
    {
        _pointerBtn.Text = _pointerOn ? "🖱  Мой курсор у него: вкл" : "🖱  Мой курсор у него: выкл";
        Theme.Recolor(_pointerBtn, _pointerOn ? Theme.Green : Theme.Grey);
    }

    /// <summary>Позиция мыши над картинкой → доли 0…1 → собеседнику (не чаще 30 раз в секунду).</summary>
    private void SendPointer(Point p, bool click)
    {
        if (!_pointerOn || _imageRect.Width <= 0 || _imageRect.Height <= 0) return;
        if (!_imageRect.Contains(p)) { if (!click) PointerLeft?.Invoke(); return; }
        double nx = (p.X - _imageRect.X) / (double)_imageRect.Width;
        double ny = (p.Y - _imageRect.Y) / (double)_imageRect.Height;
        if (click) { PointerClicked?.Invoke(nx, ny); return; }
        if (DateTime.Now - _lastPointerSent < TimeSpan.FromMilliseconds(33)) return;
        _lastPointerSent = DateTime.Now;
        PointerMoved?.Invoke(nx, ny);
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
