using System.Drawing.Drawing2D;
using SteamCall.UI;

namespace SteamCall.Sharing;

/// <summary>
/// Окно просмотра экрана собеседника.
/// Внизу: громкость трансляции, «мой курсор у него», «🎮 Управлять» (с его разрешения).
/// В режиме управления мышь и клавиатура этого окна уходят на его компьютер.
/// F11 — полный экран (двойной клик — тоже, если не управляете), Esc — выход из полного экрана.
/// </summary>
internal sealed class ScreenViewerForm : Form
{
    private readonly ScreenReceiver _receiver;
    private readonly StreamAudioReceiver _audio;
    private readonly Canvas _canvas = new();
    private readonly Panel _bar = new();
    private readonly VolumeRow _volume = new("🔊  Звук трансляции", 160);
    private readonly Label _audioState = new();
    private readonly Button _pointerBtn = new();
    private readonly Button _controlBtn = new();
    private FormWindowState _prevState;
    private FormBorderStyle _prevBorder;
    private bool _fullscreen;
    private Rectangle _imageRect;
    private bool _pointerOn = true;
    private DateTime _lastPointerSent;
    private DateTime _lastMoveSent;
    private CallManager.ViewerControlState _control;
    private readonly HashSet<ushort> _vkDown = new();

    public event Action<int>? VolumeChanged;

    /// <summary>Курсор зрителя: доли картинки 0…1 (движение, уход мыши, щелчок-«пинг»).</summary>
    public event Action<double, double>? PointerMoved;
    public event Action? PointerLeft;
    public event Action<double, double>? PointerClicked;

    /// <summary>Управление: кнопка, мышь (kind, x, y, data), клавиша (vk, up), символ, «вставить мой буфер».</summary>
    public event Action? ControlButtonClicked;
    public event Action<int, double, double, short>? InputMouse;
    public event Action<ushort, bool>? InputKey;
    public event Action<char>? InputChar;
    public event Action? PasteRequested;

    private bool Controlling => _control == CallManager.ViewerControlState.Active;

    public ScreenViewerForm(ScreenReceiver receiver, StreamAudioReceiver audio, string peerName, int volume)
    {
        _receiver = receiver;
        _audio = audio;
        Text = $"Экран: {peerName}";
        BackColor = Color.Black;
        ForeColor = Theme.TextMain;
        Font = Theme.Base;
        ClientSize = new Size(1280, 800);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        try { Icon = AppIcon.Get(32); } catch { }

        _canvas.Dock = DockStyle.Fill;
        _canvas.Paint += PaintCanvas;
        _canvas.DoubleClick += (_, _) => { if (!Controlling) ToggleFullscreen(); };
        _canvas.MouseMove += (_, e) => OnCanvasMouse(0, e);
        _canvas.MouseDown += (_, e) => OnCanvasMouse(1, e);
        _canvas.MouseUp += (_, e) => OnCanvasMouse(2, e);
        _canvas.MouseWheel += (_, e) => OnCanvasMouse(3, e);
        _canvas.MouseLeave += (_, _) => { if (_pointerOn && !Controlling) PointerLeft?.Invoke(); };
        _canvas.MouseClick += (_, e) =>
        {
            if (!Controlling && e.Button == MouseButtons.Left) SendPointer(e.Location, click: true);
        };

        _bar.Dock = DockStyle.Bottom;
        _bar.Height = 40;
        _bar.BackColor = Theme.BgDark;
        _bar.Padding = new Padding(14, 5, 14, 5);
        _volume.Dock = DockStyle.Left;
        _volume.Width = 400;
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

        Theme.StyleButton(_pointerBtn, Theme.Grey);
        _pointerBtn.Dock = DockStyle.Right;
        _pointerBtn.Width = 190;
        _pointerBtn.Font = Theme.Small;
        _pointerBtn.Click += (_, _) => { _pointerOn = !_pointerOn; UpdateButtons(); if (!_pointerOn) PointerLeft?.Invoke(); };

        Theme.StyleButton(_controlBtn, Theme.Accent);
        _controlBtn.Dock = DockStyle.Right;
        _controlBtn.Width = 200;
        _controlBtn.Font = Theme.Small;
        _controlBtn.Click += (_, _) => ControlButtonClicked?.Invoke();

        var gap = new Panel { Dock = DockStyle.Right, Width = 8, BackColor = Theme.BgDark };
        _bar.Controls.Add(_audioState);
        _bar.Controls.Add(_pointerBtn);
        _bar.Controls.Add(gap);
        _bar.Controls.Add(_controlBtn);
        _bar.Controls.Add(_volume);
        UpdateButtons();

        Controls.Add(_canvas);
        Controls.Add(_bar);

        _receiver.FrameReady += OnFrame;
        KeyDown += OnFormKeyDown;
        KeyUp += OnFormKeyUp;
        KeyPress += OnFormKeyPress;
        Deactivate += (_, _) => ReleaseKeys();

        var t = new System.Windows.Forms.Timer { Interval = 500 };
        t.Tick += (_, _) => _audioState.Text = _audio.HasSound ? "звук идёт" : "без звука";
        t.Start();
        FormClosed += (_, _) => t.Dispose();
    }

