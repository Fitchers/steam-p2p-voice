using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Steamworks;

namespace SteamCall.Net;

/// <summary>
/// Транспорт поверх Steam P2P (ISteamNetworking, ретрансляция через Steam при необходимости).
/// Отдельный сетевой поток читает все каналы и раскладывает пакеты:
///  • голос, данные экрана и файлов — обработчикам прямо в сетевом потоке (быстро, без UI);
///  • всё остальное (сигнализация, чат, присутствие) — в очередь, которую UI разбирает через Dispatch().
/// </summary>
internal sealed class Transport : IDisposable
{
    public event Action<SteamId, byte[]>? VoiceReceived;      // сетевой поток
    public event Action<SteamId, byte[]>? StreamAudioReceived; // сетевой поток
    public event Action<SteamId, byte[]>? ScreenDataReceived; // сетевой поток
    public event Action<SteamId, byte[]>? FileDataReceived;   // сетевой поток
    public event Action<SteamId, byte[]>? CameraDataReceived; // сетевой поток
    public event Action<SteamId, PacketReader>? ControlReceived; // UI-поток (из Dispatch)
    public event Action<SteamId>? ConnectionFailed;           // UI-поток

    private readonly ConcurrentQueue<(SteamId From, byte[] Data)> _control = new();
    private readonly ConcurrentDictionary<ulong, long> _lastSeen = new();
    private readonly Thread _thread;
    private volatile bool _running = true;

    public Transport()
    {
        // Принимаем P2P только от друзей — чтобы посторонние не могли звонить и слать файлы
        SteamNetworking.OnP2PSessionRequest = id =>
        {
            if (new Friend(id).IsFriend) SteamNetworking.AcceptP2PSessionWithUser(id);
        };
        SteamNetworking.OnP2PConnectionFailed = (id, _) => ConnectionFailed?.Invoke(id);

        timeBeginPeriod(1); // точные короткие Sleep во всех потоках программы
        _thread = new Thread(Loop) { IsBackground = true, Name = "SteamCall net", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Когда от пользователя последний раз приходил любой пакет.</summary>
    public DateTime LastSeen(SteamId id) =>
        _lastSeen.TryGetValue(id.Value, out var t) ? new DateTime(t) : DateTime.MinValue;

    public bool SeenWithin(SteamId id, TimeSpan span) => DateTime.Now - LastSeen(id) < span;

    public bool Send(SteamId to, byte[] data, P2PSend mode, int channel = Proto.ChMain)
    {
        if (!to.IsValid) return false;
        return SteamNetworking.SendP2PPacket(to, data, data.Length, channel, mode);
    }

    public bool Send(SteamId to, PacketWriter pkt, P2PSend mode = P2PSend.Reliable, int channel = Proto.ChMain) =>
        Send(to, pkt.ToArray(), mode, channel);

    /// <summary>Разобрать накопленные служебные пакеты (вызывать из UI-потока).</summary>
    public void Dispatch()
    {
        while (_control.TryDequeue(out var c))
        {
            try { ControlReceived?.Invoke(c.From, new PacketReader(c.Data)); }
            catch { /* битый пакет не должен ронять UI */ }
        }
    }

    private void Loop()
    {
        while (_running)
        {
            try
            {
                Pump(Proto.ChMain);
                Pump(Proto.ChScreen);
                Pump(Proto.ChFile);
                Pump(Proto.ChCamera);
            }
            catch { }
            Thread.Sleep(2);
        }
    }

    private void Pump(int channel)
    {
        for (int i = 0; i < 256 && SteamNetworking.IsP2PPacketAvailable(channel); i++)
        {
            var pkt = SteamNetworking.ReadP2PPacket(channel);
            if (pkt is not { } p || p.Data == null || p.Data.Length == 0) continue;

            _lastSeen[p.SteamId.Value] = DateTime.Now.Ticks;

            try
            {
                switch (channel)
                {
                    case Proto.ChScreen: ScreenDataReceived?.Invoke(p.SteamId, p.Data); break;
                    case Proto.ChFile: FileDataReceived?.Invoke(p.SteamId, p.Data); break;
                    case Proto.ChCamera: CameraDataReceived?.Invoke(p.SteamId, p.Data); break;
                    default:
                        if (p.Data[0] == Proto.Voice) VoiceReceived?.Invoke(p.SteamId, p.Data);
                        else if (p.Data[0] == Proto.ScreenAudio) StreamAudioReceived?.Invoke(p.SteamId, p.Data);
                        else if (p.Data[0] != Proto.LegacyVoice) _control.Enqueue((p.SteamId, p.Data));
                        break;
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(500);
        timeEndPeriod(1);
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
}
