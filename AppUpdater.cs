using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace SteamCall;

/// <summary>
/// Автообновление через Velopack из GitHub Releases.
/// Проверяет обновления, тихо скачивает их в фоне и сообщает, что можно перезапуститься.
/// Если не перезапускаться — Velopack сам применит скачанное обновление при следующем запуске.
/// </summary>
internal sealed class AppUpdater
{
    public const string RepoUrl = "https://github.com/Fitchers/steam-p2p-voice";

    private readonly UpdateManager? _mgr;
    private VelopackAsset? _ready;
    private bool _busy;

    public AppUpdater()
    {
        try { _mgr = new UpdateManager(new GithubSource(RepoUrl, null, false)); }
        catch { _mgr = null; }
    }

    /// <summary>Программа установлена через Setup.exe (а не запущена из папки сборки).</summary>
    public bool IsInstalled => _mgr?.IsInstalled == true;

    public string Version =>
        IsInstalled
            ? _mgr!.CurrentVersion!.ToString()
            : Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "dev";

    /// <summary>Версия, которая уже скачана и ждёт перезапуска.</summary>
    public string? ReadyVersion => _ready?.Version.ToString();

    /// <summary>Проверить и скачать обновление. Возвращает версию, если оно готово к установке.</summary>
    public async Task<string?> CheckAndDownloadAsync()
    {
        if (!IsInstalled || _busy) return ReadyVersion;
        _busy = true;
        try
        {
            if (_ready == null && _mgr!.UpdatePendingRestart is { } pending) _ready = pending;

            var info = await _mgr!.CheckForUpdatesAsync();
            if (info == null) return ReadyVersion;

            if (_ready == null || info.TargetFullRelease.Version > _ready.Version)
            {
                await _mgr.DownloadUpdatesAsync(info);
                _ready = info.TargetFullRelease;
            }
            return ReadyVersion;
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Запланировать установку после выхода из программы и перезапуск.
    /// После вызова нужно закрыть приложение (Application.Exit), чтобы корректно отключиться от Steam.
    /// </summary>
    public bool ScheduleRestart()
    {
        if (_mgr == null || _ready == null) return false;
        _mgr.WaitExitThenApplyUpdates(_ready, silent: true, restart: true);
        return true;
    }
}
