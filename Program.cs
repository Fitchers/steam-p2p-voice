using Steamworks;
using Velopack;

namespace SteamCall;

internal static class Program
{
    public const uint AppId = 480; // Spacewar — тестовое приложение Valve

    private const string InstanceMutex = "SteamCall.SingleInstance.{6E0B7C51}";
    private const string ShowEventName = "SteamCall.ShowWindow.{6E0B7C51}";

    [STAThread]
    private static void Main(string[] args)
    {
        // Velopack должен отработать первым: установка, удаление, применение скачанного обновления
        VelopackApp.Build()
            .SetAutoApplyOnStartup(true)
            .Run();

        ApplicationConfiguration.Initialize();

        // --selftest <файл>: проверка звука/экрана/звуков без Steam
        var st = Array.IndexOf(args, "--selftest");
        if (st >= 0 && st + 1 < args.Length) { SelfTest.Run(args[st + 1]); return; }
        var sv = Array.IndexOf(args, "--selftest-vad");
        if (sv >= 0 && sv + 2 < args.Length) { SelfTest.RunVad(args[sv + 1], args[sv + 2]); return; }

        // --demo: интерфейс с тестовыми данными, без Steam
        var demo = args.Contains("--demo");

        // Одна копия: повторный запуск просто показывает окно уже работающей (например, из трея)
        using var mutex = new Mutex(true, InstanceMutex, out bool firstInstance);
        if (!firstInstance && !demo)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            return;
        }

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
                    "Запустите клиент Steam, войдите в аккаунт и откройте SteamTalk снова.\n\n" +
                    $"Подробности: {e.Message}",
                    "SteamTalk", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }

        try
        {
            var form = new MainForm(demo);
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var listener = new Thread(() =>
            {
                while (showEvent.WaitOne())
                {
                    if (form.IsDisposed) break;
                    try { form.BeginInvoke(form.ShowFromTray); } catch { break; }
                }
            }) { IsBackground = true };
            listener.Start();

            Application.Run(form);
        }
        finally
        {
            if (!demo) SteamClient.Shutdown();
        }
    }
}
