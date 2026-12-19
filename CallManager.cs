using Steamworks;
using SteamCall.Audio;
using SteamCall.Net;
using SteamCall.Sharing;

namespace SteamCall;

public enum CallState { Idle, Calling, Ringing, InCall }

/// <summary>Итог звонка — для записи в историю чата.</summary>
internal sealed record CallSummary(SteamId Peer, bool Outgoing, bool Connected, TimeSpan Duration, string Reason);

/// <summary>
/// Сигнализация звонка (вызов, ответ, сброс, таймауты, совместимость версий),
/// голос (AudioEngine) и демонстрация экрана. Методы — из UI-потока.
/// </summary>
internal sealed class CallManager : IDisposable
{
    private readonly Transport _net;
    private ScreenSender? _screenSender;
    private DateTime _lastPingSent;
    private bool _outgoing;

    private StreamAudioSender? _streamAudioSender;

    public AudioEngine Audio { get; }
    public ScreenReceiver RemoteScreen { get; }
    public StreamAudioReceiver RemoteAudio { get; } = new();

    public CallState State { get; private set; } = CallState.Idle;
    public SteamId Peer { get; private set; }
    public DateTime CallStarted { get; private set; }
    public bool SharingScreen => _screenSender != null;

    public event Action? StateChanged;
    public event Action? ScreenChanged;
    public event Action<string>? Notice;
    public event Action<CallSummary>? CallEnded;

    public CallManager(Transport net)
    {
        _net = net;
        Audio = new AudioEngine(net);
        RemoteScreen = new ScreenReceiver(net);

        _net.ControlReceived += OnControl;
        _net.ScreenDataReceived += OnScreenData;
        _net.StreamAudioReceived += (from, data) => RemoteAudio.OnPacket(from, data);
        _net.ConnectionFailed += id =>
        {
            if (id != Peer || State == CallState.Idle) return;
            End(sendHangup: false, $"Соединение с {Names.Of(id)} оборвалось");
        };
    }

    // ===================== Действия пользователя =====================

    public void Call(SteamId target)
    {
        if (State != CallState.Idle) return;
        if (target == SteamClient.SteamId) { Notice?.Invoke("Нельзя позвонить самому себе"); return; }

        Peer = target;
        _outgoing = true;
        _lastPingSent = DateTime.Now;
        CallStarted = DateTime.Now;
        _net.Send(target, new PacketWriter(Proto.Call).U8(Proto.Version));
        SetState(CallState.Calling);
    }

    public void Accept()
    {
        if (State != CallState.Ringing) return;
        _net.Send(Peer, new PacketWriter(Proto.Accept).U8(Proto.Version));
        BeginCall();
    }

    public void Decline()
    {
        if (State != CallState.Ringing) return;
        _net.Send(Peer, new PacketWriter(Proto.Decline));
        End(sendHangup: false, "Вы отклонили звонок");
    }

    public void Hangup()
    {
        if (State == CallState.Idle) return;
        End(sendHangup: true, State == CallState.Calling ? "Звонок отменён" : "Звонок завершён");
    }

    public void ToggleMute() => Audio.Muted = !Audio.Muted;

    public void StartScreenShare(Rectangle screenBounds, bool withAudio)
    {
        if (State != CallState.InCall || _screenSender != null) return;
        _screenSender = new ScreenSender(_net, Peer, screenBounds);
        _screenSender.Error += msg => Notice?.Invoke(msg);

        if (withAudio)
        {
            try { _streamAudioSender = new StreamAudioSender(_net, Peer); }
            catch (Exception e) { Notice?.Invoke("Звук компьютера не транслируется: " + e.Message + " (нужна Windows 10 2004 или новее)"); }
        }
        ScreenChanged?.Invoke();
    }

    public void StopScreenShare()
    {
        var a = _streamAudioSender;
        _streamAudioSender = null;
        a?.Dispose();

        var s = _screenSender;
        if (s == null) return;
        _screenSender = null;
        s.Dispose();
        ScreenChanged?.Invoke();
    }

    public bool SharingAudio => _streamAudioSender != null;

    // ===================== Входящие пакеты =====================

