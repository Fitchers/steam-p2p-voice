using System.Runtime.InteropServices;
using SteamCall.UI;

namespace SteamCall.Sharing;

/// <summary>
/// Ввод от собеседника на этом компьютере (только после разрешения): мышь, клавиши, символы.
/// Запоминает нажатое, чтобы при отключении всё «отпустить» и ничего не залипло.
/// </summary>
internal sealed class InputInjector
{
    private readonly Rectangle _bounds;
    private readonly HashSet<ushort> _keysDown = new();
    private readonly HashSet<int> _buttonsDown = new();

    public InputInjector(Rectangle screenBounds) => _bounds = screenBounds;

    /// <summary>kind: 0 move, 1 down, 2 up, 3 wheel, 4 hwheel; x,y — доли экрана 0…65535.</summary>
    public void Mouse(int kind, ushort x, ushort y, short data)
    {
        int px = _bounds.X + (int)Math.Round(x / 65535.0 * (_bounds.Width - 1));
        int py = _bounds.Y + (int)Math.Round(y / 65535.0 * (_bounds.Height - 1));
        SetCursorPos(px, py);

        switch (kind)
        {
            case 1:
            case 2:
            {
                bool down = kind == 1;
                uint flags = data switch
                {
                    1 => down ? 0x0008u : 0x0010u,   // RIGHTDOWN / RIGHTUP
                    2 => down ? 0x0020u : 0x0040u,   // MIDDLEDOWN / MIDDLEUP
                    3 or 4 => down ? 0x0080u : 0x0100u, // XDOWN / XUP
                    _ => down ? 0x0002u : 0x0004u    // LEFTDOWN / LEFTUP
                };
                uint xbtn = data == 3 ? 1u : data == 4 ? 2u : 0u;
                SendMouse(flags, xbtn);
                if (down) _buttonsDown.Add(data); else _buttonsDown.Remove(data);
                break;
            }
            case 3: SendMouse(0x0800, unchecked((uint)data)); break; // WHEEL
            case 4: SendMouse(0x1000, unchecked((uint)data)); break; // HWHEEL
        }
    }

    public void Key(ushort vk, bool up)
    {
        if (vk == 0 || vk > 0xFE) return;
        uint flags = up ? 0x0002u : 0u; // KEYEVENTF_KEYUP
        if (IsExtended(vk)) flags |= 0x0001; // KEYEVENTF_EXTENDEDKEY
        SendKey(vk, 0, flags);
        if (up) _keysDown.Remove(vk); else _keysDown.Add(vk);
    }

    /// <summary>Напечатать символ как есть (не зависит от раскладки у показывающего).</summary>
    public void Char(char c)
    {
        SendKey(0, c, 0x0004);          // KEYEVENTF_UNICODE
        SendKey(0, c, 0x0004 | 0x0002); // + KEYUP
    }

    /// <summary>Отпустить всё, что осталось нажатым.</summary>
    public void ReleaseAll()
    {
        foreach (var vk in _keysDown.ToList()) Key(vk, up: true);
        foreach (var b in _buttonsDown.ToList())
        {
            uint flags = b switch { 1 => 0x0010u, 2 => 0x0040u, 3 or 4 => 0x0100u, _ => 0x0004u };
            SendMouse(flags, b == 3 ? 1u : b == 4 ? 2u : 0u);
        }
        _buttonsDown.Clear();
    }

    internal static int InputSize => Marshal.SizeOf<INPUT>();

