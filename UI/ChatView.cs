using System.Drawing.Drawing2D;
using SteamCall.Chat;

namespace SteamCall.UI;

/// <summary>
/// Лента переписки: сообщения, системные записи (звонки) и карточки файлов с прогрессом и кнопками.
/// Свой рисованный список с прокруткой (у ListBox ограничение высоты элемента 255 px).
/// </summary>
internal sealed class ChatView : Control
{
    private int S(int v) => (int)Math.Round(v * DeviceDpi / 96.0);
    private int PadX => S(18);
    private int Gap => S(2);
    private int GroupGap => S(12);
    private int CardW => S(380);
    private int CardH => S(92);

    private readonly VScrollBar _scroll = new() { Dock = DockStyle.Right, Width = 14 };
    private readonly List<ChatMessage> _items = new();
    private readonly List<Rectangle> _layout = new();
    private readonly List<(Rectangle Rect, Action Act)> _hits = new();
    private int _layoutWidth = -1;
    private int _contentHeight;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<ChatMessage, string> SenderName { get; set; } = m => m.Outgoing ? "Вы" : "Друг";
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string EmptyText { get; set; } = "";

    public event Action<FileJob, string>? FileAction; // accept / decline / cancel / open / folder
    public event Action<ChatMessage>? ResendRequested;