    private void OnControl(SteamId from, PacketReader r)
    {
        switch (r.Type)
        {
            case Proto.Call:
            {
                int ver = r.Remaining > 0 ? r.U8() : 1;
                if (ver < Proto.Version)
                {
                    _net.Send(from, new PacketWriter(Proto.Decline));
                    Notice?.Invoke($"{Names.Of(from)} звонит со старой версии SteamTalk — пусть перезапустит программу, она обновится");
                    return;
                }

                if (State == CallState.Idle)
                {
                    Peer = from;
                    _outgoing = false;
                    CallStarted = DateTime.Now;
                    SetState(CallState.Ringing);
                }
                else if (from != Peer)
                {
                    _net.Send(from, new PacketWriter(Proto.Decline)); // заняты
                }
                else if (State == CallState.Calling)
                {
                    // позвонили друг другу одновременно — соединяем
                    _net.Send(Peer, new PacketWriter(Proto.Accept).U8(Proto.Version));
                    BeginCall();
                }
                break;
            }

            case Proto.Accept when from == Peer && State == CallState.Calling:
            {
                int ver = r.Remaining > 0 ? r.U8() : 1;
                if (ver < Proto.Version)
                {
                    End(sendHangup: true, $"У {Names.Of(from)} старая версия SteamTalk — пусть перезапустит программу, она обновится");
                    return;
                }
                BeginCall();
                break;
            }

            case Proto.Decline when from == Peer && State == CallState.Calling:
                End(sendHangup: false, $"{Names.Of(from)} отклонил(а) звонок или уже разговаривает");
                break;

            case Proto.Hangup when from == Peer && State != CallState.Idle:
                End(sendHangup: false, State == CallState.Ringing
                    ? $"{Names.Of(from)} отменил(а) звонок"
                    : $"{Names.Of(from)} завершил(а) звонок");
                break;

            case Proto.ScreenStart when from == Peer && State == CallState.InCall:
            {
                int w = r.U16(), h = r.U16();
                RemoteScreen.Start(from, w, h);
                RemoteAudio.Peer = from;
                RemoteAudio.Reset();
                RemoteAudio.Active = true;
                ScreenChanged?.Invoke();
                break;
            }

            case Proto.ScreenStop when from == Peer:
                RemoteScreen.Stop();
                RemoteAudio.Active = false;
                ScreenChanged?.Invoke();
                break;
        }
    }

    /// <summary>Данные экрана (сетевой поток).</summary>
    private void OnScreenData(SteamId from, byte[] data)
    {
        if (from != Peer) return;
        if (data[0] == Proto.ScreenChunk) RemoteScreen.OnChunk(from, data);
        else if (data[0] == Proto.ScreenAck && data.Length >= 5) _screenSender?.OnAck(BitConverter.ToUInt32(data, 1));
    }

    // ===================== Жизненный цикл =====================

    private void BeginCall()
    {
        CallStarted = DateTime.Now;
        Audio.Start(Peer); // микрофон стартует в фоне, предупреждения придут через Tick

        SteamFriends.SetPlayedWith(Peer);
        SetState(CallState.InCall);
    }

    private void End(bool sendHangup, string reason)
    {
        if (State == CallState.Idle) return;
        if (sendHangup) _net.Send(Peer, new PacketWriter(Proto.Hangup));

        var summary = new CallSummary(Peer, _outgoing, State == CallState.InCall,
            State == CallState.InCall ? DateTime.Now - CallStarted : TimeSpan.Zero, reason);

        StopScreenShare();
        RemoteScreen.Stop();
        RemoteAudio.Active = false;
        RemoteAudio.Reset();
        Audio.Stop();
        Peer = default;
        SetState(CallState.Idle);
        ScreenChanged?.Invoke();

        Notice?.Invoke(reason);
        CallEnded?.Invoke(summary);
    }

    /// <summary>Пинги и таймауты (вызывать из UI-таймера).</summary>
    public void Tick()
    {
        if (Audio.PendingWarning is { } w)
        {
            Audio.PendingWarning = null;
            if (State == CallState.InCall) Notice?.Invoke(w);
        }
        if (State == CallState.Idle) return;
        var now = DateTime.Now;

        if ((now - _lastPingSent).TotalSeconds >= 2)
        {
            _lastPingSent = now;
            if (State == CallState.InCall) _net.Send(Peer, new PacketWriter(Proto.Ping), P2PSend.Unreliable);
            else if (State == CallState.Calling) _net.Send(Peer, new PacketWriter(Proto.Call).U8(Proto.Version)); // повтор вызова
        }

        var lastHeard = _net.LastSeen(Peer);
        if (lastHeard < CallStarted) lastHeard = CallStarted;
        var silent = now - lastHeard;

        if (State == CallState.InCall && silent.TotalSeconds > 10)
            End(sendHangup: true, $"Связь с {Names.Of(Peer)} потеряна");
        else if (State == CallState.Calling && (now - CallStarted).TotalSeconds > 40)
            End(sendHangup: true, $"{Names.Of(Peer)} не отвечает");
        else if (State == CallState.Ringing && silent.TotalSeconds > 8)
            End(sendHangup: false, $"Пропущенный звонок от {Names.Of(Peer)}");
    }

    private void SetState(CallState s)
    {
        State = s;
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        Hangup();
        Audio.Dispose();
        RemoteScreen.Dispose();
        RemoteAudio.Dispose();
    }
}

internal static class Names
{
    public static string Of(SteamId id)
    {
        if (!id.IsValid) return "?";
        var n = new Friend(id).Name;
        return string.IsNullOrEmpty(n) || n == "[unknown]" ? id.Value.ToString() : n;
    }
}