    /// <summary>Состояние управления (от CallManager).</summary>
    public void SetControlState(CallManager.ViewerControlState s)
    {
        if (_control == s) return;
        if (Controlling && s != CallManager.ViewerControlState.Active) ReleaseKeys();
        _control = s;
        if (Controlling)
        {
            PointerLeft?.Invoke(); // в режиме управления «чужой» курсор не нужен — двигается настоящий
            _canvas.Focus();
            Activate();
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        _pointerBtn.Text = _pointerOn ? "🖱  Мой курсор у него: вкл" : "🖱  Мой курсор у него: выкл";
        Theme.Recolor(_pointerBtn, _pointerOn ? Theme.Green : Theme.Grey);
        _pointerBtn.Enabled = !Controlling;

        (_controlBtn.Text, var color) = _control switch
        {
            CallManager.ViewerControlState.Requested => ("⏳  Ждём разрешения…", Theme.Grey),
            CallManager.ViewerControlState.Active => ("🛑  Перестать управлять", Theme.Red),
            _ => ("🎮  Управлять", Theme.Accent)
        };
        Theme.Recolor(_controlBtn, color);
        _controlBtn.ForeColor = _control == CallManager.ViewerControlState.None ? Theme.BgDark : Color.White;
        Text = Controlling ? "🎮 Вы управляете — F11 полный экран" : Text.Split("  ·")[0];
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

            g.InterpolationMode = k < 1 ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(canvas, dst);
        }

        if (Controlling)
        {
            using var pen = new Pen(Theme.Red, 3);
            g.DrawRectangle(pen, 1, 1, _canvas.Width - 3, _canvas.Height - 3);
        }
    }

    // ===================== Мышь =====================

    private (double X, double Y)? ToImage(Point p, bool clamp)
    {
        if (_imageRect.Width <= 0 || _imageRect.Height <= 0) return null;
        if (!clamp && !_imageRect.Contains(p)) return null;
        double nx = Math.Clamp((p.X - _imageRect.X) / (double)_imageRect.Width, 0, 1);
        double ny = Math.Clamp((p.Y - _imageRect.Y) / (double)_imageRect.Height, 0, 1);
        return (nx, ny);
    }

    /// <summary>kind: 0 move, 1 down, 2 up, 3 wheel.</summary>
    private void OnCanvasMouse(int kind, MouseEventArgs e)
    {
        if (!Controlling)
        {
            if (kind == 0) SendPointer(e.Location, click: false);
            return;
        }

        if (kind == 1) _canvas.Focus();
        var pos = ToImage(e.Location, clamp: kind != 1); // нажатие вне картинки не отправляем
        if (pos is not { } p) return;

        switch (kind)
        {
            case 0:
                if (DateTime.Now - _lastMoveSent < TimeSpan.FromMilliseconds(15)) return;
                _lastMoveSent = DateTime.Now;
                InputMouse?.Invoke(0, p.X, p.Y, 0);
                break;
            case 1:
            case 2:
                short btn = e.Button switch
                {
                    MouseButtons.Right => 1, MouseButtons.Middle => 2,
                    MouseButtons.XButton1 => 3, MouseButtons.XButton2 => 4, _ => 0
                };
                InputMouse?.Invoke(kind, p.X, p.Y, btn);
                break;
            case 3:
                bool horizontal = (ModifierKeys & Keys.Shift) != 0 && false; // горизонтальная прокрутка — отдельным колесом
                InputMouse?.Invoke(horizontal ? 4 : 3, p.X, p.Y, (short)Math.Clamp(e.Delta, short.MinValue, short.MaxValue));
                break;
        }
    }

