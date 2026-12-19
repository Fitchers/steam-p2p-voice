using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Steamworks;
using SteamCall.Audio;
using SteamCall.Chat;
using SteamCall.Net;
using SteamCall.Sharing;
using SteamCall.UI;
using SteamImage = Steamworks.Data.Image;
using T = SteamCall.UI.Theme;

namespace SteamCall;

internal sealed record FriendInfo(ulong Id, string Name, bool SteamOnline, bool InApp, bool Invisible, bool Favorite, string Status, Color StatusColor);

/// <summary>Главное окно: слева друзья (избранное сверху), справа переписка, звонок, экран, файлы.</summary>
internal sealed class MainForm : Form
{
    private readonly bool _demo;
    private readonly Settings _settings = Settings.Load();
    private readonly AppUpdater _updater = new();
    private readonly Sounds _sounds = new();

    private readonly Transport? _net;
    private readonly CallManager? _call;
    private readonly ChatService _chat;
    private readonly FileTransferService _files;
    private readonly Presence? _presence;

    private readonly System.Windows.Forms.Timer _fastTimer = new() { Interval = 10 };
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 200 };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 2 * 60 * 60 * 1000 };

    private readonly Dictionary<ulong, Bitmap> _avatars = new();
    private readonly HashSet<ulong> _avatarRequested = new();
    private List<FriendInfo> _demoFriends = new();
    private string _listSignature = "";
    private DateTime _lastFriendsRefresh = DateTime.MinValue;
    private int _hoverIndex = -1;
    private ulong _selected;
    private ScreenViewerForm? _viewer;
    private PointerOverlay? _overlay;

    // --- трей ---
    private readonly NotifyIcon _tray = new();
    private bool _exiting;
    private bool _trayHintShown;
    private ulong _balloonPeer;

    // --- левая колонка ---
    private readonly PictureBox _meAvatar = new();
    private readonly Label _meName = new();
    private readonly Label _meSub = new();
    private readonly Panel _updateBanner = new();
    private readonly Label _updateText = new();
    private readonly Button _updateBtn = new();
    private readonly TextBox _search = new();
    private readonly ListBox _list = new();

    // --- правая колонка ---
    private readonly Panel _right = new();
    private readonly Panel _callBar = new();
    private readonly Label _callBarText = new();
    private readonly Button _callBarHangup = new();
    private readonly Button _callBarRejoin = new();
    private readonly Panel _convHeader = new();
    private readonly PictureBox _peerAvatar = new();
    private readonly Label _peerName = new();
    private readonly Button _starBtn = new();
    private readonly Label _peerStatus = new();
    private readonly Label _meTalk = new();
    private readonly Label _peerTalk = new();
    private readonly FlowLayoutPanel _headerButtons = new();
    private readonly Button _hEnd = new(), _hAccept = new(), _hScreen = new(), _hCamera = new(), _hMute = new(), _hVolume = new(), _hCall = new();
    private readonly Panel _screenBanner = new();
    private readonly Label _screenBannerText = new();
    private readonly Button _screenBannerBtn = new();
    private readonly ChatView _chatView = new();
    private readonly VideoPanel _videoPanel = new();
    private readonly Panel _inputPanel = new();
    private readonly TextBox _input = new();
    private readonly Button _sendBtn = new();
    private readonly Button _attachBtn = new();
    private readonly Label _empty = new();
    private readonly Label _statusBar = new();

    public MainForm(bool demo)
    {
        _demo = demo;
        _sounds.Enabled = _settings.SoundsEnabled;

        if (!demo)
        {
            _net = new Transport();
            _call = new CallManager(_net, _settings);
            _presence = new Presence(_net);
            _call.StateChanged += OnCallStateChanged;
            _call.ScreenChanged += OnScreenChanged;
            _call.Notice += ShowNotice;
            _call.CallEnded += OnCallEnded;
            _call.PeerLeft += _ => _sounds.Play(Sounds.Kind.Hangup);
            _call.PeerReturned += _ => _sounds.Play(Sounds.Kind.Message);
            _call.CameraChanged += UpdateCallUi;
            _call.PointerMoved += (x, y) => Overlay()?.MovePointer(x, y);
            _call.PointerHidden += () => _overlay?.HidePointer();
            _call.PointerPinged += (x, y) => Overlay()?.Ping(x, y);
            _call.ControlRequested += OnControlRequested;
            _call.ControlGrantChanged += OnControlGrantChanged;
            _call.ViewerControlChanged += () => _viewer?.SetControlState(_call.ViewerControl);
            _call.ClipboardFromPeer += OnClipboardFromPeer;
            _call.Audio.NoiseSuppression = _settings.NoiseSuppression;
            _call.Audio.NoiseGate = _settings.NoiseGate;
            SteamFriends.OnPersonaStateChange += _ => _lastFriendsRefresh = DateTime.MinValue;
        }
        _chat = new ChatService(_net);
        _files = new FileTransferService(_net);
        _chat.MessageAdded += OnMessageAdded;
        _chat.Changed += peer => { if (peer == _selected) _chatView.Refresh(false); _list.Invalidate(); };
        _files.JobAdded += OnFileJobAdded;
        _files.JobChanged += _ => _chatView.Refresh(false);

        BuildUi();

        _fastTimer.Tick += (_, _) => FastTick();
        _uiTimer.Tick += (_, _) => UiTick();
        _updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        if (!demo) _fastTimer.Start();
        _uiTimer.Start();
        if (_updater.IsInstalled) _updateTimer.Start();

        SetupTray();
        LoadMe();
        if (demo) SetupDemo();
        RefreshFriends(force: true);
        SelectFriend(0);
        UpdateCallUi();

        if (!demo && !_updater.IsInstalled)
            _statusBar.Text = $"v{_updater.Version} · не установлена через Setup — автообновление выключено";
    }

    // ===================== Интерфейс =====================

    private void BuildUi()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"SteamTalk v{_updater.Version}";
        BackColor = T.Bg;
        ForeColor = T.TextMain;
        Font = T.Base;
        ClientSize = new Size(1060, 690);
        MinimumSize = new Size(860, 540);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        try { Icon = AppIcon.Get(32); } catch { }

        // ============ Левая колонка ============
        var left = new Panel { Dock = DockStyle.Left, Width = 330, BackColor = T.Bg };

        var header = new Panel { Dock = DockStyle.Top, Height = 76, BackColor = T.BgDark };
        _meAvatar.SetBounds(14, 12, 52, 52);
        _meAvatar.SizeMode = PictureBoxSizeMode.Zoom;
        _meAvatar.BackColor = T.Grey;
        _meName.SetBounds(78, 14, 205, 26);
        _meName.Font = T.Title;
        _meName.ForeColor = T.Accent;
        _meName.AutoEllipsis = true;
        _meSub.SetBounds(79, 42, 240, 20);
        _meSub.Width = 240;
        _meSub.Font = T.Small;
        _meSub.ForeColor = T.TextDim;
        _meSub.AutoEllipsis = true;
        var settingsBtn = new Button { Text = "⚙", Width = 34, Height = 34, Location = new Point(290, 4) };
        T.StyleButton(settingsBtn, T.BgDark);
        settingsBtn.Font = new Font("Segoe UI Symbol", 14f);
        settingsBtn.ForeColor = T.TextDim;
        settingsBtn.Click += (_, _) => ShowSettingsMenu(settingsBtn);
        header.Controls.AddRange([_meAvatar, _meName, _meSub, settingsBtn]);
        settingsBtn.BringToFront();

        _updateBanner.Dock = DockStyle.Top;
        _updateBanner.Height = 44;
        _updateBanner.Padding = new Padding(14, 6, 12, 6);
        _updateBanner.BackColor = Color.FromArgb(34, 66, 38);
        _updateBanner.Visible = false;
        _updateText.Dock = DockStyle.Fill;
        _updateText.TextAlign = ContentAlignment.MiddleLeft;
        _updateText.AutoEllipsis = true;
        T.StyleButton(_updateBtn, T.Green);
        _updateBtn.Dock = DockStyle.Right;
        _updateBtn.Width = 130;
        _updateBtn.Text = "Перезапустить";
        _updateBtn.Click += (_, _) => RestartToUpdate();
        _updateBanner.Controls.AddRange([_updateText, _updateBtn]);

        var searchOuter = new Panel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(12, 10, 12, 4), BackColor = T.Bg };
        var searchBox = new Panel { Dock = DockStyle.Fill, BackColor = T.BgInput, Padding = new Padding(10, 7, 8, 4) };
        _search.Dock = DockStyle.Fill;
        _search.BorderStyle = BorderStyle.None;
        _search.BackColor = T.BgInput;
        _search.ForeColor = T.TextMain;
        _search.PlaceholderText = "Поиск друзей…";
        _search.TextChanged += (_, _) => RefreshFriends(force: true);
        searchBox.Controls.Add(_search);
        searchOuter.Controls.Add(searchBox);

        _list.Dock = DockStyle.Fill;
        _list.BorderStyle = BorderStyle.None;
        _list.BackColor = T.Bg;
        _list.DrawMode = DrawMode.OwnerDrawVariable;
        _list.IntegralHeight = false;
        _list.MeasureItem += (_, e) => e.ItemHeight = _list.Items[e.Index] is string ? Scale(30) : Scale(54);
        _list.DrawItem += DrawListItem;
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (_list.SelectedItem is FriendInfo f) OpenConversation(f.Id);
            else if (_list.SelectedItem is string && _list.SelectedIndex + 1 < _list.Items.Count) _list.SelectedIndex++;
        };
        _list.DoubleClick += (_, _) => CallSelected();
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { CallSelected(); e.Handled = true; } };
        _list.MouseMove += (_, e) => SetHover(_list.IndexFromPoint(e.Location));
        _list.MouseLeave += (_, _) => SetHover(-1);
        _list.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var i = _list.IndexFromPoint(e.Location);
            if (i >= 0 && _list.Items[i] is FriendInfo) _list.SelectedIndex = i;
        };
        _list.ContextMenuStrip = BuildFriendMenu();

        left.Controls.Add(_list);
        left.Controls.Add(searchOuter);
        left.Controls.Add(_updateBanner);
        left.Controls.Add(header);

        // ============ Правая колонка ============
        _right.Dock = DockStyle.Fill;
        _right.BackColor = T.BgChat;

        // Плашка текущего звонка (когда открыт чат с другим другом)
        _callBar.Dock = DockStyle.Top;
        _callBar.Height = 40;
        _callBar.BackColor = Color.FromArgb(34, 66, 38);
        _callBar.Padding = new Padding(16, 5, 10, 5);
        _callBar.Visible = false;
        _callBar.Cursor = Cursors.Hand;
        _callBarText.Dock = DockStyle.Fill;
        _callBarText.TextAlign = ContentAlignment.MiddleLeft;
        _callBarText.Font = T.Name;
        _callBarText.Click += (_, _) =>
        {
            if (_call == null) return;
            var id = _call.State != CallState.Idle ? _call.Peer.Value : _call.Rejoinable?.Peer.Value ?? 0;
            if (id != 0) SelectFriendById(id);
        };
        T.StyleButton(_callBarHangup, T.Red);
        _callBarHangup.Dock = DockStyle.Right;
        _callBarHangup.Width = 110;
        _callBarHangup.Text = "Завершить";
        _callBarHangup.Click += (_, _) => OnEndButton();
        T.StyleButton(_callBarRejoin, T.Green);
        _callBarRejoin.Dock = DockStyle.Right;
        _callBarRejoin.Width = 120;
        _callBarRejoin.Text = "↩  Вернуться";
        _callBarRejoin.Visible = false;
        _callBarRejoin.Click += (_, _) => _call?.Rejoin();
        var barGap = new Panel { Dock = DockStyle.Right, Width = 6, BackColor = Color.Transparent };
        _callBar.Controls.AddRange([_callBarText, _callBarRejoin, barGap, _callBarHangup]);

        // Шапка переписки
        _convHeader.Dock = DockStyle.Top;
        _convHeader.Height = 84;
        _convHeader.BackColor = T.BgDark;
        _peerAvatar.SetBounds(16, 14, 56, 56);
        _peerAvatar.SizeMode = PictureBoxSizeMode.Zoom;
        _peerAvatar.BackColor = T.Grey;
        _peerName.SetBounds(86, 14, 200, 28);
        _peerName.Font = T.Title;
        _peerName.AutoSize = true;
        _peerName.MaximumSize = new Size(280, 28);
        _peerName.AutoEllipsis = true;
        _starBtn.Size = new Size(30, 28);
        T.StyleButton(_starBtn, T.BgDark);
        _starBtn.Font = new Font("Segoe UI Symbol", 13f);
        _starBtn.Click += (_, _) => ToggleFavorite(_selected);
        _peerStatus.SetBounds(87, 46, 300, 20);
        _peerStatus.AutoEllipsis = true;
        _meTalk.SetBounds(87, 46, 60, 20);
        _meTalk.Text = "●  Вы";
        _meTalk.Font = T.Small;
        _peerTalk.SetBounds(150, 46, 160, 20);
        _peerTalk.Font = T.Small;
        _peerTalk.AutoEllipsis = true;

        _headerButtons.Dock = DockStyle.Right;
        _headerButtons.AutoSize = true;
        _headerButtons.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _headerButtons.FlowDirection = FlowDirection.RightToLeft;
        _headerButtons.WrapContents = false;
        _headerButtons.Padding = new Padding(0, 22, 12, 0);
        _headerButtons.BackColor = T.BgDark;
        foreach (var (b, c) in new[] { (_hEnd, T.Red), (_hAccept, T.Green), (_hScreen, T.Grey), (_hCamera, T.Grey), (_hMute, T.Grey), (_hVolume, T.Grey), (_hCall, T.Green) })
        {
            T.StyleButton(b, c);
            b.Height = 38;
            b.AutoSize = false;
            b.Margin = new Padding(6, 0, 0, 0);
            _headerButtons.Controls.Add(b);
        }
        _hCall.Text = "📞  Позвонить";
        _hCall.Width = 140;
        _hAccept.Text = "Принять";
        _hAccept.Width = 110;
        _hMute.Width = 150;
        _hVolume.Width = 46;
        _hVolume.Text = "🔊";
        _hVolume.Click += (_, _) => ShowVolumePopup();
        _hScreen.Width = 150;
        _hEnd.Width = 110;
        _hCall.Click += (_, _) => CallSelected();
        _hAccept.Click += (_, _) => _call?.Accept();
        _hEnd.Click += (_, _) => OnEndButton();
        _hMute.Click += (_, _) => { _call?.ToggleMute(); UpdateCallUi(); };
        _hScreen.Click += (_, _) => ToggleScreenShare();
        _hCamera.Width = 170;
        _hCamera.Click += (_, _) => ToggleCamera();
        _videoPanel.Dock = DockStyle.Top;
        _videoPanel.Visible = false;
        _videoPanel.SizeToggled += () => _videoPanel.Height = Scale(_videoPanel.Big ? 520 : 300);

        _convHeader.Controls.AddRange([_headerButtons, _peerAvatar, _peerName, _starBtn, _peerStatus, _meTalk, _peerTalk]);
        _peerName.SizeChanged += (_, _) => _starBtn.Location = new Point(_peerName.Right + 4, 14);
        _convHeader.Layout += (_, _) => FitHeaderLabels();
        _headerButtons.SizeChanged += (_, _) => FitHeaderLabels();

        // Плашка «собеседник показывает экран»
        _screenBanner.Dock = DockStyle.Top;
        _screenBanner.Height = 42;
        _screenBanner.BackColor = Color.FromArgb(30, 58, 84);
        _screenBanner.Padding = new Padding(16, 6, 10, 6);
        _screenBanner.Visible = false;
        _screenBannerText.Dock = DockStyle.Fill;
        _screenBannerText.TextAlign = ContentAlignment.MiddleLeft;
        T.StyleButton(_screenBannerBtn, T.Accent);
        _screenBannerBtn.ForeColor = T.BgDark;
        _screenBannerBtn.Dock = DockStyle.Right;
        _screenBannerBtn.Width = 120;
        _screenBannerBtn.Text = "Смотреть";
        _screenBannerBtn.Click += (_, _) => OpenViewer();
        _screenBanner.Controls.AddRange([_screenBannerText, _screenBannerBtn]);

        // Лента переписки
        _chatView.Dock = DockStyle.Fill;
        _chatView.SenderName = m => m.Outgoing ? (_demo ? "Вы" : SteamClient.Name) : NameOf(_selected);
        _chatView.FileAction += OnFileAction;
        _chatView.ResendRequested += m => _chat.Resend(_selected, m);
        _chatView.AllowDrop = true;
        _chatView.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        _chatView.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) SendFiles(paths);
        };

        // Поле ввода
        _inputPanel.Dock = DockStyle.Bottom;
        _inputPanel.Height = 62;
        _inputPanel.Padding = new Padding(14, 10, 14, 12);
        _inputPanel.BackColor = T.BgChat;
        T.StyleButton(_attachBtn, T.BgInput);
        _attachBtn.Dock = DockStyle.Left;
        _attachBtn.Width = 44;
        _attachBtn.Text = "📎";
        _attachBtn.Font = new Font("Segoe UI Symbol", 14f);
        _attachBtn.ForeColor = T.TextMain;
        _attachBtn.Click += (_, _) => PickFiles();
        T.StyleButton(_sendBtn, T.Accent);
        _sendBtn.ForeColor = T.BgDark;
        _sendBtn.Dock = DockStyle.Right;
        _sendBtn.Width = 110;
        _sendBtn.Text = "Отправить";
        _sendBtn.Click += (_, _) => SendMessage();
        var inputBox = new Panel { Dock = DockStyle.Fill, BackColor = T.BgInput, Padding = new Padding(12, 9, 10, 4) };
        _input.Dock = DockStyle.Fill;
        _input.BorderStyle = BorderStyle.None;
        _input.BackColor = T.BgInput;
        _input.ForeColor = T.TextMain;
        _input.Font = T.Message;
        _input.Multiline = true;
        _input.MaxLength = ChatService.MaxLength;
        _input.PlaceholderText = "Сообщение… (Enter — отправить, Shift+Enter — новая строка)";
        _input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; SendMessage(); }
        };
        inputBox.Controls.Add(_input);
        var spacerL = new Panel { Dock = DockStyle.Left, Width = 8, BackColor = T.BgChat };
        var spacerR = new Panel { Dock = DockStyle.Right, Width = 8, BackColor = T.BgChat };
        _inputPanel.Controls.Add(inputBox);
        _inputPanel.Controls.Add(spacerL);
        _inputPanel.Controls.Add(spacerR);
        _inputPanel.Controls.Add(_attachBtn);
        _inputPanel.Controls.Add(_sendBtn);

        _empty.Dock = DockStyle.Fill;
        _empty.TextAlign = ContentAlignment.MiddleCenter;
        _empty.ForeColor = T.TextDim;
        _empty.Text = "Выберите друга слева";
        _empty.Visible = false;

        _right.Controls.Add(_chatView);
        _right.Controls.Add(_empty);
        _right.Controls.Add(_inputPanel);
        _right.Controls.Add(_videoPanel);
        _right.Controls.Add(_screenBanner);
        _right.Controls.Add(_convHeader);
        _right.Controls.Add(_callBar);

        _statusBar.Dock = DockStyle.Bottom;
        _statusBar.Height = 24;
        _statusBar.BackColor = Color.FromArgb(16, 18, 23);
        _statusBar.ForeColor = T.TextDim;
        _statusBar.Font = T.Small;
        _statusBar.Padding = new Padding(10, 0, 6, 0);
        _statusBar.TextAlign = ContentAlignment.MiddleLeft;
        _statusBar.AutoEllipsis = true;
        _statusBar.Text = _demo ? "Демо-режим (без Steam)" : "Готово · Steam P2P · AppID 480";

        var divider = new Panel { Dock = DockStyle.Left, Width = 1, BackColor = Color.FromArgb(16, 18, 23) };

        Controls.Add(_right);
        Controls.Add(divider);
        Controls.Add(left);
        Controls.Add(_statusBar);

        ResumeLayout(false);
        PerformLayout();
    }

    private int Scale(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

    /// <summary>Имя, статус и индикаторы занимают место до кнопок справа.</summary>
    private void FitHeaderLabels()
    {
        int right = _headerButtons.Left - Scale(12);
        _peerStatus.Width = Math.Max(60, right - _peerStatus.Left);
        _peerTalk.Width = Math.Max(60, right - _peerTalk.Left);
        _peerName.MaximumSize = new Size(Math.Max(60, right - _peerName.Left - Scale(36)), _peerName.Height);
    }

    private ContextMenuStrip BuildFriendMenu()
    {
        var menu = Menus.Dark();
        var call = menu.Items.Add("📞  Позвонить", null, (_, _) => CallSelected());
        var fav = menu.Items.Add("★  В избранное", null, (_, _) => ToggleFavorite(_selected));
        var file = menu.Items.Add("📎  Отправить файл…", null, (_, _) => PickFiles());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Скопировать SteamID64", null, (_, _) =>
        {
            if (_selected != 0) { Clipboard.SetText(_selected.ToString()); ShowNotice("SteamID скопирован"); }
        });
        menu.Items.Add("Открыть профиль Steam", null, (_, _) =>
        {
            if (_selected != 0)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://steamcommunity.com/profiles/{_selected}") { UseShellExecute = true });
        });
        menu.Opening += (_, e) =>
        {
            if (_list.SelectedItem is not FriendInfo f) { e.Cancel = true; return; }
            fav.Text = f.Favorite ? "☆  Убрать из избранного" : "★  В избранное";
            call.Enabled = CurrentState == CallState.Idle;
        };
        return menu;
    }

    private void ApplyAudioSettings()
    {
        _settings.Save();
        if (_call == null) return;
        _call.Audio.NoiseSuppression = _settings.NoiseSuppression;
        _call.Audio.NoiseGate = _settings.NoiseGate;
        _call.Audio.ApplyProcessing();
    }

    private void ShowSettingsMenu(Control anchor)
    {
        var menu = Menus.Dark();
        var sounds = new ToolStripMenuItem("Звуки звонков и сообщений") { Checked = _settings.SoundsEnabled, CheckOnClick = true };
        sounds.CheckedChanged += (_, _) =>
        {
            _settings.SoundsEnabled = _sounds.Enabled = sounds.Checked;
            _settings.Save();
        };
        menu.ShowImageMargin = true;
        menu.Items.Add(sounds);

        var rnn = new ToolStripMenuItem("Шумоподавление (как в Discord)") { Checked = _settings.NoiseSuppression, CheckOnClick = true };
        var gate = new ToolStripMenuItem("Не передавать тишину и фоновый шум") { Checked = _settings.NoiseGate, CheckOnClick = true, Enabled = _settings.NoiseSuppression };
        rnn.CheckedChanged += (_, _) => { _settings.NoiseSuppression = rnn.Checked; gate.Enabled = rnn.Checked; ApplyAudioSettings(); };
        gate.CheckedChanged += (_, _) => { _settings.NoiseGate = gate.Checked; ApplyAudioSettings(); };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(rnn);
        menu.Items.Add(gate);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Проверить обновления", null, async (_, _) =>
        {
            if (!_updater.IsInstalled) { ShowNotice("Автообновление работает только в установленной версии"); return; }
            ShowNotice("Проверяем обновления…");
            await CheckUpdatesAsync();
            if (_updater.ReadyVersion == null) ShowNotice($"Установлена последняя версия (v{_updater.Version})");
        });
        menu.Items.Add("Папка с историей чатов", null, (_, _) =>
        {
            Directory.CreateDirectory(Settings.DataDir);
            System.Diagnostics.Process.Start("explorer.exe", Settings.DataDir);
        });
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    // ===================== Я и друзья =====================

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
        if (_demo) return _demoFriends.Select(f => f with { Favorite = _settings.IsFavorite(f.Id) });

        return SteamFriends.GetFriends().Select(f =>
        {
            bool fav = _settings.IsFavorite(f.Id.Value);
            bool appByP2P = _presence?.IsAppOnline(f.Id) == true;
            bool inApp = f.IsPlayingThisGame || appByP2P;
            bool invisible = appByP2P && !f.IsOnline;
            var (status, color) = Describe(f, inApp, invisible, fav);
            return new FriendInfo(f.Id.Value, f.Name ?? f.Id.Value.ToString(), f.IsOnline, inApp, invisible, fav, status, color);
        });
    }

    private static (string, Color) Describe(Friend f, bool inApp, bool invisible, bool fav)
    {
        if (invisible) return ("В SteamTalk (невидимка) — можно позвонить", T.InApp);
        if (inApp) return ("В SteamTalk — можно позвонить", T.InApp);
        if (!f.IsOnline) return (fav ? "Не в сети или невидимка" : "Не в сети", T.TextDim);
        if (f.GameInfo.HasValue) return ("В игре", T.Accent);
        return f.State switch
        {
            FriendState.Away or FriendState.Snooze => ("Отошёл", T.Away),
            FriendState.Busy => ("Не беспокоить", T.Away),
            _ => ("В сети", T.Accent)
        };
    }

    private void RefreshFriends(bool force = false)
    {
        if (!force && (DateTime.Now - _lastFriendsRefresh).TotalSeconds < 3) return;
        _lastFriendsRefresh = DateTime.Now;

        List<FriendInfo> all;
        try { all = QueryFriends().ToList(); }
        catch (Exception e) { ShowNotice("Не удалось получить друзей: " + e.Message); return; }

        var q = _search.Text.Trim();
        var shown = all.Where(f => q.Length == 0 || f.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || f.Id.ToString().Contains(q));
        static int Rank(FriendInfo f) => f.InApp ? 0 : f.SteamOnline ? 1 : 2;
        var favs = shown.Where(f => f.Favorite).OrderBy(Rank).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var rest = shown.Where(f => !f.Favorite).OrderBy(Rank).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        var items = new List<object>();
        if (favs.Count > 0) { items.Add("★  ИЗБРАННОЕ"); items.AddRange(favs); }
        int online = all.Count(f => f.SteamOnline || f.InApp), inApp = all.Count(f => f.InApp);
        items.Add($"ДРУЗЬЯ  ·  {online} в сети  ·  {inApp} в SteamTalk");
        items.AddRange(rest);

        var sig = string.Join("|", items.Select(i => i is FriendInfo f ? $"{f.Id}:{f.Name}:{f.Status}:{f.Favorite}" : (string)i));
        if (sig == _listSignature) { _list.Invalidate(); return; }
        _listSignature = sig;

        var top = _list.TopIndex;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var i in items) _list.Items.Add(i);
        var idx = items.FindIndex(i => i is FriendInfo f && f.Id == _selected);
        if (idx >= 0) _list.SelectedIndex = idx;
        if (_list.Items.Count > 0) _list.TopIndex = Math.Min(top, _list.Items.Count - 1);
        _list.EndUpdate();

        if (!_demo) foreach (var f in favs.Concat(rest)) RequestAvatar(f.Id);
        UpdateConversationHeader();
    }

    private FriendInfo? Info(ulong id) => _list.Items.OfType<FriendInfo>().FirstOrDefault(f => f.Id == id);

    private string NameOf(ulong id) => Info(id)?.Name ?? (_demo ? "Друг" : Names.Of(id));

    private void SelectFriend(int nth)
    {
        var f = _list.Items.OfType<FriendInfo>().Skip(nth).FirstOrDefault();
        if (f != null) SelectFriendById(f.Id);
        else OpenConversation(0);
    }

    private void SelectFriendById(ulong id)
    {
        for (int i = 0; i < _list.Items.Count; i++)
            if (_list.Items[i] is FriendInfo f && f.Id == id) { _list.SelectedIndex = i; return; }
        OpenConversation(id); // друга скрыл поиск — всё равно открываем
    }

    private void ToggleFavorite(ulong id)
    {
        if (id == 0) return;
        _settings.ToggleFavorite(id);
        ShowNotice(_settings.IsFavorite(id) ? $"{NameOf(id)} в избранном — всегда наверху" : $"{NameOf(id)} убран(а) из избранного");
        _lastFriendsRefresh = DateTime.MinValue;
        RefreshFriends(force: true);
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
            if (id.Value == _selected) _peerAvatar.Image = bmp;
            _list.Invalidate();
        }
        catch { }
    }

    private static Bitmap ToBitmap(SteamImage img)
    {
        int w = (int)img.Width, h = (int)img.Height;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var buf = new byte[w * h * 4];
        var src = img.Data;
        for (int i = 0; i + 3 < buf.Length && i + 3 < src.Length; i += 4)
        {
            buf[i] = src[i + 2]; buf[i + 1] = src[i + 1]; buf[i + 2] = src[i]; buf[i + 3] = src[i + 3];
        }
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        for (int y = 0; y < h; y++) Marshal.Copy(buf, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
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

    private void DrawListItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;
        var g = e.Graphics;
        var r = e.Bounds;

        if (_list.Items[e.Index] is string header)
        {
            using var hb = new SolidBrush(T.Bg);
            g.FillRectangle(hb, r);
            TextRenderer.DrawText(g, header, T.Small, new Rectangle(r.X + Scale(14), r.Y, r.Width, r.Height),
                header.StartsWith('★') ? T.Gold : T.TextDim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
            return;
        }

        var f = (FriendInfo)_list.Items[e.Index];
        bool selected = f.Id == _selected;
        using (var bg = new SolidBrush(selected ? T.BgSelected : e.Index == _hoverIndex ? T.BgHover : T.Bg))
            g.FillRectangle(bg, r);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        int pad = Scale(12), av = Scale(40);
        var avRect = new Rectangle(r.X + pad, r.Y + (r.Height - av) / 2, av, av);
        bool dim = !f.SteamOnline && !f.InApp;

        if (_avatars.TryGetValue(f.Id, out var bmp))
        {
            if (dim)
            {
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = 0.45f });
                g.DrawImage(bmp, avRect, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
            }
            else g.DrawImage(bmp, avRect);
        }
        else
        {
            using var b = new SolidBrush(T.Grey);
            g.FillRectangle(b, avRect);
            TextRenderer.DrawText(g, f.Name.Length > 0 ? f.Name[..1].ToUpperInvariant() : "?", T.Title, avRect, T.TextMain,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        using (var sb = new SolidBrush(f.StatusColor))
            g.FillRectangle(sb, avRect.X, avRect.Bottom, avRect.Width, Scale(3));

        int tx = avRect.Right + Scale(12);
        int right = r.Right - Scale(10);

        // значок непрочитанных
        int unread = _chat.Unread(f.Id);
        if (unread > 0)
        {
            var t = unread > 99 ? "99+" : unread.ToString();
            var sz = TextRenderer.MeasureText(t, T.Small);
            var badge = new Rectangle(right - sz.Width - Scale(10), r.Y + (r.Height - Scale(20)) / 2, sz.Width + Scale(10), Scale(20));
            using var bb = new SolidBrush(T.Accent);
            g.FillEllipse(bb, badge.X, badge.Y, badge.Height, badge.Height);
            g.FillEllipse(bb, badge.Right - badge.Height, badge.Y, badge.Height, badge.Height);
            g.FillRectangle(bb, badge.X + badge.Height / 2, badge.Y, badge.Width - badge.Height, badge.Height);
            TextRenderer.DrawText(g, t, T.Small, badge, T.BgDark, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            right = badge.X - Scale(6);
        }
        else if (_call != null && _call.State != CallState.Idle && _call.Peer.Value == f.Id)
        {
            TextRenderer.DrawText(g, "📞", T.Name, new Rectangle(right - Scale(26), r.Y, Scale(26), r.Height), T.InApp,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            right -= Scale(30);
        }

        var name = (f.Favorite ? "★ " : "") + f.Name;
        TextRenderer.DrawText(g, name, T.Name, new Rectangle(tx, r.Y + Scale(8), right - tx, Scale(22)),
            f.InApp ? T.InApp : dim ? T.TextDim : T.TextMain, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, f.Status, T.Small, new Rectangle(tx, r.Y + Scale(29), right - tx, Scale(18)), f.StatusColor,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    // ===================== Переписка =====================

    private void OpenConversation(ulong id)
    {
        if (id == _selected && id != 0) return;
        _selected = id;
        _chat.OpenPeer = id;

        bool has = id != 0;
        _convHeader.Visible = _inputPanel.Visible = _chatView.Visible = has;
        _empty.Visible = !has;

        if (has)
        {
            _chat.MarkRead(id);
            _chatView.EmptyText = "Здесь пока пусто. Напишите сообщение, позвоните или перетащите сюда файл.";
            _chatView.SetMessages(_chat.Messages(id));
            if (!_demo && !_avatars.ContainsKey(id)) RequestAvatar(id);
        }
        _list.Invalidate();
        UpdateConversationHeader();
        UpdateCallUi();
    }

    private void UpdateConversationHeader()
    {
        if (_selected == 0) return;
        var f = Info(_selected);
        _peerName.Text = f?.Name ?? NameOf(_selected);
        _peerAvatar.Image = _avatars.GetValueOrDefault(_selected);
        bool fav = _settings.IsFavorite(_selected);
        _starBtn.Text = fav ? "★" : "☆";
        _starBtn.ForeColor = fav ? T.Gold : T.TextDim;
        _starBtn.Location = new Point(_peerName.Right + 4, 14);

        if (!(_call != null && _call.State != CallState.Idle && _call.Peer.Value == _selected))
        {
            _peerStatus.Text = f?.Status ?? "";
            _peerStatus.ForeColor = f?.StatusColor ?? T.TextDim;
        }
    }

    private void SendMessage()
    {
        if (_selected == 0) return;
        var text = _input.Text.Trim();
        if (text.Length == 0) return;
        _input.Clear();

        if (_demo)
        {
            _chat.AddDemo(_selected, new ChatMessage { Outgoing = true, Kind = MsgKind.Text, Text = text, State = MsgState.Delivered });
            return;
        }
        _chat.SendText(_selected, text);
        if (Info(_selected) is { InApp: false } f)
            ShowNotice($"У {f.Name} сейчас не запущен SteamTalk — сообщение может не дойти");
    }

    private void OnMessageAdded(ulong peer, ChatMessage m)
    {
        if (peer == _selected) _chatView.Append(m);
        _list.Invalidate();

        if (m.Outgoing || m.Kind == MsgKind.System) return;
        if (peer != _selected || !ContainsFocus)
        {
            _sounds.Play(Sounds.Kind.Message);
            FlashTaskbar();
            if (peer != _selected) ShowNotice($"Новое сообщение от {NameOf(peer)}");
            if (!Visible) TrayBalloon(peer, NameOf(peer), m.Kind == MsgKind.File ? $"📎 {m.Text}" : m.Text);
        }
    }

    // ===================== Файлы =====================

    private void PickFiles()
    {
        if (_selected == 0) return;
        using var dlg = new OpenFileDialog { Title = $"Отправить файл: {NameOf(_selected)}", Multiselect = true };
        if (dlg.ShowDialog(this) == DialogResult.OK) SendFiles(dlg.FileNames);
    }

    private void SendFiles(IEnumerable<string> paths)
    {
        if (_selected == 0) return;
        if (_demo) { ShowNotice("Демо: файлы не отправляются"); return; }
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) { ShowNotice("Папки пока не отправляются — заархивируйте или выберите файлы"); continue; }
            _files.Offer(_selected, p);
        }
    }

    private void OnFileJobAdded(FileJob job)
    {
        _chat.AddFile(job.Peer.Value, job);
        if (!job.Outgoing)
        {
            _sounds.Play(Sounds.Kind.Message);
            FlashTaskbar();
            ShowNotice($"{NameOf(job.Peer.Value)} хочет отправить файл «{job.Name}» ({T.FormatSize(job.Size)})");
        }
    }

    private void OnFileAction(FileJob job, string action)
    {
        switch (action)
        {
            case "accept":
            {
                var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                using var dlg = new SaveFileDialog
                {
                    Title = "Сохранить файл",
                    FileName = job.Name,
                    InitialDirectory = Directory.Exists(downloads) ? downloads : "",
                    OverwritePrompt = true
                };
                if (dlg.ShowDialog(this) == DialogResult.OK) _files.Accept(job, dlg.FileName);
                break;
            }
            case "decline": _files.Decline(job); break;
            case "cancel": _files.Cancel(job); break;
            case "open":
                if (job.LocalPath != null && File.Exists(job.LocalPath))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(job.LocalPath) { UseShellExecute = true });
                break;
            case "folder":
                if (job.LocalPath != null && File.Exists(job.LocalPath))
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{job.LocalPath}\"");
                break;
        }
        _chatView.Refresh(false);
    }

    // ===================== Звонок =====================

    private CallState CurrentState => _call?.State ?? CallState.Idle;

    private void CallSelected()
    {
        if (_selected == 0) return;
        if (_demo) { ShowNotice($"Демо: звонок {NameOf(_selected)}"); return; }
        if (_call == null || _call.State != CallState.Idle) return;

        if (Info(_selected) is { InApp: false } f)
            ShowNotice($"У {f.Name} не видно запущенного SteamTalk — звоним, но может не дойти");
        _call.Call(_selected);
    }

    private void OnEndButton()
    {
        switch (CurrentState)
        {
            case CallState.Ringing: _call!.Decline(); break;
            case CallState.Calling:
            case CallState.InCall:
            case CallState.Waiting: _call!.Hangup(); break;
            case CallState.Idle when _call?.Rejoinable != null: _call.DismissRejoin(); break;
        }
    }

    private void OnCallStateChanged()
    {
        var s = CurrentState;
        switch (s)
        {
            case CallState.Ringing:
                SelectFriendById(_call!.Peer.Value);
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                FlashTaskbar();
                _sounds.Loop(Sounds.Kind.Ringtone);
                ShowFromTray();
                break;
            case CallState.Calling when _call!.IsRejoining:
                _sounds.StopLoop();
                break;
            case CallState.Calling:
                _sounds.Loop(Sounds.Kind.Ringback);
                break;
            case CallState.InCall:
                _sounds.StopLoop();
                _call!.Audio.PeerVolume = _settings.PeerVolume(_call.Peer.Value) / 100f;
                _call.RemoteAudio.Volume = _settings.StreamVolume / 100f;
                break;
            default:
                _sounds.StopLoop();
                break;
        }
        UpdateCallUi();
        _list.Invalidate();
    }

    private void OnCallEnded(CallSummary s)
    {
        if (s.Connected) _sounds.Play(Sounds.Kind.Hangup);
        CloseViewer();

        string text = s switch
        {
            { Connected: true, Outgoing: true } => $"Исходящий звонок · {Fmt(s.Duration)}",
            { Connected: true } => $"Входящий звонок · {Fmt(s.Duration)}",
            { Outgoing: true } => $"Исходящий звонок — {s.Reason.ToLowerInvariant()}",
            _ when s.Reason.StartsWith("Пропущенный") => "📵 Пропущенный звонок",
            _ => $"Входящий звонок — {s.Reason.ToLowerInvariant()}"
        };
        _chat.AddSystem(s.Peer.Value, text);
    }

    private static string Fmt(TimeSpan d) => d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss") : d.ToString(@"mm\:ss");

    private void UpdateCallUi()
    {
        var s = CurrentState;
        bool withSelected = _call != null && s != CallState.Idle && _call.Peer.Value == _selected;
        bool canRejoinSelected = s == CallState.Idle && _call?.Rejoinable?.Peer.Value == _selected && _selected != 0;
        bool talking = s is CallState.InCall or CallState.Waiting;

        // Кнопки шапки
        _hCall.Visible = !withSelected;
        _hCall.Enabled = s == CallState.Idle;
        _hCall.Text = canRejoinSelected ? "↩  Вернуться" : "📞  Позвонить";
        Theme.Recolor(_hCall, _hCall.Enabled ? T.Green : T.Grey);
        _hAccept.Visible = withSelected && s == CallState.Ringing;
        _hEnd.Visible = withSelected;
        _hEnd.Text = s switch { CallState.Ringing => "Отклонить", CallState.Calling => "Отменить", _ => "Завершить" };
        _hMute.Visible = _hVolume.Visible = withSelected && talking;
        _hCamera.Visible = withSelected && s == CallState.InCall;
        if (_call != null)
        {
            _hCamera.Text = _call.CameraOn ? "📷  Выключить камеру" : "📷  Камера";
            Theme.Recolor(_hCamera, _call.CameraOn ? T.Accent : T.Grey);
            _hCamera.ForeColor = _call.CameraOn ? T.BgDark : Color.White;
        }
        UpdateVideoPanel();
        _hScreen.Visible = withSelected && s == CallState.InCall;
        if (_call != null)
        {
            _hMute.Text = _call.Audio.Muted ? "🔇  Микрофон выкл" : "🎙  Микрофон вкл";
            Theme.Recolor(_hMute, _call.Audio.Muted ? Color.FromArgb(130, 70, 40) : T.Grey);
            _hScreen.Text = _call.SharingScreen ? "⏹  Остановить показ" : "🖥  Показать экран";
            Theme.Recolor(_hScreen, _call.SharingScreen ? T.Accent : T.Grey);
            _hScreen.ForeColor = _call.SharingScreen ? T.BgDark : Color.White;
        }

        // Строка состояния под именем
        _meTalk.Visible = _peerTalk.Visible = withSelected && s == CallState.InCall;
        _peerStatus.Visible = !(withSelected && s == CallState.InCall);
        if (withSelected) UpdateCallTimer();
        else UpdateConversationHeader();

        // Плашка сверху: звонок с другим другом, или звонок, в который можно вернуться
        bool rejoinBar = s == CallState.Idle && _call?.Rejoinable != null;
        _callBar.Visible = (s != CallState.Idle && !withSelected) || rejoinBar;
        _callBarRejoin.Visible = rejoinBar;
        _callBarHangup.Text = rejoinBar ? "✕" : "Завершить";
        _callBarHangup.Width = rejoinBar ? Scale(44) : Scale(110);
        _callBar.BackColor = rejoinBar || s == CallState.Waiting ? Color.FromArgb(70, 58, 26) : Color.FromArgb(34, 66, 38);
        UpdateCallTimer();
        OnScreenChanged();
    }

    /// <summary>Тексты со временем: длительность, обратный отсчёт ожидания/возврата. Каждые 200 мс.</summary>
    private void UpdateCallTimer()
    {
        if (_call == null) return;

        if (_call.State == CallState.Idle)
        {
            if (_call.Rejoinable is { } rj)
            {
                var left = rj.Until - DateTime.Now;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                _callBarText.Text = $"↩  Звонок с {Names.Of(rj.Peer)} ещё идёт — можно вернуться · {Fmt(left)}";
            }
            return;
        }

        var name = Names.Of(_call.Peer);
        var d = DateTime.Now - _call.CallStarted;
        var wait = _call.WaitLeft < TimeSpan.Zero ? TimeSpan.Zero : _call.WaitLeft;
        string waitText = _call.WaitReason == WaitReason.PeerLeft
            ? $"⏳  {name} вышел(а) из звонка — ждём · {Fmt(wait)}"
            : $"📶  Связь пропала — переподключаемся… · {Fmt(wait)}";

        _callBarText.Text = _call.State switch
        {
            CallState.Calling when _call.IsRejoining => $"↩  Возвращаемся в звонок с {name}…",
            CallState.Calling => $"📞  Звоним {name}…",
            CallState.Ringing => $"📞  Входящий звонок: {name} — нажмите, чтобы ответить",
            CallState.Waiting => waitText,
            _ => $"📞  Разговор с {name} · {Fmt(d)}"
        };

        if (_call.Peer.Value != _selected) return;
        switch (_call.State)
        {
            case CallState.InCall:
                _peerTalk.Text = $"●  {name}  ·  {Fmt(d)}" + (_call.Audio.EchoCancellation ? "" : "  ·  без эхоподавления");
                break;
            case CallState.Waiting:
                _peerStatus.Text = waitText;
                _peerStatus.ForeColor = T.Away;
                break;
            case CallState.Calling:
                _peerStatus.Text = _call.IsRejoining ? "↩  Возвращаемся в звонок…" : "📞  Вызов… ждём ответа";
                _peerStatus.ForeColor = T.InApp;
                break;
            case CallState.Ringing:
                _peerStatus.Text = "📞  Входящий звонок";
                _peerStatus.ForeColor = T.InApp;
                break;
        }
    }

    // ===================== Экран =====================

    private void ToggleScreenShare()
    {
        if (_call == null || _call.State != CallState.InCall) return;
        if (_call.SharingScreen) { _call.StopScreenShare(); return; }

        var screens = System.Windows.Forms.Screen.AllScreens;
        var menu = Menus.Dark();
        menu.ShowImageMargin = true;
        for (int i = 0; i < screens.Length; i++)
        {
            var sc = screens[i];
            var title = screens.Length == 1
                ? $"🖥  Показать экран  ·  {sc.Bounds.Width}×{sc.Bounds.Height}"
                : $"🖥  Экран {i + 1}  ·  {sc.Bounds.Width}×{sc.Bounds.Height}{(sc.Primary ? "  ·  основной" : "")}";
            menu.Items.Add(title, null, (_, _) => StartShare(sc));
        }
        menu.Items.Add(new ToolStripSeparator());
        var audio = new ToolStripMenuItem("🔊  Транслировать звук компьютера") { Checked = _settings.ShareAudio, CheckOnClick = true };
        audio.CheckedChanged += (_, _) => { _settings.ShareAudio = audio.Checked; _settings.Save(); };
        menu.Items.Add(audio);
        menu.Show(_hScreen, new Point(0, _hScreen.Height));
    }

    private void StartShare(System.Windows.Forms.Screen sc)
    {
        _call?.StartScreenShare(sc.Bounds, _settings.ShareAudio);
        ShowNotice(_call?.SharingAudio == true
            ? "Вы показываете экран со звуком компьютера. Остановить — «Остановить показ»"
            : "Вы показываете экран. Остановить — «Остановить показ»");
    }

    /// <summary>Громкость собеседника и трансляции (как в Discord, запоминается для каждого друга).</summary>
    private void ShowVolumePopup()
    {
        if (_call == null || _call.State != CallState.InCall) return;
        var peer = _call.Peer.Value;

        var panel = new Panel { BackColor = T.BgDark, Padding = new Padding(12, 10, 12, 10), Width = 420 };
        var voice = new VolumeRow($"🗣  {Names.Of(_call.Peer)}") { Dock = DockStyle.Top, BackColor = T.BgDark };
        voice.Slider.Value = _settings.PeerVolume(peer);
        voice.Slider.ValueChanged += (_, _) =>
        {
            _call.Audio.PeerVolume = voice.Slider.Value / 100f;
            _settings.PeerVolumes[peer] = voice.Slider.Value;
        };
        var stream = new VolumeRow("🖥  Трансляция") { Dock = DockStyle.Top, BackColor = T.BgDark };
        stream.Slider.Value = _settings.StreamVolume;
        stream.Slider.ValueChanged += (_, _) =>
        {
            _call.RemoteAudio.Volume = stream.Slider.Value / 100f;
            _settings.StreamVolume = stream.Slider.Value;
        };
        var hint = new Label
        {
            Dock = DockStyle.Top, Height = 22, ForeColor = T.TextDim, Font = T.Small,
            Text = "Колёсико — шаг 5%, двойной клик — 100%. Выше 100% — усиление."
        };
        panel.Controls.Add(hint);
        panel.Controls.Add(stream);
        panel.Controls.Add(voice);
        panel.Height = voice.Height + stream.Height + hint.Height + panel.Padding.Vertical;

        var host = new ToolStripControlHost(panel) { Margin = Padding.Empty, Padding = Padding.Empty, AutoSize = false, Size = panel.Size };
        var drop = new ToolStripDropDown { Padding = Padding.Empty, BackColor = T.BgDark, Renderer = new DarkMenuRenderer() };
        drop.Items.Add(host);
        drop.Closed += (_, _) => _settings.Save();
        drop.Show(_hVolume, new Point(_hVolume.Width - panel.Width, _hVolume.Height));
    }

    private void OnScreenChanged()
    {
        if (_call == null) return;
        bool remote = _call.RemoteScreen.Active && _call.State == CallState.InCall;
        _screenBanner.Visible = remote && _call.Peer.Value == _selected;
        _screenBannerText.Text = $"🖥  {Names.Of(_call.Peer)} показывает экран";

        if (remote && _viewer == null && !_viewerDismissed) OpenViewer();
        if (!remote) { CloseViewer(); _viewerDismissed = false; }
        UpdateCallUiButtonsOnly();
        if (!_call.SharingScreen) CloseOverlay();
    }

    private bool _viewerDismissed;

    private void UpdateCallUiButtonsOnly()
    {
        if (_call == null) return;
        _hScreen.Text = _call.SharingScreen ? "⏹  Остановить показ" : "🖥  Показать экран";
        Theme.Recolor(_hScreen, _call.SharingScreen ? T.Accent : T.Grey);
        _hScreen.ForeColor = _call.SharingScreen ? T.BgDark : Color.White;
    }

    private void OpenViewer()
    {
        if (_call == null) return;
        if (_viewer != null) { _viewer.Activate(); return; }
        _viewerDismissed = false;
        _call.RemoteAudio.Volume = _settings.StreamVolume / 100f;
        _viewer = new ScreenViewerForm(_call.RemoteScreen, _call.RemoteAudio, Names.Of(_call.Peer), _settings.StreamVolume);
        _viewer.VolumeChanged += v => { _settings.StreamVolume = v; _settings.Save(); };
        _viewer.PointerMoved += (x, y) => _call.SendPointerMove(x, y);
        _viewer.PointerLeft += () => _call.SendPointerHide();
        _viewer.PointerClicked += (x, y) => _call.SendPointerPing(x, y);
        _viewer.ControlButtonClicked += OnViewerControlClicked;
        _viewer.InputMouse += (k, x, y, d) => _call.SendMouse(k, x, y, d);
        _viewer.InputKey += (vk, up) => _call.SendKey(vk, up);
        _viewer.InputChar += c => _call.SendChar(c);
        _viewer.PasteRequested += SendMyClipboard;
        _viewer.SetControlState(_call.ViewerControl);
        _viewer.FormClosed += (_, _) =>
        {
            _viewer = null;
            if (_call.RemoteScreen.Active) _viewerDismissed = true;
        };
        _viewer.Show();
    }

    // ===================== Камера =====================

    private void ToggleCamera()
    {
        if (_call == null || _call.State != CallState.InCall) return;
        if (_call.CameraOn) { _call.StopCamera(); return; }

        var cams = Cameras.List();
        if (cams.Count == 0) { ShowNotice("Камера не найдена"); return; }
        if (cams.Count == 1) { _ = StartCamera(cams[0]); return; }

        var menu = Menus.Dark();
        foreach (var c in cams)
        {
            var cam = c;
            menu.Items.Add("📷  " + cam.Name + (cam.Name == _settings.CameraName ? "  ·  последняя" : ""), null, (_, _) => _ = StartCamera(cam));
        }
        menu.Show(_hCamera, new Point(0, _hCamera.Height));
    }

    private async Task StartCamera(FlashCap.CaptureDeviceDescriptor cam)
    {
        if (_call == null) return;
        _settings.CameraName = cam.Name;
        _settings.Save();
        ShowNotice($"Включаем камеру «{cam.Name}»…");
        await _call.StartCameraAsync(cam);
        if (_call.CameraOn) ShowNotice($"Камера включена: {cam.Name}");
    }

    /// <summary>Панель видео видна, пока чья-то камера включена (в разговоре с открытым другом).</summary>
    private void UpdateVideoPanel()
    {
        if (_call == null) return;
        bool show = _call.State == CallState.InCall && _call.Peer.Value == _selected &&
                    (_call.CameraOn || _call.RemoteCamera.Active);
        _videoPanel.PeerName = Names.Of(_call.Peer);
        _videoPanel.Bind(_call.RemoteCamera, _call.LocalCamera);
        if (_videoPanel.Visible != show)
        {
            _videoPanel.Height = Scale(_videoPanel.Big ? 520 : 300);
            _videoPanel.Visible = show;
        }
    }

    // ===================== Курсор собеседника на моём экране =====================

    private PointerOverlay? Overlay()
    {
        if (_call is not { SharingScreen: true }) return null;
        if (_overlay == null || _overlay.IsDisposed)
            _overlay = new PointerOverlay(_call.SharedScreenBounds, Names.Of(_call.Peer));
        return _overlay;
    }

    // ===================== Удалённое управление =====================

    private ControlBar? _controlBar;
    private ConsentForm? _consent;

    /// <summary>Собеседник просит управление — спрашиваем (окно поверх всего, само отклонится через 30 с).</summary>
    private void OnControlRequested(SteamId from)
    {
        if (_call == null || _consent != null) return;
        _sounds.Play(Sounds.Kind.Message);
        FlashTaskbar();
        _consent = new ConsentForm(Names.Of(from));
        _consent.FormClosed += (_, _) =>
        {
            var allowed = _consent?.Allowed == true;
            _consent = null;
            if (_call == null || !_call.SharingScreen) return;
            if (allowed) _call.GrantControl();
            else _call.DenyControl();
        };
        _consent.Show();
        _consent.Activate();
    }

    /// <summary>Управление дали/забрали — показать или убрать красную плашку сверху экрана.</summary>
    private void OnControlGrantChanged()
    {
        if (_call is { ControlGranted: true })
        {
            if (_controlBar != null) return;
            _controlBar = new ControlBar(_call.SharedScreenBounds, Names.Of(_call.Peer));
            _controlBar.RevokeClicked += () => _call.RevokeControl(notifyPeer: true, reason: "Вы забрали управление");
            _controlBar.ClipboardChanged += text => _call.OnLocalClipboard(text);
            _controlBar.Show();
            ShowNotice($"{Names.Of(_call.Peer)} управляет вашим компьютером. Забрать — красная плашка сверху экрана");
        }
        else
        {
            var bar = _controlBar;
            _controlBar = null;
            bar?.Close();
        }
    }

    /// <summary>Зритель: текст из буфера собеседника → в свой буфер.</summary>
    private void OnClipboardFromPeer(string text)
    {
        try
        {
            if (_call is { ControlGranted: true }) { if (text.Length > 0) Clipboard.SetText(text); }
            else if (text.Length > 0) { Clipboard.SetText(text); ShowNotice("Текст из его буфера обмена скопирован к вам"); }
        }
        catch { /* буфер занят другой программой */ }
    }

    private void OnViewerControlClicked()
    {
        if (_call == null) return;
        if (_call.ViewerControl == CallManager.ViewerControlState.None) _call.RequestControl();
        else _call.StopControl();
    }

    private void SendMyClipboard()
    {
        try { if (Clipboard.ContainsText()) _call?.SendClipboard(Clipboard.GetText()); } catch { }
    }

    private void CloseOverlay()
    {
        var o = _overlay;
        _overlay = null;
        o?.Close();
    }

    private void CloseViewer()
    {
        var v = _viewer;
        _viewer = null;
        v?.Close();
    }

    // ===================== Таймеры =====================

    private void FastTick()
    {
        try
        {
            SteamClient.RunCallbacks();
            _net?.Dispatch();
        }
        catch (Exception e) { ShowNotice("Ошибка: " + e.Message); }
    }

    private void UiTick()
    {
        try
        {
            _call?.Tick();
            _chat.Tick();
            _files.Tick();
            _presence?.Tick(_settings.Favorites.Append(_selected).Where(id => id != 0));
            RefreshFriends();

            if (_call is { State: CallState.InCall } c0) UpdateVideoPanel();
            if (_call is { State: CallState.InCall } c)
            {
                UpdateCallTimer();
                var now = DateTime.Now;
                _meTalk.ForeColor = c.Audio.Muted ? T.Red : (now - c.Audio.LastVoiceOut).TotalMilliseconds < 300 ? T.InApp : T.TextDim;
                _peerTalk.ForeColor = (now - c.Audio.LastVoiceIn).TotalMilliseconds < 300 ? T.InApp : T.TextDim;
            }
            else if (_call != null && (_call.State != CallState.Idle || _call.Rejoinable != null)) UpdateCallTimer();

            if (_chatView.HasActiveFiles) _chatView.Refresh(false);
        }
        catch (Exception e) { ShowNotice("Ошибка: " + e.Message); }
    }

    private void ShowNotice(string text) => _statusBar.Text = $"{DateTime.Now:HH:mm}  {text}";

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
        catch { /* нет сети — попробуем позже */ }
    }

    private void RestartToUpdate()
    {
        if (CurrentState != CallState.Idle) { ShowNotice("Сначала завершите звонок — потом перезапуск с обновлением"); return; }
        if (_files.AnyActive) { ShowNotice("Идёт передача файла — дождитесь окончания"); return; }
        if (_updater.ScheduleRestart()) ExitApp();
    }

    // ===================== Окно =====================

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _ = CheckUpdatesAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int)); } catch { }
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_selected != 0) _chat.MarkRead(_selected);
    }

    // ===================== Трей =====================

    private void SetupTray()
    {
        _tray.Text = "SteamTalk";
        _tray.Icon = AppIcon.Get(SystemInformation.SmallIconSize.Width);
        _tray.Visible = true;

        var menu = Menus.Dark();
        menu.Items.Add("Открыть SteamTalk", null, (_, _) => ShowFromTray());
        var sounds = new ToolStripMenuItem("Звуки") { CheckOnClick = true };
        sounds.CheckedChanged += (_, _) => { _settings.SoundsEnabled = _sounds.Enabled = sounds.Checked; _settings.Save(); };
        menu.ShowImageMargin = true;
        menu.Items.Add(sounds);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());
        menu.Opening += (_, _) => sounds.Checked = _settings.SoundsEnabled;
        _tray.ContextMenuStrip = menu;

        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        _tray.BalloonTipClicked += (_, _) =>
        {
            ShowFromTray();
            if (_balloonPeer != 0) SelectFriendById(_balloonPeer);
        };
    }

    /// <summary>Показать окно (из трея, при входящем звонке, при повторном запуске программы).</summary>
    public void ShowFromTray()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void TrayBalloon(ulong peer, string title, string text)
    {
        _balloonPeer = peer;
        _tray.ShowBalloonTip(4000, title, text.Length > 200 ? text[..200] + "…" : text, ToolTipIcon.None);
    }

    /// <summary>Настоящий выход (из меню трея или для обновления).</summary>
    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Крестик — сворачиваем в трей, программа продолжает принимать звонки и сообщения
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && !_demo)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _balloonPeer = 0;
                _tray.ShowBalloonTip(4000, "SteamTalk работает в трее",
                    "Звонки и сообщения продолжают приходить. Выход — правой кнопкой по значку.", ToolTipIcon.Info);
            }
            return;
        }

        if (_files.AnyActive && e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(this, "Идёт передача файла. Закрыть и прервать её?", "SteamTalk",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            e.Cancel = true;
            _exiting = false;
            return;
        }

        _fastTimer.Stop();
        _uiTimer.Stop();
        _updateTimer.Stop();
        CloseViewer();
        CloseOverlay();
        _files.CancelAll();
        _call?.Dispose();
        _net?.Dispose();
        _sounds.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        base.OnFormClosing(e);
    }

    private void FlashTaskbar()
    {
        if (ContainsFocus || !IsHandleCreated) return;
        var info = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = Handle, dwFlags = 3 | 12, uCount = uint.MaxValue };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ===================== Демо =====================

    private void SetupDemo()
    {
        _demoFriends =
        [
            new(1, "Алексей", false, true, true, false, "В SteamTalk (невидимка) — можно позвонить", T.InApp),
            new(2, "Mira", true, true, false, false, "В SteamTalk — можно позвонить", T.InApp),
            new(3, "Дмитрий", true, false, false, false, "В игре", T.Accent),
            new(4, "kitten_42", true, false, false, false, "В сети", T.Accent),
            new(5, "Ольга", true, false, false, false, "Отошла", T.Away),
            new(6, "Pavel", false, false, false, false, "Не в сети", T.TextDim),
        ];
        if (!_settings.Favorites.Contains(1)) { _settings.Favorites.Add(1); }

        var now = DateTime.Now;
        _chat.AddDemo(1, new ChatMessage { Outgoing = false, Kind = MsgKind.Text, Text = "Привет! Созвонимся вечером?", Time = now.AddMinutes(-14), State = MsgState.Received });
        _chat.AddDemo(1, new ChatMessage { Outgoing = true, Kind = MsgKind.Text, Text = "Да, давай в 8. Покажу экран с билдом.", Time = now.AddMinutes(-13), State = MsgState.Delivered });
        _chat.AddDemo(1, new ChatMessage { Outgoing = true, Kind = MsgKind.Text, Text = "И скину файл с логами, он большой, так что посмотри когда будет время — там видно, где падает сборка после обновления зависимостей.", Time = now.AddMinutes(-13), State = MsgState.Delivered });
        _chat.AddDemo(1, new ChatMessage { Kind = MsgKind.System, Text = "Исходящий звонок · 12:41", Time = now.AddMinutes(-9), State = MsgState.Received });
        _chat.AddDemo(1, new ChatMessage
        {
            Outgoing = false, Kind = MsgKind.File, Time = now.AddMinutes(-2), State = MsgState.Received,
            File = new FileJob { Id = 1, Outgoing = false, Name = "build-log-2026-12-19.zip", Size = 48_300_000, State = FileState.Incoming }
        });
        var sending = new FileJob { Id = 2, Outgoing = true, Name = "screenshot.png", Size = 3_400_000, State = FileState.Transferring, Started = now.AddSeconds(-3) };
        sending.Transferred = 2_100_000;
        _chat.AddDemo(1, new ChatMessage { Outgoing = true, Kind = MsgKind.File, Time = now.AddMinutes(-1), File = sending, State = MsgState.Received });
        _chat.AddDemo(1, new ChatMessage { Outgoing = true, Kind = MsgKind.Text, Text = "Это сообщение не дошло", Time = now, State = MsgState.Failed });
        _chat.MarkRead(1);
        _chat.AddDemo(2, new ChatMessage { Outgoing = false, Kind = MsgKind.Text, Text = "ты тут?", Time = now, State = MsgState.Received });
    }
}
