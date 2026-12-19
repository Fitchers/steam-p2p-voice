using System.Collections.Concurrent;
using Steamworks;
using SteamCall.Net;

namespace SteamCall.Sharing;

/// <summary>
/// Показ своего экрана собеседнику. Отдельный поток: снимок → изменения → отправка.
/// Не больше двух неподтверждённых пакетов в пути — скорость сама подстраивается под сеть,
/// а голос не застревает за картинкой.
/// </summary>
internal sealed class ScreenSender : IDisposable
{
    private const int MaxFps = 15;
    private const int Window = 2;

    private readonly Transport _net;
    private readonly SteamId _peer;
    private readonly Rectangle _bounds;
    private readonly SemaphoreSlim _window = new(Window, Window);
    private readonly Thread _thread;
    private volatile bool _running = true;

    public event Action<string>? Error;

    public ScreenSender(Transport net, SteamId peer, Rectangle bounds)
    {
        _net = net;
        _peer = peer;
        _bounds = bounds;
        _thread = new Thread(Run) { IsBackground = true, Name = "SteamCall screen send", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Номер кадра в подтверждении, означающий «пришли полный кадр» (зритель только что открылся).</summary>
    public const uint KeyframeRequest = uint.MaxValue;

    private volatile bool _needKeyframe;

    public void OnAck(uint frame)
    {
        if (frame == KeyframeRequest) { _needKeyframe = true; return; }
        try { _window.Release(); } catch (SemaphoreFullException) { }
    }

    private void Run()
    {
        try
        {
            using var enc = new ScreenEncoder(_bounds);
            _net.Send(_peer, new PacketWriter(Proto.ScreenStart).U16((ushort)enc.Width).U16((ushort)enc.Height));

            uint frameId = 0;
            _needKeyframe = true;
            var interval = TimeSpan.FromMilliseconds(1000.0 / MaxFps);

            while (_running)
            {
                var started = DateTime.Now;
                List<byte[]> chunks;
                try
                {
                    bool key = _needKeyframe;
                    _needKeyframe = false;
                    chunks = enc.EncodeFrame(++frameId, key, out _);
                }
                catch
                {
                    // экран заблокирован / окно UAC — пропускаем кадр
                    Thread.Sleep(500);
                    continue;
                }

                foreach (var c in chunks)
                {
                    // ждём подтверждений; если их нет 3 с (потерялись при переподключении) — сбрасываем окно
                    int waited = 0;
                    while (_running && !_window.Wait(500))
                    {
                        if ((waited += 500) < 3000) continue;
                        try { _window.Release(Window); } catch (SemaphoreFullException) { }
                        _needKeyframe = true;
                        waited = 0;
                    }
                    if (!_running) break;
                    _net.Send(_peer, c, P2PSend.Reliable, Proto.ChScreen);
                }

                var left = interval - (DateTime.Now - started);
                if (left > TimeSpan.Zero) Thread.Sleep(left);
            }
        }
        catch (Exception e)
        {
            Error?.Invoke("Демонстрация экрана остановлена: " + e.Message);
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _window.Release(); } catch { }
        _thread.Join(1500);
        _net.Send(_peer, new PacketWriter(Proto.ScreenStop));
    }
}

/// <summary>Приём экрана собеседника: декодирование в отдельном потоке, подтверждение каждого пакета.</summary>
internal sealed class ScreenReceiver : IDisposable
{
    private readonly Transport _net;
    private readonly BlockingCollection<byte[]> _queue = new(64);
    private readonly Thread _thread;
    private volatile bool _running = true;
    private SteamId _peer;

    public ScreenDecoder Decoder { get; } = new();
    public volatile bool Active;
    public event Action? FrameReady; // поток декодирования

    public ScreenReceiver(Transport net)
    {
        _net = net;
        _thread = new Thread(Run) { IsBackground = true, Name = "SteamCall screen recv" };
        _thread.Start();
    }

    public void Start(SteamId peer, int w, int h)
    {
        _peer = peer;
        Decoder.Reset(w, h);
        Active = true;
        // Плитки могли прийти раньше ScreenStart (другой канал) и быть пропущены — просим полный кадр
        _net.Send(peer, new PacketWriter(Proto.ScreenAck).U32(ScreenSender.KeyframeRequest).U16(0), P2PSend.Reliable, Proto.ChScreen);
    }

    public void Stop() => Active = false;

    /// <summary>Пакет плиток (сетевой поток).</summary>
    public void OnChunk(SteamId from, byte[] data)
    {
        if (Active && from == _peer && _queue.TryAdd(data)) return;

        // Не можем принять (ещё не начали / очередь полна) — всё равно подтверждаем, чтобы отправитель не встал
        if (data.Length >= 7)
        {
            var r = new PacketReader(data);
            _net.Send(from, new PacketWriter(Proto.ScreenAck).U32(r.U32()).U16(r.U16()), P2PSend.Reliable, Proto.ChScreen);
        }
    }

    private void Run()
    {
        foreach (var pkt in _queue.GetConsumingEnumerable())
        {
            if (!_running) break;
            try
            {
                Decoder.Apply(pkt, out var frame, out var chunk, out var last);
                _net.Send(_peer, new PacketWriter(Proto.ScreenAck).U32(frame).U16(chunk), P2PSend.Reliable, Proto.ChScreen);
                if (last) FrameReady?.Invoke();
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _running = false;
        _queue.CompleteAdding();
        _thread.Join(500);
        Decoder.Dispose();
    }
}
