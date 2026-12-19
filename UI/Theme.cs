namespace SteamCall.UI;

/// <summary>Палитра и шрифты в стиле Steam.</summary>
internal static class Theme
{
    public static readonly Color BgDark = Color.FromArgb(23, 26, 33);
    public static readonly Color Bg = Color.FromArgb(27, 40, 56);
    public static readonly Color BgChat = Color.FromArgb(32, 37, 46);
    public static readonly Color BgInput = Color.FromArgb(42, 56, 74);
    public static readonly Color BgSelected = Color.FromArgb(46, 78, 104);
    public static readonly Color BgHover = Color.FromArgb(34, 52, 71);
    public static readonly Color BgCard = Color.FromArgb(44, 51, 63);
    public static readonly Color Accent = Color.FromArgb(102, 192, 244);
    public static readonly Color TextMain = Color.FromArgb(225, 228, 230);
    public static readonly Color TextDim = Color.FromArgb(128, 140, 152);
    public static readonly Color InApp = Color.FromArgb(164, 208, 7);
    public static readonly Color Away = Color.FromArgb(214, 178, 82);
    public static readonly Color Green = Color.FromArgb(76, 154, 42);
    public static readonly Color Red = Color.FromArgb(196, 58, 58);
    public static readonly Color Grey = Color.FromArgb(61, 72, 88);
    public static readonly Color Gold = Color.FromArgb(240, 192, 64);

    public static readonly Font Base = new("Segoe UI", 9.75f);
    public static readonly Font Name = new("Segoe UI Semibold", 10.5f);
    public static readonly Font Small = new("Segoe UI", 8.75f);
    public static readonly Font Title = new("Segoe UI Semibold", 13f);
    public static readonly Font Button = new("Segoe UI Semibold", 9.75f);
    public static readonly Font Message = new("Segoe UI", 10.25f);

    public static void StyleButton(Button b, Color color)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.BackColor = color;
        b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(color, 0.15f);
        b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(color, 0.1f);
        b.ForeColor = Color.White;
        b.Font = Button;
        b.Cursor = Cursors.Hand;
        b.UseVisualStyleBackColor = false;
        b.TextAlign = ContentAlignment.MiddleCenter;
    }

    public static void Recolor(Button b, Color color)
    {
        b.BackColor = color;
        b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(color, 0.15f);
        b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(color, 0.1f);
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} КБ",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} МБ",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} ГБ"
    };
}

internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColors()) { }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.TextMain : Theme.TextDim;
        base.OnRenderItemText(e);
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected => Theme.BgSelected;
        public override Color MenuItemBorder => Theme.BgSelected;
        public override Color MenuBorder => Theme.Grey;
        public override Color ToolStripDropDownBackground => Theme.BgDark;
        public override Color ImageMarginGradientBegin => Theme.BgDark;
        public override Color ImageMarginGradientMiddle => Theme.BgDark;
        public override Color ImageMarginGradientEnd => Theme.BgDark;
        public override Color SeparatorDark => Theme.Grey;
    }
}

internal static class Menus
{
    public static ContextMenuStrip Dark() => new()
    {
        ShowImageMargin = false,
        BackColor = Theme.BgDark,
        ForeColor = Theme.TextMain,
        Renderer = new DarkMenuRenderer(),
        Font = Theme.Base
    };
}
