using System.Diagnostics;
using Microsoft.Win32;
using Steamworks;
using SteamCall.UI;

namespace SteamCall;

/// <summary>
/// Подключение к Steam с автозапуском: если Steam выключен — находим его (реестр), запускаем свёрнутым
/// и ждём, пока он загрузится и войдёт в аккаунт, пробуя подключиться каждые 2 секунды.
/// </summary>
internal static class SteamStarter
{
    /// <returns>true — подключились к Steam; false — пользователь отменил или Steam не найден.</returns>
    public static bool Connect(uint appId)
    {
        if (TryInit(appId)) return true;

        bool running = IsSteamRunning();
        if (!running)
        {
            var exe = FindSteamExe();
            if (exe == null)
            {
                MessageBox.Show("Steam не найден на этом компьютере.\n\nУстановите Steam с store.steampowered.com, войдите в аккаунт и откройте SteamTalk снова.",
                    "SteamTalk", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            try
            {
                Process.Start(new ProcessStartInfo(exe, "-silent") { UseShellExecute = true });
            }
            catch (Exception e)
            {
                MessageBox.Show($"Не удалось запустить Steam: {e.Message}\n\nЗапустите его вручную и откройте SteamTalk снова.",
                    "SteamTalk", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        using var form = new WaitForm(appId, launched: !running);
        Application.Run(form);
        return form.Connected;
    }

    private static bool TryInit(uint appId)
    {
        try
        {
            SteamClient.Init(appId, asyncCallbacks: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSteamRunning() => Process.GetProcessesByName("steam").Length > 0;

    /// <summary>Путь к steam.exe из реестра (Steam может стоять на любом диске).</summary>
    private static string? FindSteamExe()
    {
        string? Check(string? path) =>
            !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? Path.GetFullPath(path) : null;

        try
        {
            using var cu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (Check(cu?.GetValue("SteamExe") as string) is { } a) return a;
            if (cu?.GetValue("SteamPath") is string sp && Check(Path.Combine(sp, "steam.exe")) is { } b) return b;

            foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Valve\Steam", @"SOFTWARE\Valve\Steam" })
            {
                using var lm = Registry.LocalMachine.OpenSubKey(key);
                if (lm?.GetValue("InstallPath") is string ip && Check(Path.Combine(ip, "steam.exe")) is { } c) return c;
            }
        }
        catch { }

        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return Check(Path.Combine(pf86, "Steam", "steam.exe"));
    }

    /// <summary>Окно «Запускаем Steam…» с повторными попытками подключения.</summary>
    private sealed class WaitForm : Form
    {
        private readonly uint _appId;
        private readonly Label _title = new();
        private readonly Label _hint = new();
        private readonly ProgressBar _progress = new();
        private readonly Button _cancel = new();
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
        private readonly DateTime _started = DateTime.Now;

        public bool Connected { get; private set; }

        public WaitForm(uint appId, bool launched)
        {
            _appId = appId;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "SteamTalk";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(420, 150);
            BackColor = Theme.BgDark;
            ForeColor = Theme.TextMain;
            Font = Theme.Base;
            try { Icon = AppIcon.Get(32); } catch { }

            _title.SetBounds(20, 18, 380, 26);
            _title.Font = Theme.Name;
            _title.Text = launched ? "Запускаем Steam…" : "Ждём Steam…";
            _hint.SetBounds(20, 46, 380, 36);
            _hint.ForeColor = Theme.TextDim;
            _hint.Font = Theme.Small;
            _hint.Text = "Как только Steam загрузится и войдёт в аккаунт, SteamTalk откроется сам.";
            _progress.SetBounds(20, 86, 380, 10);
            _progress.Style = ProgressBarStyle.Marquee;
            _progress.MarqueeAnimationSpeed = 25;
            Theme.StyleButton(_cancel, Theme.Grey);
            _cancel.SetBounds(300, 106, 100, 32);
            _cancel.Text = "Отмена";
            _cancel.Click += (_, _) => Close();
            Controls.AddRange([_title, _hint, _progress, _cancel]);

            _timer.Tick += (_, _) => Attempt();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _timer.Start();
        }

        private void Attempt()
        {
            if (TryInit(_appId))
            {
                Connected = true;
                _timer.Stop();
                Close();
                return;
            }

            var waited = DateTime.Now - _started;
            if (!IsSteamRunning() && waited.TotalSeconds > 10)
            {
                _title.Text = "Steam закрылся";
                _hint.Text = "Запустите Steam вручную — SteamTalk подключится, как только он войдёт в аккаунт.";
            }
            else if (waited.TotalSeconds > 25)
            {
                _title.Text = "Steam запущен, ждём входа в аккаунт…";
                _hint.Text = "Если Steam просит логин или обновляется — завершите это в окне Steam. Ждём уже " +
                             $"{(int)waited.TotalSeconds} с.";
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }
}