    public ChatView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Theme.BgChat;
        Controls.Add(_scroll);
        _scroll.Scroll += (_, _) => Invalidate();
        _scroll.ValueChanged += (_, _) => Invalidate();
        ContextMenuStrip = BuildMenu();
    }

    public void SetMessages(IEnumerable<ChatMessage> msgs)
    {
        _items.Clear();
        _items.AddRange(msgs);
        _layoutWidth = -1;
        Relayout();
        ScrollToBottom();
    }

    public void Append(ChatMessage m)
    {
        bool atBottom = IsAtBottom();
        _items.Add(m);
        _layoutWidth = -1;
        Relayout();
        if (atBottom || m.Outgoing) ScrollToBottom();
        Invalidate();
    }

    public void Refresh(bool relayout)
    {
        if (relayout) { _layoutWidth = -1; Relayout(); }
        Invalidate();
    }

    public bool HasActiveFiles => _items.Any(i => i.File is { Finished: false });

    // ===================== Раскладка =====================

    private int ContentWidth => Math.Max(100, ClientSize.Width - _scroll.Width - PadX * 2);

    private bool StartsGroup(int i) =>
        i == 0 || _items[i].Kind != MsgKind.Text || _items[i - 1].Kind != MsgKind.Text ||
        _items[i - 1].Outgoing != _items[i].Outgoing || (_items[i].Time - _items[i - 1].Time).TotalMinutes > 5;

    private void Relayout()
    {
        int w = ContentWidth;
        if (w == _layoutWidth && _layout.Count == _items.Count) return;
        _layoutWidth = w;
        _layout.Clear();

        int y = S(12);
        for (int i = 0; i < _items.Count; i++)
        {
            var m = _items[i];
            int h;
            switch (m.Kind)
            {
                case MsgKind.System:
                    y += GroupGap;
                    h = S(22);
                    break;
                case MsgKind.File:
                    y += GroupGap;
                    h = S(20) + CardH;
                    break;
                default:
                    bool head = StartsGroup(i);
                    if (head) y += GroupGap;
                    var size = TextRenderer.MeasureText(m.Text, Theme.Message, new Size(w, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                    h = size.Height + (head ? S(22) : 0) + Gap;
                    break;
            }
            _layout.Add(new Rectangle(PadX, y, w, h));
            y += h;
        }
        _contentHeight = y + S(14);
        UpdateScroll();
    }

    private void UpdateScroll()
    {
        int view = ClientSize.Height;
        int max = Math.Max(0, _contentHeight - view);
        _scroll.Minimum = 0;
        _scroll.LargeChange = Math.Max(1, view);
        _scroll.SmallChange = 40;
        _scroll.Maximum = max + _scroll.LargeChange - 1;
        _scroll.Enabled = max > 0;
        if (_scroll.Value > max) _scroll.Value = max;
    }

    private int MaxScroll => Math.Max(0, _contentHeight - ClientSize.Height);
    private bool IsAtBottom() => _scroll.Value >= MaxScroll - 30;

    public void ScrollToBottom()
    {
        UpdateScroll();
        _scroll.Value = MaxScroll;
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        bool atBottom = IsAtBottom();
        base.OnResize(e);
        Relayout();
        UpdateScroll();
        if (atBottom) ScrollToBottom();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int v = _scroll.Value - Math.Sign(e.Delta) * 60;
        _scroll.Value = Math.Clamp(v, 0, MaxScroll);
        Invalidate();
    }

    // ===================== Рисование =====================

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _hits.Clear();
        Relayout();

        if (_items.Count == 0 && EmptyText.Length > 0)
        {
            TextRenderer.DrawText(g, EmptyText, Theme.Base, new Rectangle(0, 0, ClientSize.Width - _scroll.Width, ClientSize.Height),
                Theme.TextDim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }

        int off = _scroll.Value;
        for (int i = 0; i < _items.Count; i++)
        {
            var r = _layout[i];
            r.Offset(0, -off);
            if (r.Bottom < 0 || r.Top > ClientSize.Height) continue;
            var m = _items[i];
            switch (m.Kind)
            {
                case MsgKind.System: DrawSystem(g, m, r); break;
                case MsgKind.File: DrawFile(g, m, r); break;
                default: DrawText(g, m, r, StartsGroup(i)); break;
            }
        }
    }

    private void DrawText(Graphics g, ChatMessage m, Rectangle r, bool head)
    {
        int y = r.Y;
        if (head)
        {
            var name = SenderName(m);
            var nameColor = m.Outgoing ? Theme.Accent : Theme.InApp;
            var nameSize = TextRenderer.MeasureText(name, Theme.Name);
            TextRenderer.DrawText(g, name, Theme.Name, new Point(r.X - 4, y), nameColor, TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, m.Time.ToString(m.Time.Date == DateTime.Today ? "HH:mm" : "dd.MM HH:mm"), Theme.Small,
                new Point(r.X + nameSize.Width - 4, y + S(3)), Theme.TextDim);
            y += S(22);
        }

        var textRect = new Rectangle(r.X, y, r.Width, r.Bottom - y);
        var color = m.State == MsgState.Failed ? Color.FromArgb(230, 140, 140) : m.State == MsgState.Sending ? Theme.TextDim : Theme.TextMain;
        TextRenderer.DrawText(g, m.Text, Theme.Message, textRect, color,
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

        if (m.Outgoing)
        {
            string mark = m.State switch { MsgState.Sending => "…", MsgState.Delivered => "✓", MsgState.Failed => "⚠ не доставлено — повторить", _ => "" };
            if (mark.Length > 0)
            {
                var sz = TextRenderer.MeasureText(mark, Theme.Small);
                var mr = new Rectangle(r.Right - sz.Width, r.Y + (head ? 3 : 0), sz.Width, sz.Height);
                TextRenderer.DrawText(g, mark, Theme.Small, mr, m.State == MsgState.Failed ? Theme.Red : Theme.TextDim);
                if (m.State == MsgState.Failed) _hits.Add((mr, () => ResendRequested?.Invoke(m)));
            }
        }
    }

    private void DrawSystem(Graphics g, ChatMessage m, Rectangle r)
    {
        var text = $"{m.Text}  ·  {m.Time:HH:mm}";
        TextRenderer.DrawText(g, text, Theme.Small, r, Theme.TextDim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    private void DrawFile(Graphics g, ChatMessage m, Rectangle r)
    {
        var job = m.File!;
        TextRenderer.DrawText(g, (job.Outgoing ? "Вы → файл" : $"{SenderName(m)} → файл") + $"   {m.Time:HH:mm}", Theme.Small,
            new Point(r.X - 2, r.Y), Theme.TextDim);

        var card = new Rectangle(r.X, r.Y + S(20), Math.Min(CardW, r.Width), CardH);
        using (var path = Rounded(card, 8))
        using (var b = new SolidBrush(Theme.BgCard))
            g.FillPath(b, path);

        TextRenderer.DrawText(g, "📄", Theme.Title, new Rectangle(card.X + S(10), card.Y + S(10), S(36), S(36)), Theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, job.Name, Theme.Name, new Rectangle(card.X + S(52), card.Y + S(10), card.Width - S(62), S(22)), Theme.TextMain,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var (status, statusColor) = FileStatus(job);
        TextRenderer.DrawText(g, status, Theme.Small, new Rectangle(card.X + S(52), card.Y + S(32), card.Width - S(62), S(18)), statusColor,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // прогресс
        if (job.State == FileState.Transferring || job.State == FileState.Done)
        {
            var bar = new Rectangle(card.X + S(52), card.Y + S(54), card.Width - S(66), S(5));
            using var bg = new SolidBrush(Theme.Grey);
            using var fg = new SolidBrush(job.State == FileState.Done ? Theme.InApp : Theme.Accent);
            g.FillRectangle(bg, bar);
            g.FillRectangle(fg, bar.X, bar.Y, (int)(bar.Width * job.Progress), bar.Height);
        }

        // кнопки
        int bx = card.X + S(52), by = card.Y + S(64);
        void Btn(string text, Color color, string action)
        {
            var sz = TextRenderer.MeasureText(text, Theme.Small);
            var br = new Rectangle(bx, by, sz.Width + S(18), S(22));
            using (var path = Rounded(br, 4))
            using (var b = new SolidBrush(color))
                g.FillPath(b, path);
            TextRenderer.DrawText(g, text, Theme.Small, br, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _hits.Add((br, () => FileAction?.Invoke(job, action)));
            bx += br.Width + S(8);
        }

        switch (job.State)
        {
            case FileState.Incoming:
                Btn("Принять", Theme.Green, "accept");
                Btn("Отклонить", Theme.Grey, "decline");
                break;
            case FileState.WaitingAccept:
            case FileState.Transferring:
                Btn("Отменить", Theme.Grey, "cancel");
                break;
            case FileState.Done when job.LocalPath != null:
                Btn("Открыть", Theme.Green, "open");
                Btn("Показать в папке", Theme.Grey, "folder");
                break;
        }
    }

    private static (string, Color) FileStatus(FileJob j) => j.State switch
    {
        FileState.Incoming => ($"{Theme.FormatSize(j.Size)} · хочет отправить вам файл", Theme.Accent),
        FileState.WaitingAccept => ($"{Theme.FormatSize(j.Size)} · ждём, пока собеседник примет", Theme.TextDim),
        FileState.Transferring => ($"{Theme.FormatSize(j.Transferred)} из {Theme.FormatSize(j.Size)} · {Theme.FormatSize((long)j.BytesPerSecond)}/с", Theme.TextMain),
        FileState.Done => ($"{Theme.FormatSize(j.Size)} · {(j.Outgoing ? "отправлен" : "сохранён")}", Theme.InApp),
        FileState.Declined => ($"{Theme.FormatSize(j.Size)} · отклонён", Theme.TextDim),
        FileState.Canceled => (j.Error ?? "Передача отменена", Theme.TextDim),
        _ => (j.Error ?? "Ошибка передачи", Theme.Red)
    };

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ===================== Мышь =====================

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _hits.Any(h => h.Rect.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        Focus();
        if (e.Button != MouseButtons.Left) return;
        foreach (var h in _hits.ToList())
            if (h.Rect.Contains(e.Location)) { h.Act(); return; }
    }

    private ChatMessage? MessageAt(Point p)
    {
        int y = p.Y + _scroll.Value;
        for (int i = 0; i < _layout.Count; i++)
            if (y >= _layout[i].Top - GroupGap && y < _layout[i].Bottom) return _items[i];
        return null;
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = Menus.Dark();
        ChatMessage? target = null;
        var copy = menu.Items.Add("Копировать текст", null, (_, _) =>
        {
            if (target != null && !string.IsNullOrEmpty(target.Text)) Clipboard.SetText(target.Text);
        });
        menu.Opening += (_, e) =>
        {
            target = MessageAt(PointToClient(Cursor.Position));
            copy.Enabled = target is { Kind: MsgKind.Text };
            if (target == null) e.Cancel = true;
        };
        return menu;
    }
}
