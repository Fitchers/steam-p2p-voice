using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.Wave;
using Steamworks;

namespace SteamCall;

public enum CallState { Idle, Calling, Ringing, InCall }

/// <summary>
/// Логика звонка: сигнализация и голос поверх Steam P2P (AppID 480).
/// Голос — встроенный кодек Steam (SteamUser.VoiceRecord / ReadVoiceData / DecompressVoice).
///
/// Потоки:
///  • аудиопоток (каждые ~5 мс) — снимает голос с микрофона, отправляет его,
///    читает все входящие пакеты и сразу декодирует голос в буфер воспроизведения;
///  • UI-поток (Tick по таймеру окна) — обрабатывает служебные пакеты (вызов, ответ, сброс)
///    и меняет состояние, чтобы события StateChanged/Notice приходили в UI-поток.
/// </summary>
internal sealed class CallManager : IDisposable
{
    private const int Channel = 0;
    private const byte PktCall = 1, PktAccept = 2, PktDecline = 3, PktHangup = 4, PktVoice = 5, PktPing = 6;

    private const int JitterTargetMs = 80;  // запас перед воспроизведением
    private const int JitterMaxMs = 250;    // больше — догоняем, чтобы не росла задержка

    private volatile int _state = (int)CallState.Idle;
    private long _peerId;
    private volatile bool _muted;
    private long _lastPeerPacketTicks;
    private long _lastVoiceInTicks;
    private long _lastVoiceOutTicks;

    public CallState State => (CallState)_state;
    public SteamId Peer => (ulong)Interlocked.Read(ref _peerId);
    public bool Muted { get => _muted; set => _muted = value; }
    public DateTime CallStarted { get; private set; }
    public DateTime LastVoiceIn => new(Interlocked.Read(ref _lastVoiceInTicks));
    public DateTime LastVoiceOut => new(Interlocked.Read(ref _lastVoiceOutTicks));

    public event Action? StateChanged;
    public event Action<string>? Notice;

    private DateTime _lastPingSent;
    private readonly ConcurrentQueue<(SteamId From, byte Type)> _control = new();
    private readonly MemoryStream _voiceBuf = new();
    private readonly MemoryStream _pcmBuf = new();
    private readonly WaveOutEvent _waveOut;
    private readonly JitterBuffer _playback;
    private readonly Thread _audioThread;
    private volatile bool _running = true;

    public CallManager()
    {
        SteamNetworking.OnP2PSessionRequest = id => SteamNetworking.AcceptP2PSessionWithUser(id);
        SteamNetworking.OnP2PConnectionFailed = (id, err) =>
        {
            if (id != Peer || State == CallState.Idle) return;
            Notice?.Invoke($"Соединение с {NameOf(id)} оборвалось ({err})");
            Reset();
        };

        var rate = (int)SteamUser.OptimalSampleRate;
        SteamUser.SampleRate = (uint)rate;

        _playback = new JitterBuffer(new WaveFormat(rate, 16, 1), JitterTargetMs, JitterMaxMs);
        _waveOut = new WaveOutEvent { DesiredLatency = 90, NumberOfBuffers = 3 };
        _waveOut.Init(_playback);
        _waveOut.Play();

        timeBeginPeriod(1); // точный Thread.Sleep (иначе шаг ~15 мс)
        _audioThread = new Thread(AudioLoop) { IsBackground = true, Name = "SteamCall audio", Priority = ThreadPriority.AboveNormal };
        _audioThread.Start();
    }

    public float Volume
    {
        get => _waveOut.Volume;
        set => _waveOut.Volume = Math.Clamp(value, 0f, 1f);
    }

    // ===================== Аудиопоток =====================

    private void AudioLoop()
    {
        while (_running)
        {
            try
            {
                PumpPackets();
                if (State == CallState.InCall) SendVoice();
            }
            catch
            {
                // единичный сбой не должен убивать поток
            }
            Thread.Sleep(5);
        }
    }

    private void PumpPackets()
    {
        while (SteamNetworking.IsP2PPacketAvailable(Channel))
        {
            var pkt = SteamNetworking.ReadP2PPacket(Channel);
            if (pkt is not { } p || p.Data == null || p.Data.Length == 0) continue;

            var type = p.Data[0];
            if (p.SteamId == Peer) Interlocked.Exchange(ref _lastPeerPacketTicks, DateTime.Now.Ticks);

            if (type == PktVoice)
            {
                if (p.SteamId == Peer && State == CallState.InCall) PlayVoice(p.Data);
            }
            else if (type != PktPing)
            {
                _control.Enqueue((p.SteamId, type));
            }
        }
    }

    private void SendVoice()
    {
        if (!SteamUser.HasVoiceData) return;

        _voiceBuf.SetLength(0);
        var len = SteamUser.ReadVoiceData(_voiceBuf); // читаем всегда, чтобы не копилось
        if (len <= 0 || _muted) return;

        // Unreliable, а не UnreliableNoDelay: NoDelay выбрасывает пакет,
        // если его нельзя отправить мгновенно, — это давало дыры в звуке
        Send(PktVoice, P2PSend.Unreliable, _voiceBuf.GetBuffer(), (int)_voiceBuf.Length);
        Interlocked.Exchange(ref _lastVoiceOutTicks, DateTime.Now.Ticks);
    }

    private void PlayVoice(byte[] packet)
    {
        using var input = new MemoryStream(packet, 1, packet.Length - 1, writable: false);
        _pcmBuf.SetLength(0);
        var pcmLen = SteamUser.DecompressVoice(input, packet.Length - 1, _pcmBuf);
        if (pcmLen <= 0) return;

        _playback.Add(_pcmBuf.GetBuffer(), 0, (int)_pcmBuf.Length);
        Interlocked.Exchange(ref _lastVoiceInTicks, DateTime.Now.Ticks);
    }