    /// <summary>Позиция мыши над картинкой → доли 0…1 → собеседнику (не чаще 30 раз в секунду).</summary>
    private void SendPointer(Point p, bool click)
    {
        if (!_pointerOn) return;
        var pos = ToImage(p, clamp: false);
        if (pos is not { } n) { if (!click) PointerLeft?.Invoke(); return; }
        if (click) { PointerClicked?.Invoke(n.X, n.Y); return; }
        if (DateTime.Now - _lastPointerSent < TimeSpan.FromMilliseconds(33)) return;
        _lastPointerSent = DateTime.Now;
        PointerMoved?.Invoke(n.X, n.Y);
    }

    // ===================== Клавиатура =====================

    private void OnFormKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11) { ToggleFullscreen(); e.Handled = true; return; }

        if (!Controlling)
        {
            if (e.KeyCode == Keys.Escape && _fullscreen) ToggleFullscreen();
            return;
        }

        e.Handled = true; // ничего не делаем в своём окне — всё уходит собеседнику
        var key = e.KeyCode;
        ushort vk = (ushort)key;

        if (key is Keys.ShiftKey or Keys.ControlKey or Keys.Menu)
        {
            if (_vkDown.Add(vk)) InputKey?.Invoke(vk, false);
            return;
        }

        bool shortcut = e.Control || e.Alt;
        if (shortcut || !IsCharKey(key))
        {
            if (e.Control && key == Keys.V) PasteRequested?.Invoke(); // сначала отдаём ему свой буфер
            _vkDown.Add(vk);
            InputKey?.Invoke(vk, false);
            e.SuppressKeyPress = true;
        }
        // обычные символы уходят через KeyPress — так печать не зависит от его раскладки
    }

    private void OnFormKeyUp(object? sender, KeyEventArgs e)
    {
        if (!Controlling) return;
        e.Handled = true;
        ushort vk = (ushort)e.KeyCode;
        if (_vkDown.Remove(vk)) InputKey?.Invoke(vk, true);
    }

    private void OnFormKeyPress(object? sender, KeyPressEventArgs e)
    {
        if (!Controlling) return;
        e.Handled = true;
        if (e.KeyChar >= ' ') InputChar?.Invoke(e.KeyChar);
    }

    private static bool IsCharKey(Keys k) =>
        k is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or >= Keys.NumPad0 and <= Keys.NumPad9 or
            Keys.Space or Keys.Multiply or Keys.Add or Keys.Subtract or Keys.Decimal or Keys.Divide or
            Keys.OemSemicolon or Keys.Oemplus or Keys.Oemcomma or Keys.OemMinus or Keys.OemPeriod or
            Keys.OemQuestion or Keys.Oemtilde or Keys.OemOpenBrackets or Keys.OemPipe or
            Keys.OemCloseBrackets or Keys.OemQuotes or Keys.Oem8 or Keys.OemBackslash;

    /// <summary>Отпустить у него всё, что зажато у нас (окно потеряло фокус / управление закончилось).</summary>
    private void ReleaseKeys()
    {
        foreach (var vk in _vkDown.ToList()) InputKey?.Invoke(vk, true);
        _vkDown.Clear();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Tab, стрелки, Alt-сочетания не должны управлять нашим окном, пока управляем его компьютером
        if (Controlling && (msg.Msg == 0x100 || msg.Msg == 0x104)) return false;
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ===================== Окно =====================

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
        if (Controlling) _canvas.Focus();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        ReleaseKeys();
        _receiver.FrameReady -= OnFrame;
        base.OnFormClosed(e);
    }

    /// <summary>Поверхность картинки: принимает все клавиши (Tab, стрелки) в фокусе.</summary>
    private sealed class Canvas : Panel
    {
        public Canvas()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.Black;
            TabStop = true;
        }

        protected override bool IsInputKey(Keys keyData) => true;
    }
}
