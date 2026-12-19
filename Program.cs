using Steamworks;
using Velopack;

namespace SteamCall;

internal static class Program
{
    public const uint AppId = 480; // Spacewar — тестовое приложение Valve

    [STAThread]
    private static void Main(string[] args)
    {
        // Velopack должен отработать первым: установка, удаление, применение скачанного обновления
        VelopackApp.Build()
            .SetAutoApplyOnStartup(true)
            .Run();

        ApplicationConfiguration.Initialize();

        // --demo: показать интерфейс без Steam (для проверки внешнего вида)
        var demo = args.Contains("--demo");

        // При запуске сначала ставим свежую версию, если она вышла
        if (!demo && StartupUpdate.Run()) return;

        if (!demo)
        {
            try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "steam_appid.txt"), AppId.ToString()); } catch { }

            try
            {
                SteamClient.Init(AppId, asyncCallbacks: false);
            }
            catch (Exception e)
            {
                MessageBox.Show(
                    "Не удалось подключиться к Steam.\n\n" +
                    "Запустите клиент Steam, войдите в аккаунт и откройте SteamCall снова.\n\n" +
                    $"Подробности: {e.Message}",
                    "SteamCall", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }

        try
        {
            Application.Run(new MainForm(demo));
        }
        finally
        {
            if (!demo) SteamClient.Shutdown();
        }
    }
}
