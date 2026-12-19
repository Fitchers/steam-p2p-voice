using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Media;
using System.Runtime.InteropServices;
using Steamworks;
using SteamImage = Steamworks.Data.Image;

namespace SteamCall;

internal sealed record FriendInfo(ulong Id, string Name, bool Online, bool InApp, string Status, Color StatusColor);

internal sealed class MainForm : Form
{
    // ---------- Палитра (в стиле Steam) ----------
    private static readonly Color BgDark = Color.FromArgb(23, 26, 33);
    private static readonly Color Bg = Color.FromArgb(27, 40, 56);
    private static readonly Color BgInput = Color.FromArgb(42, 56, 74);
    private static readonly Color BgSelected = Color.FromArgb(46, 78, 104);
    private static readonly Color BgHover = Color.FromArgb(34, 52, 71);
    private static readonly Color Accent = Color.FromArgb(102, 192, 244);
    private static readonly Color TextMain = Color.FromArgb(225, 228, 230);
    private static readonly Color TextDim = Color.FromArgb(128, 140, 152);
    private static readonly Color InApp = Color.FromArgb(164, 208, 7);
    private static readonly Color AwayColor = Color.FromArgb(214, 178, 82);
    private static readonly Color GreenBtn = Color.FromArgb(76, 154, 42);
    private static readonly Color RedBtn = Color.FromArgb(196, 58, 58);
    private static readonly Color GreyBtn = Color.FromArgb(61, 72, 88);