    private static bool IsExtended(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or // PageUp/Down, End, Home, стрелки
        0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0x2C or 0xA3 or 0xA5; // Ins, Del, Win, Apps, /, NumLock, PrtSc, RCtrl, RAlt

    // ---------- SendInput ----------

    private static void SendMouse(uint flags, uint data)
    {
        var input = new INPUT { type = 0, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort vk, ushort scan, uint flags)
    {
        var input = new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}

/// <summary>
/// Плашка вверху экрана у показывающего, пока им управляют: «X управляет вашим компьютером · Забрать управление».
/// Следит за буфером обмена (только пока управление разрешено), чтобы скопированное у вас оказалось у зрителя.
/// В захват экрана не попадает.
/// </summary>
internal sealed class ControlBar : Form
{
    private readonly Button _revoke = new();
    private readonly Label _text = new();

    public event Action? RevokeClicked;
    public event Action<string>? ClipboardChanged;

    public ControlBar(Rectangle screen, string controllerName)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(170, 40, 40);
        ForeColor = Color.White;
        Font = Theme.Name;
        Size = new Size(560, 44);
        Location = new Point(screen.X + (screen.Width - Width) / 2, screen.Y + 6);
        Padding = new Padding(14, 6, 6, 6);

        _text.Dock = DockStyle.Fill;
        _text.TextAlign = ContentAlignment.MiddleLeft;
        _text.Text = $"🎮  {controllerName} управляет вашим компьютером";
        _text.AutoEllipsis = true;
        Theme.StyleButton(_revoke, Color.FromArgb(240, 240, 240));
        _revoke.ForeColor = Color.FromArgb(150, 30, 30);
        _revoke.Dock = DockStyle.Right;
        _revoke.Width = 190;
        _revoke.Text = "Забрать управление";
        _revoke.Click += (_, _) => RevokeClicked?.Invoke();
        Controls.Add(_text);
        Controls.Add(_revoke);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80 | 0x08000000 | 0x8; // TOOLWINDOW | NOACTIVATE | TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { SetWindowDisplayAffinity(Handle, 0x11); } catch { } // не показывать в трансляции
        AddClipboardFormatListener(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        RemoveClipboardFormatListener(Handle);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_CLIPBOARDUPDATE = 0x031D;
        if (m.Msg == WM_CLIPBOARDUPDATE)
        {
            try
            {
                if (Clipboard.ContainsText()) ClipboardChanged?.Invoke(Clipboard.GetText());
            }
            catch { /* буфер занят другой программой */ }
        }
        base.WndProc(ref m);
    }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}

/// <summary>Окно «X просит управлять вашим компьютером». Само отклоняется через 30 секунд.</summary>
internal sealed class ConsentForm : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private int _left = 30;
    private readonly Button _deny = new();

    public bool Allowed { get; private set; }

    public ConsentForm(string name)
    {
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "SteamTalk — управление";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ClientSize = new Size(470, 190);
        BackColor = Theme.BgDark;
        ForeColor = Theme.TextMain;
        Font = Theme.Base;
        try { Icon = AppIcon.Get(32); } catch { }

        var title = new Label { Text = $"🎮  {name} просит управлять вашим компьютером", Font = Theme.Name, AutoSize = false, Bounds = new Rectangle(20, 16, 430, 26) };
        var body = new Label
        {
            Text = "Он(а) сможет двигать мышью, нажимать, печатать, а скопированный текст будет общим.\n" +
                   "Работает, пока вы показываете экран. Забрать управление — красная плашка сверху экрана.",
            ForeColor = Theme.TextDim, Font = Theme.Small, AutoSize = false, Bounds = new Rectangle(20, 48, 430, 60)
        };
        var allow = new Button { Text = "Разрешить", Bounds = new Rectangle(176, 130, 130, 38) };
        Theme.StyleButton(allow, Theme.Green);
        allow.Click += (_, _) => { Allowed = true; Close(); };
        _deny.Bounds = new Rectangle(316, 130, 134, 38);
        Theme.StyleButton(_deny, Theme.Grey);
        _deny.Click += (_, _) => Close();
        Controls.AddRange([title, body, allow, _deny]);
        UpdateDeny();

        _timer.Tick += (_, _) => { if (--_left <= 0) Close(); else UpdateDeny(); };
        _timer.Start();
        FormClosed += (_, _) => _timer.Dispose();
    }

    private void UpdateDeny() => _deny.Text = $"Отклонить ({_left})";
}

/// <summary>Для самопроверки: размер структуры INPUT должен совпадать с ожидаемым Windows (40 байт на x64).</summary>
internal static class InputInjectorProbe
{
    public static bool SizeOk() => InputInjector.InputSize == (IntPtr.Size == 8 ? 40 : 28);
}