    // ===================== UI-поток =====================

    public void Tick()
    {
        while (_control.TryDequeue(out var c)) HandleControl(c.From, c.Type);
        Housekeeping();
    }

    public void Call(SteamId target)
    {
        if (State != CallState.Idle) return;
        if (target == SteamClient.SteamId) { Notice?.Invoke("Нельзя позвонить самому себе"); return; }

        SetPeer(target);
        TouchPeer();
        _lastPingSent = DateTime.Now;
        Send(PktCall, P2PSend.Reliable);
        SetState(CallState.Calling);
    }

    public void Accept()
    {
        if (State != CallState.Ringing) return;
        Send(PktAccept, P2PSend.Reliable);
        BeginCall();
    }

    public void Decline()
    {
        if (State != CallState.Ringing) return;
        Send(PktDecline, P2PSend.Reliable);
        Notice?.Invoke("Звонок отклонён");
        Reset();
    }

    public void Hangup()
    {
        if (State == CallState.Idle) return;
        Send(PktHangup, P2PSend.Reliable);
        Notice?.Invoke(State == CallState.Calling ? "Звонок отменён" : $"Звонок с {NameOf(Peer)} завершён");
        Reset();
    }

    private void HandleControl(SteamId from, byte type)
    {
        if (type == PktCall)
        {
            if (State == CallState.Idle)
            {
                SetPeer(from);
                TouchPeer();
                SetState(CallState.Ringing);
            }
            else if (from != Peer)
            {
                var busy = new[] { PktDecline }; // заняты
                SteamNetworking.SendP2PPacket(from, busy, busy.Length, Channel, P2PSend.Reliable);
            }
            else if (State == CallState.Calling)
            {
                // Позвонили друг другу одновременно — соединяем
                Send(PktAccept, P2PSend.Reliable);
                BeginCall();
            }
            return;
        }

        if (from != Peer) return;

        switch (type)
        {
            case PktAccept when State == CallState.Calling:
                BeginCall();
                break;
            case PktDecline when State == CallState.Calling:
                Notice?.Invoke($"{NameOf(from)} отклонил(а) звонок или уже разговаривает");
                Reset();
                break;
            case PktHangup when State != CallState.Idle:
                Notice?.Invoke(State == CallState.Ringing
                    ? $"{NameOf(from)} отменил(а) звонок"
                    : $"{NameOf(from)} завершил(а) звонок");
                Reset();
                break;
        }
    }

    private void BeginCall()
    {
        CallStarted = DateTime.Now;
        TouchPeer();
        _playback.Clear();
        SteamUser.VoiceRecord = true;
        SteamFriends.SetPlayedWith(Peer);
        Notice?.Invoke($"Разговор с {NameOf(Peer)} начат");
        SetState(CallState.InCall);
    }

    private void Reset()
    {
        SteamUser.VoiceRecord = false;
        var old = Peer;
        _state = (int)CallState.Idle; // сначала останавливаем аудиопоток
        SetPeer(default);
        _playback.Clear();
        if (old.IsValid) SteamNetworking.CloseP2PSessionWithUser(old);
        SetState(CallState.Idle);
    }

    private void Housekeeping()
    {
        if (State == CallState.Idle) return;
        var now = DateTime.Now;

        if ((now - _lastPingSent).TotalSeconds >= 2)
        {
            _lastPingSent = now;
            if (State == CallState.InCall) Send(PktPing, P2PSend.Unreliable);
            else if (State == CallState.Calling) Send(PktCall, P2PSend.Reliable);
        }

        var silent = now - new DateTime(Interlocked.Read(ref _lastPeerPacketTicks));
        var timeout = State == CallState.InCall ? 10 : 30;
        if (silent.TotalSeconds <= timeout) return;

        Notice?.Invoke(State switch
        {
            CallState.Calling => $"{NameOf(Peer)} не отвечает — у собеседника должен быть запущен SteamCall",
            CallState.Ringing => "Пропущенный звонок",
            _ => $"Связь с {NameOf(Peer)} потеряна"
        });
        Send(PktHangup, P2PSend.Reliable);
        Reset();
    }

    // ===================== Утилиты =====================

    private void SetState(CallState s)
    {
        _state = (int)s;
        StateChanged?.Invoke();
    }

    private void SetPeer(SteamId id) => Interlocked.Exchange(ref _peerId, (long)id.Value);
    private void TouchPeer() => Interlocked.Exchange(ref _lastPeerPacketTicks, DateTime.Now.Ticks);

    private void Send(byte type, P2PSend mode, byte[]? payload = null, int payloadLen = 0)
    {
        var peer = Peer;
        if (!peer.IsValid) return;
        var data = new byte[1 + payloadLen];
        data[0] = type;
        if (payload != null && payloadLen > 0) Buffer.BlockCopy(payload, 0, data, 1, payloadLen);
        SteamNetworking.SendP2PPacket(peer, data, data.Length, Channel, mode);
    }

    public static string NameOf(SteamId id)
    {
        if (!id.IsValid) return "?";
        var n = new Friend(id).Name;
        return string.IsNullOrEmpty(n) || n == "[unknown]" ? id.Value.ToString() : n;
    }

    public void Dispose()
    {
        Hangup();
        _running = false;
        _audioThread.Join(500);
        _waveOut.Dispose();
        timeEndPeriod(1);
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
}