    private readonly bool _demo;
    private readonly CallManager? _call;
    private readonly System.Windows.Forms.Timer _steamTimer = new() { Interval = 10 };
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 200 };

    private readonly Dictionary<ulong, Bitmap> _avatars = new();
    private readonly HashSet<ulong> _avatarRequested = new();
    private string _listSignature = "";
    private bool _friendsDirty = true;
    private DateTime _lastFriendsRefresh = DateTime.MinValue;
    private DateTime _lastRing = DateTime.MinValue;
    private int _hoverIndex = -1;
    private readonly HashSet<Button> _wantVisible = new();

    private readonly Font _fontName = new("Segoe UI Semibold", 10.5f);
    private readonly Font _fontSmall = new("Segoe UI", 8.75f);
    private readonly Font _fontTitle = new("Segoe UI Semibold", 13f);
    private readonly Font _fontBtn = new("Segoe UI Semibold", 10f);

    private readonly ListBox _list = new();
    private readonly TextBox _search = new();
    private readonly Label _friendsHeader = new();
    private readonly PictureBox _meAvatar = new();
    private readonly Label _meName = new();
    private readonly Label _meSub = new();
    private readonly PictureBox _peerAvatar = new();
    private readonly Label _callTitle = new();
    private readonly Label _callSub = new();
    private readonly Label _meTalk = new();
    private readonly Label _peerTalk = new();
    private readonly Button _btnPrimary = new();
    private readonly Button _btnSecondary = new();
    private readonly Button _btnMute = new();
    private readonly Label _statusBar = new();

    private readonly AppUpdater _updater = new();
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 2 * 60 * 60 * 1000 }; // раз в 2 часа
    private readonly Panel _updateBanner = new();
    private readonly Label _updateText = new();
    private readonly Button _updateBtn = new();

    public MainForm(bool demo)
    {
        _demo = demo;
        if (!demo)
        {
            _call = new CallManager();
            _call.StateChanged += OnCallStateChanged;
            _call.Notice += ShowNotice;
            SteamFriends.OnPersonaStateChange += _ => _friendsDirty = true;
        }

        BuildUi();

        _steamTimer.Tick += (_, _) => SteamTick();
        _uiTimer.Tick += (_, _) => UiTick();
        if (!demo) _steamTimer.Start();
        _uiTimer.Start();

        LoadMe();
        RefreshFriends(force: true);
        UpdateCallPanel();

        _updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        if (_updater.IsInstalled) _updateTimer.Start();
        else if (!_demo) _statusBar.Text = $"v{_updater.Version} · не установлена через Setup — автообновление выключено";
    }

    // ===================== Обновления =====================

    private async Task CheckUpdatesAsync()
    {
        if (!_updater.IsInstalled) return;
        try
        {
            var ready = await _updater.CheckAndDownloadAsync();
            if (ready == null || IsDisposed) return;
            _updateText.Text = $"Готово обновление v{ready}";
            _updateBanner.Visible = true;
        }
        catch (Exception e)
        {
            // нет сети / GitHub недоступен — просто попробуем позже
            System.Diagnostics.Debug.WriteLine("Update check failed: " + e.Message);
        }
    }

    private void RestartToUpdate()
    {
        if (CurrentState != CallState.Idle)
        {
            ShowNotice("Сначала завершите звонок — потом перезапуск с обновлением");
            return;
        }
        if (_updater.ScheduleRestart()) Close();
    }

    // ===================== Построение интерфейса =====================

    private void BuildUi()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = $"SteamCall v{_updater.Version}";
        BackColor = Bg;
        ForeColor = TextMain;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(400, 660);
        MinimumSize = new Size(360, 480);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // --- Шапка: мой профиль ---
        var header = new Panel { Dock = DockStyle.Top, Height = 76, BackColor = BgDark };
        _meAvatar.SetBounds(14, 12, 52, 52);
        _meAvatar.SizeMode = PictureBoxSizeMode.Zoom;
        _meAvatar.BackColor = GreyBtn;
        _meName.SetBounds(78, 14, 300, 26);
        _meName.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        _meName.Font = _fontTitle;
        _meName.ForeColor = Accent;
        _meName.AutoEllipsis = true;
        _meSub.SetBounds(79, 42, 300, 20);
        _meSub.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        _meSub.Font = _fontSmall;
        _meSub.ForeColor = TextDim;
        _meSub.AutoEllipsis = true;
        header.Controls.AddRange([_meAvatar, _meName, _meSub]);

        // --- Поиск ---
        var searchOuter = new Panel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(12, 10, 12, 4), BackColor = Bg };
        var searchBox = new Panel { Dock = DockStyle.Fill, BackColor = BgInput, Padding = new Padding(10, 7, 8, 4) };
        _search.Dock = DockStyle.Fill;
        _search.BorderStyle = BorderStyle.None;
        _search.BackColor = BgInput;
        _search.ForeColor = TextMain;
        _search.PlaceholderText = "Поиск друзей…";
        _search.TextChanged += (_, _) => RefreshFriends(force: true);
        searchBox.Controls.Add(_search);
        searchOuter.Controls.Add(searchBox);

        _friendsHeader.Dock = DockStyle.Top;
        _friendsHeader.Height = 26;
        _friendsHeader.Padding = new Padding(14, 0, 0, 0);
        _friendsHeader.TextAlign = ContentAlignment.MiddleLeft;
        _friendsHeader.Font = _fontSmall;
        _friendsHeader.ForeColor = TextDim;
        _friendsHeader.Text = "ДРУЗЬЯ";

        // --- Список друзей ---
        _list.Dock = DockStyle.Fill;
        _list.BorderStyle = BorderStyle.None;
        _list.BackColor = Bg;
        _list.ForeColor = TextMain;
        _list.DrawMode = DrawMode.OwnerDrawFixed;
        _list.IntegralHeight = false;
        _list.DrawItem += DrawFriend;
        _list.SelectedIndexChanged += (_, _) => { if (CurrentState == CallState.Idle) UpdateCallPanel(); };
        _list.DoubleClick += (_, _) => CallSelected();
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { CallSelected(); e.Handled = true; } };
        _list.MouseMove += (_, e) => SetHover(_list.IndexFromPoint(e.Location));
        _list.MouseLeave += (_, _) => SetHover(-1);
        _list.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var i = _list.IndexFromPoint(e.Location);
            if (i >= 0) _list.SelectedIndex = i;
        };
        _list.ContextMenuStrip = BuildContextMenu();

        // --- Панель звонка ---
        var callPanel = new Panel { Dock = DockStyle.Bottom, Height = 150, BackColor = BgDark };
        _peerAvatar.SetBounds(14, 14, 64, 64);
        _peerAvatar.SizeMode = PictureBoxSizeMode.Zoom;
        _peerAvatar.BackColor = GreyBtn;
        _callTitle.SetBounds(90, 14, 296, 26);
        _callTitle.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        _callTitle.Font = _fontTitle;
        _callTitle.ForeColor = TextMain;
        _callTitle.AutoEllipsis = true;
        _callSub.SetBounds(91, 40, 296, 20);
        _callSub.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        _callSub.ForeColor = TextDim;
        _callSub.AutoEllipsis = true;
        _meTalk.SetBounds(91, 62, 90, 18);
        _meTalk.Font = _fontSmall;
        _meTalk.Text = "●  Вы";
        _peerTalk.SetBounds(180, 62, 200, 18);
        _peerTalk.Font = _fontSmall;
        _peerTalk.AutoEllipsis = true;

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 58,
            Padding = new Padding(11, 6, 11, 12),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = BgDark
        };
        StyleButton(_btnPrimary, GreenBtn);
        StyleButton(_btnSecondary, RedBtn);
        StyleButton(_btnMute, GreyBtn);
        _btnPrimary.Click += (_, _) => OnPrimary();
        _btnSecondary.Click += (_, _) => OnSecondary();
        _btnMute.Click += (_, _) => ToggleMute();
        buttons.Controls.AddRange([_btnPrimary, _btnMute, _btnSecondary]);
        buttons.Resize += (_, _) => LayoutButtons(buttons);

        callPanel.Controls.AddRange([_peerAvatar, _callTitle, _callSub, _meTalk, _peerTalk, buttons]);

        _statusBar.Dock = DockStyle.Bottom;
        _statusBar.Height = 24;
        _statusBar.BackColor = Color.FromArgb(16, 18, 23);
        _statusBar.ForeColor = TextDim;
        _statusBar.Font = _fontSmall;
        _statusBar.Padding = new Padding(10, 0, 6, 0);
        _statusBar.TextAlign = ContentAlignment.MiddleLeft;
        _statusBar.AutoEllipsis = true;
        _statusBar.Text = _demo ? "Демо-режим (без Steam)" : "Готово · Steam P2P · AppID 480";

        // Порядок добавления важен для Dock: Fill — первым
        Controls.Add(_list);
        Controls.Add(_friendsHeader);
        Controls.Add(searchOuter);
        // --- Плашка «доступно обновление» (под шапкой) ---
        _updateBanner.Dock = DockStyle.Top;
        _updateBanner.Height = 44;
        _updateBanner.Padding = new Padding(14, 6, 12, 6);
        _updateBanner.BackColor = Color.FromArgb(34, 66, 38);
        _updateBanner.Visible = false;
        _updateText.Dock = DockStyle.Fill;
        _updateText.TextAlign = ContentAlignment.MiddleLeft;
        _updateText.ForeColor = TextMain;
        _updateText.AutoEllipsis = true;
        StyleButton(_updateBtn, GreenBtn);
        _updateBtn.Dock = DockStyle.Right;
        _updateBtn.Width = 140;
        _updateBtn.Font = _fontBtn;
        _updateBtn.Text = "Перезапустить";
        _updateBtn.Click += (_, _) => RestartToUpdate();
        _updateBanner.Controls.Add(_updateText);
        _updateBanner.Controls.Add(_updateBtn);

        Controls.Add(_updateBanner);
        Controls.Add(header);
        Controls.Add(callPanel);
        Controls.Add(_statusBar);

        ResumeLayout(false);
        PerformLayout();

        _list.ItemHeight = Scale(54);
        LayoutButtons(buttons);
    }

    private int Scale(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    private static void StyleButton(Button b, Color color)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(color, 0.15f);
        b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(color, 0.1f);
        b.BackColor = color;
        b.ForeColor = Color.White;
        b.Cursor = Cursors.Hand;
        b.Height = 38;
        b.Margin = new Padding(3, 0, 3, 0);
        b.UseVisualStyleBackColor = false;
    }

    /// <summary>Растягивает видимые кнопки на всю ширину панели поровну.</summary>
    private void LayoutButtons(FlowLayoutPanel panel)
    {
        // b.Visible = false, пока окно не показано, поэтому смотрим на собственный флаг
        var visible = panel.Controls.OfType<Button>().Where(b => _wantVisible.Contains(b)).ToList();
        if (visible.Count == 0) return;
        var avail = panel.ClientSize.Width - panel.Padding.Horizontal;
        var w = avail / visible.Count - 6;
        foreach (var b in visible)
        {
            b.Font = _fontBtn;
            b.Width = Math.Max(60, w);
            b.Height = Scale(38);
        }
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false, BackColor = BgDark, ForeColor = TextMain, Renderer = new DarkMenuRenderer() };
        menu.Items.Add("📞  Позвонить", null, (_, _) => CallSelected());
        menu.Items.Add("Скопировать SteamID64", null, (_, _) =>
        {
            if (_list.SelectedItem is FriendInfo f) { Clipboard.SetText(f.Id.ToString()); ShowNotice($"SteamID {f.Name} скопирован"); }
        });
        menu.Items.Add("Открыть профиль в браузере", null, (_, _) =>
        {
            if (_list.SelectedItem is FriendInfo f)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://steamcommunity.com/profiles/{f.Id}") { UseShellExecute = true });
        });
        return menu;
    }

    // ===================== Друзья =====================

    private void LoadMe()
    {
        if (_demo)
        {
            _meName.Text = "Вы (демо)";
            _meSub.Text = "AppID 480 · Spacewar";
            return;
        }
        _meName.Text = SteamClient.Name;
        _meSub.Text = $"В сети · AppID 480 · {SteamClient.SteamId.Value}";
        RequestAvatar(SteamClient.SteamId);
    }

    private IEnumerable<FriendInfo> QueryFriends()
    {
        if (_demo)
        {
            return
            [
                new(1, "Алексей", true, true, "В SteamCall — можно позвонить", InApp),
                new(2, "Mira", true, true, "В SteamCall — можно позвонить", InApp),
                new(3, "Дмитрий", true, false, "В игре", Accent),
                new(4, "kitten_42", true, false, "В сети", Accent),
                new(5, "Ольга", true, false, "Отошла", AwayColor),
                new(6, "Pavel", false, false, "Не в сети", TextDim),
                new(7, "Sergey_K", false, false, "Не в сети", TextDim),
            ];
        }

        return SteamFriends.GetFriends().Select(f =>
        {
            var (status, color) = Describe(f);
            return new FriendInfo(f.Id.Value, f.Name ?? f.Id.Value.ToString(), f.IsOnline, f.IsPlayingThisGame, status, color);
        });
    }

    private static (string, Color) Describe(Friend f)
    {
        if (f.IsPlayingThisGame) return ("В SteamCall — можно позвонить", InApp);
        if (!f.IsOnline) return ("Не в сети", TextDim);
        if (f.GameInfo.HasValue) return ("В игре", Accent);
        return f.State switch
        {
            FriendState.Away or FriendState.Snooze => ("Отошёл", AwayColor),
            FriendState.Busy => ("Не беспокоить", AwayColor),
            _ => ("В сети", Accent)
        };
    }

    private void RefreshFriends(bool force = false)
    {
        if (!force && !_friendsDirty && (DateTime.Now - _lastFriendsRefresh).TotalSeconds < 10) return;
        _friendsDirty = false;
        _lastFriendsRefresh = DateTime.Now;

        List<FriendInfo> all;
        try { all = QueryFriends().ToList(); }
        catch (Exception e) { ShowNotice("Не удалось получить друзей: " + e.Message); return; }

        var q = _search.Text.Trim();
        var shown = all
            .Where(f => q.Length == 0 || f.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || f.Id.ToString().Contains(q))
            .OrderBy(f => f.InApp ? 0 : f.Online ? 1 : 2)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var online = all.Count(f => f.Online);
        var inApp = all.Count(f => f.InApp);
        _friendsHeader.Text = $"ДРУЗЬЯ  ·  {online} в сети  ·  {inApp} в SteamCall";

        var sig = string.Join("|", shown.Select(f => $"{f.Id}:{f.Name}:{f.Status}"));
        if (sig == _listSignature) return;
        _listSignature = sig;

        var selected = (_list.SelectedItem as FriendInfo)?.Id;
        var top = _list.TopIndex;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var f in shown) _list.Items.Add(f);
        if (selected != null)
        {
            var idx = shown.FindIndex(f => f.Id == selected);
            if (idx >= 0) _list.SelectedIndex = idx;
        }
        if (_list.Items.Count > 0) _list.TopIndex = Math.Min(top, _list.Items.Count - 1);
        _list.EndUpdate();

        if (!_demo)
            foreach (var f in shown) RequestAvatar(f.Id);

        if (CurrentState == CallState.Idle) UpdateCallPanel();
    }

    private async void RequestAvatar(SteamId id)
    {
        if (!_avatarRequested.Add(id.Value)) return;
        try
        {
            var img = await new Friend(id).GetMediumAvatarAsync();
            if (img is not { } i || IsDisposed) return;
            var bmp = ToBitmap(i);
            _avatars[id.Value] = bmp;
            if (id == SteamClient.SteamId) _meAvatar.Image = bmp;
            _list.Invalidate();
            UpdateCallPanel();
        }
        catch { /* аватар не критичен */ }
    }

    private static Bitmap ToBitmap(SteamImage img)
    {
        int w = (int)img.Width, h = (int)img.Height;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var buf = new byte[w * h * 4];
        var src = img.Data;
        for (int i = 0; i + 3 < buf.Length && i + 3 < src.Length; i += 4)
        {
            buf[i] = src[i + 2];     // B
            buf[i + 1] = src[i + 1]; // G
            buf[i + 2] = src[i];     // R
            buf[i + 3] = src[i + 3]; // A
        }
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        for (int y = 0; y < h; y++)
            Marshal.Copy(buf, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
        bmp.UnlockBits(data);
        return bmp;
    }

    private void SetHover(int index)
    {
        if (index == _hoverIndex) return;
        var old = _hoverIndex;
        _hoverIndex = index;
        if (old >= 0 && old < _list.Items.Count) _list.Invalidate(_list.GetItemRectangle(old));
        if (index >= 0 && index < _list.Items.Count) _list.Invalidate(_list.GetItemRectangle(index));
    }

    private void DrawFriend(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;
        var f = (FriendInfo)_list.Items[e.Index];
        var g = e.Graphics;
        var r = e.Bounds;
        bool selected = (e.State & DrawItemState.Selected) != 0;

        using (var bg = new SolidBrush(selected ? BgSelected : e.Index == _hoverIndex ? BgHover : Bg))
            g.FillRectangle(bg, r);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        int pad = Scale(12), av = Scale(40);
        var avRect = new Rectangle(r.X + pad, r.Y + (r.Height - av) / 2, av, av);

        // Аватар (или буква) + цветная полоска статуса снизу, как в Steam
        if (_avatars.TryGetValue(f.Id, out var bmp))
        {
            if (!f.Online)
            {
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = 0.45f });
                g.DrawImage(bmp, avRect, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
            }
            else g.DrawImage(bmp, avRect);
        }
        else
        {
            using var b = new SolidBrush(GreyBtn);
            g.FillRectangle(b, avRect);
            var letter = f.Name.Length > 0 ? f.Name[..1].ToUpperInvariant() : "?";
            TextRenderer.DrawText(g, letter, _fontTitle, avRect, TextMain,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        using (var sb = new SolidBrush(f.StatusColor))
            g.FillRectangle(sb, avRect.X, avRect.Bottom, avRect.Width, Scale(3));

        int tx = avRect.Right + Scale(12);
        int tw = r.Right - tx - Scale(8);
        var nameColor = f.InApp ? InApp : f.Online ? TextMain : TextDim;
        TextRenderer.DrawText(g, f.Name, _fontName, new Rectangle(tx, r.Y + Scale(8), tw, Scale(22)), nameColor,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, f.Status, _fontSmall, new Rectangle(tx, r.Y + Scale(29), tw, Scale(18)), f.StatusColor,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Иконка трубки справа у тех, кому можно звонить
        if (f.InApp && (selected || e.Index == _hoverIndex))
        {
            TextRenderer.DrawText(g, "📞", _fontName, new Rectangle(r.Right - Scale(40), r.Y, Scale(32), r.Height), InApp,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }
    }

    // ===================== Звонок =====================

    private CallState CurrentState => _call?.State ?? CallState.Idle;

    private void CallSelected()
    {
        if (_list.SelectedItem is not FriendInfo f) { ShowNotice("Выберите друга в списке"); return; }
        if (_demo) { ShowNotice($"Демо: звонок {f.Name}"); return; }
        if (_call == null || _call.State != CallState.Idle) return;

        if (!f.Online) ShowNotice($"{f.Name} не в сети — звонок вряд ли дойдёт");
        else if (!f.InApp) ShowNotice($"У {f.Name} не запущен SteamCall — попросите открыть программу");
        _call.Call(f.Id);
    }

    private void OnPrimary()
    {
        switch (CurrentState)
        {
            case CallState.Idle: CallSelected(); break;
            case CallState.Ringing: _call!.Accept(); break;
        }
    }

    private void OnSecondary()
    {
        switch (CurrentState)
        {
            case CallState.Ringing: _call!.Decline(); break;
            case CallState.Calling:
            case CallState.InCall: _call!.Hangup(); break;
        }
    }

    private void ToggleMute()
    {
        if (_call == null) return;
        _call.Muted = !_call.Muted;
        UpdateCallPanel();
    }

    private void OnCallStateChanged()
    {
        if (CurrentState == CallState.Ringing)
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            FlashTaskbar();
            _lastRing = DateTime.MinValue;
        }
        UpdateCallPanel();
    }

    private void UpdateCallPanel()
    {
        var state = CurrentState;
        bool inCall = state == CallState.InCall;

        _meTalk.Visible = _peerTalk.Visible = inCall;
        Show(_btnMute, inCall);

        switch (state)
        {
            case CallState.Idle:
                if (_list.SelectedItem is FriendInfo sel)
                {
                    _peerAvatar.Image = _avatars.GetValueOrDefault(sel.Id);
                    _callTitle.Text = sel.Name;
                    _callSub.Text = sel.InApp ? "Готов(а) к звонку" : sel.Status;
                    _callSub.ForeColor = sel.StatusColor;
                }
                else
                {
                    _peerAvatar.Image = null;
                    _callTitle.Text = "Нет активного звонка";
                    _callSub.Text = "Выберите друга и нажмите «Позвонить»";
                    _callSub.ForeColor = TextDim;
                }
                SetButton(_btnPrimary, "📞  Позвонить", GreenBtn, _list.SelectedItem != null);
                Show(_btnSecondary, false);
                break;

            case CallState.Calling:
                SetPeerHeader();
                _callSub.Text = "Вызов… ожидание ответа";
                _callSub.ForeColor = Accent;
                Show(_btnPrimary, false);
                SetButton(_btnSecondary, "Отменить", RedBtn, true);
                break;

            case CallState.Ringing:
                SetPeerHeader();
                _callSub.Text = "📞  Входящий звонок";
                _callSub.ForeColor = InApp;
                SetButton(_btnPrimary, "Принять", GreenBtn, true);
                SetButton(_btnSecondary, "Отклонить", RedBtn, true);
                break;

            case CallState.InCall:
                SetPeerHeader();
                _callSub.ForeColor = InApp;
                UpdateCallTimer();
                Show(_btnPrimary, false);
                SetButton(_btnSecondary, "Завершить", RedBtn, true);
                var muted = _call!.Muted;
                SetButton(_btnMute, muted ? "🔇  Микрофон выкл" : "🎙  Микрофон вкл", muted ? Color.FromArgb(120, 70, 40) : GreyBtn, true);
                _peerTalk.Text = "●  " + CallManager.NameOf(_call.Peer);
                break;
        }

        if (_btnPrimary.Parent is FlowLayoutPanel fp) LayoutButtons(fp);
    }

    private void SetPeerHeader()
    {
        var peer = _call!.Peer;
        _peerAvatar.Image = _avatars.GetValueOrDefault(peer.Value);
        if (!_avatars.ContainsKey(peer.Value)) RequestAvatar(peer);
        _callTitle.Text = CallManager.NameOf(peer);
    }

    private void Show(Button b, bool visible)
    {
        if (visible) _wantVisible.Add(b); else _wantVisible.Remove(b);
        b.Visible = visible;
    }

    private void SetButton(Button b, string text, Color color, bool enabled)
    {
        Show(b, true);
        b.Text = text;
        b.BackColor = enabled ? color : GreyBtn;
        b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(b.BackColor, 0.15f);
        b.Enabled = enabled;
    }

    private void UpdateCallTimer()
    {
        if (_call is not { State: CallState.InCall }) return;
        var d = DateTime.Now - _call.CallStarted;
        _callSub.Text = $"Разговор  ·  {(int)d.TotalMinutes:00}:{d.Seconds:00}";
    }

    // ===================== Таймеры =====================

    private void SteamTick()
    {
        try
        {
            SteamClient.RunCallbacks();
            _call?.Tick();
        }
        catch (Exception e)
        {
            ShowNotice("Ошибка: " + e.Message);
        }
    }

    private void UiTick()
    {
        RefreshFriends();

        if (_call == null) return;
        var now = DateTime.Now;

        switch (_call.State)
        {
            case CallState.InCall:
                UpdateCallTimer();
                _meTalk.ForeColor = _call.Muted ? RedBtn : (now - _call.LastVoiceOut).TotalMilliseconds < 300 ? InApp : TextDim;
                _peerTalk.ForeColor = (now - _call.LastVoiceIn).TotalMilliseconds < 300 ? InApp : TextDim;
                break;
            case CallState.Ringing when (now - _lastRing).TotalSeconds >= 2.5:
                _lastRing = now;
                SystemSounds.Asterisk.Play();
                break;
        }
    }

    private void ShowNotice(string text) => _statusBar.Text = $"{DateTime.Now:HH:mm}  {text}";

    // ===================== Окно =====================

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int on = 1; // тёмный заголовок окна (Windows 10 20H1+ / 11)
            DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int));
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_btnPrimary.Parent is FlowLayoutPanel fp) LayoutButtons(fp);
        _ = CheckUpdatesAsync(); // первая проверка сразу после запуска
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _steamTimer.Stop();
        _uiTimer.Stop();
        _updateTimer.Stop();
        _call?.Dispose();
        base.OnFormClosing(e);
    }

    private void FlashTaskbar()
    {
        if (ContainsFocus) return;
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = Handle,
            dwFlags = 3 | 12, // FLASHW_ALL | FLASHW_TIMERNOFG
            uCount = uint.MaxValue,
            dwTimeout = 0
        };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = TextMain;
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected => BgSelected;
        public override Color MenuItemBorder => BgSelected;
        public override Color MenuBorder => GreyBtn;
        public override Color ToolStripDropDownBackground => BgDark;
    }
}
