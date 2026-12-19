using Velopack;
using Velopack.Sources;

namespace SteamCall;

/// <summary>
/// Обновление при запуске: до открытия главного окна проверяем GitHub Releases.
/// Есть новая версия — показываем окошко с прогрессом, ставим её и перезапускаемся.
/// Нет обновления / нет сети / не установлено через Setup — сразу продолжаем обычный запуск.
/// </summary>
internal static class StartupUpdate
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <returns>true — обновление ставится и программа будет перезапущена (дальше запускать не нужно).</returns>
    public static bool Run()
    {
        UpdateManager mgr;
        UpdateInfo? info;
        try
        {
            mgr = new UpdateManager(new GithubSource(AppUpdater.RepoUrl, null, false));
            if (!mgr.IsInstalled) return false;

            var check = Task.Run(mgr.CheckForUpdatesAsync);
            if (!check.Wait(CheckTimeout)) return false; // GitHub долго отвечает — не задерживаем запуск
            info = check.Result;
            if (info == null) return false;
        }
        catch
        {
            return false;
        }

        using var form = new UpdateForm(mgr, info);
        Application.Run(form);
        return form.Restarting;
    }

    private sealed class UpdateForm : Form
    {
        private readonly UpdateManager _mgr;
        private readonly UpdateInfo _info;
        private readonly ProgressBar _progress = new();
        private readonly Label _label = new();

        public bool Restarting { get; private set; }

        public UpdateForm(UpdateManager mgr, UpdateInfo info)
        {
            _mgr = mgr;
            _info = info;

            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "SteamTalk";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(380, 110);
            BackColor = Color.FromArgb(23, 26, 33);
            ForeColor = Color.FromArgb(225, 228, 230);
            Font = new Font("Segoe UI", 10f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            _label.SetBounds(20, 20, 340, 26);
            _label.Text = $"Обновление SteamTalk до v{info.TargetFullRelease.Version}…";
            _progress.SetBounds(20, 58, 340, 18);
            _progress.Style = ProgressBarStyle.Continuous;
            Controls.AddRange([_label, _progress]);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                await _mgr.DownloadUpdatesAsync(_info, p =>
                {
                    if (IsHandleCreated) BeginInvoke(() => _progress.Value = Math.Clamp(p, 0, 100));
                });

                _label.Text = "Установка и перезапуск…";
                _progress.Value = 100;
                Restarting = true;
                _mgr.ApplyUpdatesAndRestart(_info.TargetFullRelease); // процесс завершится здесь
            }
            catch
            {
                // Не вышло (сеть оборвалась и т.п.) — запускаем текущую версию, попробуем в следующий раз
                Restarting = false;
            }
            Close();
        }
    }
}
