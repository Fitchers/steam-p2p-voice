namespace SteamCall.UI;

/// <summary>Иконка приложения нужного размера (из вшитого Assets/icon.ico) — чёткая и в трее, и в заголовке.</summary>
internal static class AppIcon
{
    public static Icon Get(int size)
    {
        using var s = typeof(AppIcon).Assembly.GetManifestResourceStream("SteamCall.icon.ico");
        if (s == null) return SystemIcons.Application;
        return new Icon(s, new Size(size, size));
    }
}
