using System.Text.Json;

namespace SteamCall;

/// <summary>Настройки пользователя: %AppData%\SteamCall\settings.json</summary>
internal sealed class Settings
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamCall");

    private static string FilePath => Path.Combine(DataDir, "settings.json");

    /// <summary>Избранные друзья (SteamID64) — всегда вверху списка.</summary>
    public HashSet<ulong> Favorites { get; set; } = new();

    public bool SoundsEnabled { get; set; } = true;

    /// <summary>Шумоподавление RNNoise.</summary>
    public bool NoiseSuppression { get; set; } = true;

    /// <summary>Шумовой гейт (не отправлять тишину и фоновый шум).</summary>
    public bool NoiseGate { get; set; } = true;

    /// <summary>Транслировать звук компьютера вместе с экраном.</summary>
    public bool ShareAudio { get; set; } = true;

    /// <summary>Громкость каждого собеседника, % (по умолчанию 100).</summary>
    public Dictionary<ulong, int> PeerVolumes { get; set; } = new();

    /// <summary>Последняя выбранная камера.</summary>
    public string? CameraName { get; set; }

    /// <summary>Громкость звука трансляции, %.</summary>
    public int StreamVolume { get; set; } = 100;

    public int PeerVolume(ulong id) => PeerVolumes.TryGetValue(id, out var v) ? v : 100;

    /// <summary>Текущий звонок — чтобы вернуться в него после перезапуска/падения программы (2 минуты).</summary>
    public ulong ActiveCallPeer { get; set; }
    public uint ActiveCallSession { get; set; }
    public DateTime ActiveCallAlive { get; set; }
    public DateTime ActiveCallStarted { get; set; }

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public bool IsFavorite(ulong id) => Favorites.Contains(id);

    public void ToggleFavorite(ulong id)
    {
        if (!Favorites.Remove(id)) Favorites.Add(id);
        Save();
    }
}
