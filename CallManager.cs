using Steamworks;
using SteamCall.Audio;
using SteamCall.Net;
using SteamCall.Sharing;

namespace SteamCall;

/// <summary>
/// Idle — звонка нет; Calling — вызываем (или возвращаемся); Ringing — входящий;
/// InCall — разговор; Waiting — собеседник вышел или пропала связь, звонок держится 2 минуты.
/// </summary>
public enum CallState { Idle, Calling, Ringing, InCall, Waiting }

public enum WaitReason { PeerLeft, ConnectionLost }

/// <summary>Итог звонка — для записи в историю чата.</summary>
internal sealed record CallSummary(SteamId Peer, bool Outgoing, bool Connected, TimeSpan Duration, string Reason);

/// <summary>Звонок, в который можно вернуться (вы вышли, перезапустили программу и т.п.).</summary>
internal sealed record RejoinInfo(SteamId Peer, uint Session, DateTime Until, DateTime Started, bool Outgoing);

/// <summary>
/// Звонок «как в Discord»: это сессия, а не одноразовое соединение.
///  • «Завершить» — вы выходите, собеседник остаётся и ждёт; 2 минуты можно вернуться одной кнопкой.
///  • Пропала связь — обе стороны ждут до 2 минут и сами продолжают разговор, когда пакеты снова пошли.
///  • Упала/перезапустилась программа — звонок запомнен, после запуска можно вернуться.
///  • Сессия кончается, когда вышли оба или прошло 2 минуты ожидания.
/// Плюс голос (AudioEngine) и демонстрация экрана. Методы — из UI-потока.
/// </summary>
internal sealed class CallManager : IDisposable
{
    public static readonly TimeSpan HoldTime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LostAfter = TimeSpan.FromSeconds(8);

    private readonly Transport _net;
    private readonly Settings _settings;
    private ScreenSender? _screenSender;
    private StreamAudioSender? _streamAudioSender;
    private DateTime _lastPingSent;
    private DateTime _lastPersist;
    private DateTime _stateSince;
    private bool _outgoing;
    private bool _rejoining;
    private DateTime _lastPeerAlive;
    private int _peerVersion = Proto.Version;

    public AudioEngine Audio { get; }
    public ScreenReceiver RemoteScreen { get; }
    public StreamAudioReceiver RemoteAudio { get; } = new();
    public CameraReceiver RemoteCamera { get; }

    /// <summary>Границы экрана, который я показываю (для курсора собеседника).</summary>
    public Rectangle SharedScreenBounds { get; private set; }

    public CallState State { get; private set; } = CallState.Idle;
    public WaitReason WaitReason { get; private set; }
    public SteamId Peer { get; private set; }
    public uint Session { get; private set; }

    /// <summary>Начало звонка (для длительности в истории).</summary>
    public DateTime CallStarted { get; private set; }

    /// <summary>Когда началось ожидание (для обратного отсчёта 2 минут).</summary>
    public DateTime WaitingSince { get; private set; }
    public TimeSpan WaitLeft => State == CallState.Waiting ? HoldTime - (DateTime.Now - WaitingSince) : TimeSpan.Zero;

    /// <summary>Звонок, в который можно вернуться (когда сами вышли).</summary>
    public RejoinInfo? Rejoinable { get; private set; }

    public bool SharingScreen => _screenSender != null;
    public bool SharingAudio => _streamAudioSender != null;

    /// <summary>Идёт возврат в звонок (а не новый вызов).</summary>
    public bool IsRejoining => _rejoining;

    public event Action? StateChanged;
    public event Action? ScreenChanged;
    public event Action<string>? Notice;
    public event Action<CallSummary>? CallEnded;
    public event Action<SteamId>? PeerLeft;
    public event Action<SteamId>? PeerReturned;
    public event Action? CameraChanged;
    public event Action<double, double>? PointerMoved;
    public event Action? PointerHidden;
    public event Action<double, double>? PointerPinged;

    public CallManager(Transport net, Settings settings)
    {
        _net = net;
        _settings = settings;
        Audio = new AudioEngine(net);
        RemoteScreen = new ScreenReceiver(net);
        RemoteCamera = new CameraReceiver(net);

        _net.ControlReceived += OnControl;
        _net.ScreenDataReceived += OnScreenData;
        _net.StreamAudioReceived += (from, data) => RemoteAudio.OnPacket(from, data);
        _net.CameraDataReceived += (from, data) =>
        {
            if (data[0] == Proto.CameraFrame) RemoteCamera.OnData(from, data);
            else if (data[0] == Proto.CameraAck && from == Peer) _camera?.OnAck();
        };
        _net.ConnectionFailed += id =>
        {
            if (id == Peer && State == CallState.InCall) StartWaiting(WaitReason.ConnectionLost);
        };

        RestoreAfterRestart();
    }

    // ===================== Действия пользователя =====================

    public void Call(SteamId target)
    {
        if (State != CallState.Idle) return;
        if (target == SteamClient.SteamId) { Notice?.Invoke("Нельзя позвонить самому себе"); return; }

        // Звоним тому же, в чей звонок можно вернуться, — просто возвращаемся
        if (Rejoinable is { } rj && rj.Peer == target) { Rejoin(); return; }
        DismissRejoin();

        Peer = target;
        Session = (uint)Random.Shared.Next(1, int.MaxValue);
        _outgoing = true;
        _rejoining = false;
        _lastPingSent = DateTime.Now;
        CallStarted = DateTime.Now;
        _net.Send(target, CallPacket(Proto.Call));
        SetState(CallState.Calling);
    }

    public void Accept()
    {
        if (State != CallState.Ringing) return;
        _net.Send(Peer, CallPacket(Proto.Accept));
        BeginCall(fresh: true);
    }

    public void Decline()
    {
        if (State != CallState.Ringing) return;
        _net.Send(Peer, new PacketWriter(Proto.Decline));
        End(sendHangup: false, "Вы отклонили звонок");
    }

    /// <summary>
    /// Кнопка «Завершить». В разговоре — выходим, но собеседник остаётся ждать, а мы 2 минуты можем вернуться.
    /// В ожидании (собеседник уже вышел) — завершаем звонок для всех.
    /// </summary>
    public void Hangup()
    {
        switch (State)
        {
            case CallState.Idle:
                return;
            case CallState.InCall when _peerVersion >= 3:
                Leave();
                return;
            case CallState.Calling when _rejoining:
                _rejoining = false;
                SetState(CallState.Idle);
                return;
            default:
                End(sendHangup: true, State == CallState.Calling ? "Звонок отменён" : "Звонок завершён");
                return;
        }
    }

    /// <summary>Завершить для всех (без возможности вернуться).</summary>
    public void EndForAll()
    {
        if (State == CallState.Idle) { DismissRejoin(); return; }
        End(sendHangup: true, "Звонок завершён");
    }

    private void Leave()
    {
        _net.Send(Peer, new PacketWriter(Proto.Leave).U32(Session));
        Rejoinable = new RejoinInfo(Peer, Session, DateTime.Now + HoldTime, CallStarted, _outgoing);
        StopMedia();
        Peer = default;
        SetState(CallState.Idle);
        Notice?.Invoke($"Вы вышли из звонка. Вернуться можно в течение 2 минут — кнопка «Вернуться»");
    }

    /// <summary>Вернуться в звонок, из которого вышли (или после перезапуска программы).</summary>
    public void Rejoin()
    {
        if (State != CallState.Idle || Rejoinable is not { } rj) return;
        if (DateTime.Now > rj.Until) { DismissRejoin(); Notice?.Invoke("Звонок уже завершён"); return; }

        Peer = rj.Peer;
        Session = rj.Session;
        CallStarted = rj.Started;
        _outgoing = rj.Outgoing;
        _rejoining = true;
        _stateSince = DateTime.Now;
        _lastPingSent = DateTime.Now;
        _net.Send(Peer, CallPacket(Proto.Rejoin));
        SetState(CallState.Calling);
    }

    /// <summary>Отказаться от возврата: звонок завершается и у собеседника.</summary>
    public void DismissRejoin()
    {
        if (Rejoinable is not { } rj) return;
        Rejoinable = null;
        _net.Send(rj.Peer, new PacketWriter(Proto.Hangup).U32(rj.Session));
        ClearPersisted();
        StateChanged?.Invoke();
    }

    public void ToggleMute() => Audio.Muted = !Audio.Muted;

    // ===================== Камера =====================

    private CameraSender? _camera;
    private bool _cameraStarting;

    public bool CameraOn => _camera != null;
    public CameraSender? LocalCamera => _camera;
    public bool PeerSupportsVideo => _peerVersion >= 4;

    public async Task StartCameraAsync(FlashCap.CaptureDeviceDescriptor device)
    {
        if (State != CallState.InCall || _camera != null || _cameraStarting) return;
        if (!PeerSupportsVideo) Notice?.Invoke($"У {Names.Of(Peer)} старая версия SteamTalk — он(а) не увидит камеру, пока программа не обновится");
        _cameraStarting = true;
        try
        {
            var cam = await CameraSender.StartAsync(_net, Peer, device);
            if (State != CallState.InCall) { cam.Dispose(); return; }
            _camera = cam;
            CameraChanged?.Invoke();
        }
        catch (Exception e)
        {
            Notice?.Invoke("Камера не включилась: " + e.Message + " (может быть занята другой программой)");
        }
        finally { _cameraStarting = false; }
    }

    public void StopCamera()
    {
        var c = _camera;
        if (c == null) return;
        _camera = null;
        c.Dispose();
        CameraChanged?.Invoke();
    }

    // ===================== Курсор на трансляции =====================

    /// <summary>Мой курсор над трансляцией собеседника (доли 0…1).</summary>
    public void SendPointerMove(double nx, double ny)
    {
        if (State == CallState.InCall && RemoteScreen.Active)
            _net.Send(Peer, new PacketWriter(Proto.PointerMove).U16(Frac(nx)).U16(Frac(ny)), P2PSend.Unreliable);
    }

    public void SendPointerHide()
    {
        if (State == CallState.InCall) _net.Send(Peer, new PacketWriter(Proto.PointerHide), P2PSend.Unreliable);
    }

    public void SendPointerPing(double nx, double ny)
    {
        if (State == CallState.InCall && RemoteScreen.Active)
            _net.Send(Peer, new PacketWriter(Proto.PointerPing).U16(Frac(nx)).U16(Frac(ny)));
    }

    private static ushort Frac(double v) => (ushort)Math.Round(Math.Clamp(v, 0, 1) * 65535);

    // ===================== Удалённое управление =====================

    public enum ViewerControlState { None, Requested, Active }

    private InputInjector? _injector;
    private string? _lastClipboard;

    /// <summary>Я показываю экран и разрешил собеседнику управлять.</summary>
    public bool ControlGranted => _injector != null;

    /// <summary>Я смотрю трансляцию собеседника и управляю его компьютером (или жду разрешения).</summary>
    public ViewerControlState ViewerControl { get; private set; }

    public event Action<SteamId>? ControlRequested;   // показывающему: спросить разрешение
    public event Action? ControlGrantChanged;         // показывающему: управление дали/забрали
    public event Action? ViewerControlChanged;        // зрителю: состояние управления
    public event Action<string>? ClipboardFromPeer;   // текст из буфера собеседника

    // --- зритель ---

    public void RequestControl()
    {
        if (State != CallState.InCall || !RemoteScreen.Active || ViewerControl != ViewerControlState.None) return;
        if (_peerVersion < 5)
        {
            Notice?.Invoke($"У {Names.Of(Peer)} старая версия SteamTalk — управление появится после обновления");
            return;
        }
        _net.Send(Peer, new PacketWriter(Proto.ControlRequest));
        SetViewerControl(ViewerControlState.Requested);
    }

    public void StopControl()
    {
        if (ViewerControl == ViewerControlState.None) return;
        _net.Send(Peer, new PacketWriter(Proto.ControlRevoke));
        SetViewerControl(ViewerControlState.None);
    }

    /// <summary>kind: 0 move, 1 down, 2 up, 3 wheel, 4 hwheel; button: 0 L, 1 R, 2 M, 3 X1, 4 X2.</summary>
    public void SendMouse(int kind, double nx, double ny, short data)
    {
        if (ViewerControl != ViewerControlState.Active) return;
        var pkt = new PacketWriter(Proto.InputMouse).U8((byte)kind).U16(Frac(nx)).U16(Frac(ny)).U16(unchecked((ushort)data));
        _net.Send(Peer, pkt, kind == 0 ? P2PSend.Unreliable : P2PSend.Reliable);
    }

    public void SendKey(ushort vk, bool up)
    {
        if (ViewerControl == ViewerControlState.Active)
            _net.Send(Peer, new PacketWriter(Proto.InputKey).U16(vk).U8((byte)(up ? 1 : 0)));
    }

    public void SendChar(char c)
    {
        if (ViewerControl == ViewerControlState.Active)
            _net.Send(Peer, new PacketWriter(Proto.InputChar).U16(c));
    }

    /// <summary>Свой буфер обмена — собеседнику (перед Ctrl+V).</summary>
    public void SendClipboard(string text)
    {
        if (ViewerControl != ViewerControlState.Active && !ControlGranted) return;
        if (text.Length > 32_000) text = text[..32_000];
        _net.Send(Peer, new PacketWriter(Proto.ClipboardText).Utf8(text));
    }

    private void SetViewerControl(ViewerControlState s)
    {
        if (ViewerControl == s) return;
        ViewerControl = s;
        ViewerControlChanged?.Invoke();
    }

    private void ResetViewerControl() => SetViewerControl(ViewerControlState.None);

    // --- показывающий ---

    public void GrantControl()
    {
        if (!SharingScreen || ControlGranted) return;
        _injector = new InputInjector(SharedScreenBounds);
        _net.Send(Peer, new PacketWriter(Proto.ControlGrant));
        ControlGrantChanged?.Invoke();
    }

    public void DenyControl() => _net.Send(Peer, new PacketWriter(Proto.ControlDeny));

    public void RevokeControl(bool notifyPeer, string? reason)
    {
        var inj = _injector;
        if (inj == null) return;
        _injector = null;
        inj.ReleaseAll();
        if (notifyPeer) _net.Send(Peer, new PacketWriter(Proto.ControlRevoke));
        ControlGrantChanged?.Invoke();
        if (reason != null) Notice?.Invoke(reason);
    }

    /// <summary>Мой буфер обмена изменился (пока мной управляют) — отдать собеседнику.</summary>
    public void OnLocalClipboard(string text)
    {
        if (!ControlGranted || text == _lastClipboard) return;
        _lastClipboard = text;
        SendClipboard(text);
    }

    public void StartScreenShare(Rectangle screenBounds, bool withAudio)
    {
        if (State != CallState.InCall || _screenSender != null) return;
        SharedScreenBounds = screenBounds;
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
        if (ControlGranted) RevokeControl(notifyPeer: true, reason: null);
        StopScreenShareCore();
    }

    private void StopScreenShareCore()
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

    // ===================== Входящие пакеты =====================

    private void OnControl(SteamId from, PacketReader r)
    {
        switch (r.Type)
        {
            case Proto.Call:
            {
                var (ver, sid) = ReadVerSession(r);
                if (ver < Proto.MinCompatible)
                {
                    _net.Send(from, new PacketWriter(Proto.Decline));
                    Notice?.Invoke($"{Names.Of(from)} звонит со старой версии SteamTalk — пусть перезапустит программу, она обновится");
                    return;
                }

                if (State == CallState.Idle)
                {
                    if (Rejoinable?.Peer == from) Rejoinable = null; // новый звонок от того же — старый забываем
                    Peer = from;
                    Session = sid;
                    _peerVersion = ver;
                    _outgoing = false;
                    CallStarted = DateTime.Now;
                    SetState(CallState.Ringing);
                }
                else if (from != Peer)
                {
                    _net.Send(from, new PacketWriter(Proto.Decline)); // заняты
                }
                else if (State == CallState.Calling && !_rejoining)
                {
                    // позвонили друг другу одновременно — соединяем по их сессии
                    Session = sid;
                    _peerVersion = ver;
                    _net.Send(Peer, CallPacket(Proto.Accept));
                    BeginCall(fresh: true);
                }
                else if (State == CallState.Waiting)
                {
                    // собеседник потерял звонок (например, переустановил программу) и звонит заново — соединяем сразу
                    Session = sid;
                    _peerVersion = ver;
                    _net.Send(Peer, CallPacket(Proto.Accept));
                    Resume(peerRestarted: true);
                }
                break;
            }

            case Proto.Accept when from == Peer && State == CallState.Calling && !_rejoining:
            {
                var (ver, sid) = ReadVerSession(r);
                if (ver < Proto.MinCompatible)
                {
                    End(sendHangup: true, $"У {Names.Of(from)} старая версия SteamTalk — пусть перезапустит программу, она обновится");
                    return;
                }
                _peerVersion = ver;
                if (sid != 0) Session = sid;
                BeginCall(fresh: true);
                break;
            }

            case Proto.Decline when from == Peer && State == CallState.Calling && !_rejoining:
                End(sendHangup: false, $"{Names.Of(from)} отклонил(а) звонок или уже разговаривает");
                break;

            case Proto.Hangup:
            {
                uint sid = r.Remaining >= 4 ? r.U32() : 0;
                if (Rejoinable is { } rj && rj.Peer == from && (sid == 0 || sid == rj.Session))
                {
                    // мы вышли, а теперь и собеседник завершил — звонок окончен
                    Rejoinable = null;
                    ClearPersisted();
                    CallEnded?.Invoke(new CallSummary(from, rj.Outgoing, true, DateTime.Now - rj.Started, "Звонок завершён"));
                    StateChanged?.Invoke();
                }
                if (from == Peer && State != CallState.Idle)
                {
                    End(sendHangup: false, State == CallState.Ringing
                        ? $"{Names.Of(from)} отменил(а) звонок"
                        : $"{Names.Of(from)} завершил(а) звонок");
                }
                break;
            }

            case Proto.Leave:
            {
                var sid = r.U32();
                if (from == Peer && sid == Session && State == CallState.InCall)
                {
                    StartWaiting(WaitReason.PeerLeft);
                    PeerLeft?.Invoke(from);
                }
                else if (Rejoinable is { } rj && rj.Peer == from && rj.Session == sid)
                {
                    // вышли оба — звонок окончен
                    Rejoinable = null;
                    ClearPersisted();
                    CallEnded?.Invoke(new CallSummary(from, rj.Outgoing, true, DateTime.Now - rj.Started, "Звонок завершён"));
                    StateChanged?.Invoke();
                }
                break;
            }

            case Proto.Rejoin:
            {
                var (ver, sid) = ReadVerSession(r);
                bool ours = from == Peer && sid == Session && State is CallState.Waiting or CallState.InCall;
                if (!ours)
                {
                    _net.Send(from, new PacketWriter(Proto.RejoinDeny).U32(sid));
                    break;
                }
                _peerVersion = ver;
                _net.Send(from, CallPacket(Proto.RejoinAccept));
                Resume(peerRestarted: true);
                break;
            }

            case Proto.RejoinAccept when from == Peer && State == CallState.Calling && _rejoining:
            {
                var (ver, _) = ReadVerSession(r);
                _peerVersion = ver;
                _rejoining = false;
                Rejoinable = null;
                BeginCall(fresh: false);
                PeerReturned?.Invoke(from);
                Notice?.Invoke($"Вы вернулись в звонок с {Names.Of(from)}");
                break;
            }

            case Proto.RejoinDeny when from == Peer && State == CallState.Calling && _rejoining:
                _rejoining = false;
                Rejoinable = null;
                ClearPersisted();
                Peer = default;
                SetState(CallState.Idle);
                Notice?.Invoke($"Звонок с {Names.Of(from)} уже завершён — можно позвонить заново");
                break;

            case Proto.Ping when from == Peer:
                _lastPeerAlive = DateTime.Now;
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

            case Proto.ControlRequest when from == Peer:
                if (SharingScreen && !ControlGranted) ControlRequested?.Invoke(from);
                else if (!SharingScreen) _net.Send(from, new PacketWriter(Proto.ControlDeny));
                break;

            case Proto.ControlGrant when from == Peer && ViewerControl == ViewerControlState.Requested && RemoteScreen.Active:
                SetViewerControl(ViewerControlState.Active);
                Notice?.Invoke($"Вы управляете компьютером {Names.Of(from)}. Остановить — кнопка в окне трансляции");
                break;

            case Proto.ControlDeny when from == Peer && ViewerControl == ViewerControlState.Requested:
                SetViewerControl(ViewerControlState.None);
                Notice?.Invoke($"{Names.Of(from)} не разрешил(а) управление");
                break;

            case Proto.ControlRevoke when from == Peer:
                if (ControlGranted) RevokeControl(notifyPeer: false, reason: $"{Names.Of(from)} перестал(а) управлять");
                if (ViewerControl != ViewerControlState.None)
                {
                    SetViewerControl(ViewerControlState.None);
                    Notice?.Invoke($"{Names.Of(from)} забрал(а) управление");
                }
                break;

            case Proto.InputMouse when from == Peer && ControlGranted && _injector != null && r.Remaining >= 7:
                _injector.Mouse(r.U8(), r.U16(), r.U16(), unchecked((short)r.U16()));
                break;

            case Proto.InputKey when from == Peer && ControlGranted && _injector != null && r.Remaining >= 3:
                _injector.Key(r.U16(), r.U8() == 1);
                break;

            case Proto.InputChar when from == Peer && ControlGranted && _injector != null && r.Remaining >= 2:
                _injector.Char((char)r.U16());
                break;

            case Proto.ClipboardText when from == Peer:
            {
                var text = r.Utf8Rest();
                if (ControlGranted) { _lastClipboard = text; ClipboardFromPeer?.Invoke(text); }
                else if (ViewerControl == ViewerControlState.Active) ClipboardFromPeer?.Invoke(text);
                break;
            }

            case Proto.CameraStop when from == Peer:
                RemoteCamera.Clear();
                CameraChanged?.Invoke();
                break;

            case Proto.PointerMove when from == Peer && SharingScreen && r.Remaining >= 4:
                PointerMoved?.Invoke(r.U16() / 65535.0, r.U16() / 65535.0);
                break;

            case Proto.PointerHide when from == Peer:
                PointerHidden?.Invoke();
                break;

            case Proto.PointerPing when from == Peer && SharingScreen && r.Remaining >= 4:
                PointerPinged?.Invoke(r.U16() / 65535.0, r.U16() / 65535.0);
                break;

            case Proto.ScreenStop when from == Peer:
                RemoteScreen.Stop();
                ResetViewerControl();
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

    private void BeginCall(bool fresh)
    {
        RemoteCamera.Peer = Peer;
        RemoteCamera.Enabled = true;
        BeginCallCore(fresh);
    }

    private void BeginCallCore(bool fresh)
    {
        if (fresh) CallStarted = DateTime.Now;
        Audio.Start(Peer); // микрофон стартует в фоне, предупреждения придут через Tick
        SteamFriends.SetPlayedWith(Peer);
        SetState(CallState.InCall);
        Persist(force: true);
    }

    /// <summary>Собеседник вышел / пропала связь: звонок не рвём, ждём до 2 минут.</summary>
    private void StartWaiting(WaitReason reason)
    {
        if (State != CallState.InCall) return;
        WaitReason = reason;
        WaitingSince = DateTime.Now;
        StopScreenShare();
        RemoteScreen.Stop();
        ResetViewerControl();
        RemoteAudio.Active = false;
        ScreenChanged?.Invoke();
        if (reason == WaitReason.PeerLeft) { Audio.Stop(); StopCamera(); } // собеседник вышел — не шлём ему голос и видео
        RemoteCamera.Clear();
        SetState(CallState.Waiting);
        Notice?.Invoke(reason == WaitReason.PeerLeft
            ? $"{Names.Of(Peer)} вышел(а) из звонка — ждём 2 минуты, он(а) может вернуться"
            : $"Связь с {Names.Of(Peer)} пропала — переподключаемся…");
    }

    /// <summary>Продолжить разговор после ожидания.</summary>
    private void Resume(bool peerRestarted)
    {
        if (!Audio.Active) Audio.Start(Peer);            // после выхода собеседника микрофон был выключен
        else if (peerRestarted) Audio.ResetIncoming();   // у собеседника новый поток голоса
        bool wasWaiting = State == CallState.Waiting;
        SetState(CallState.InCall);
        if (wasWaiting)
        {
            PeerReturned?.Invoke(Peer);
            Notice?.Invoke($"{Names.Of(Peer)} снова в звонке");
        }
    }

    private void StopMedia()
    {
        StopScreenShare();
        RemoteScreen.Stop();
        ResetViewerControl();
        RemoteAudio.Active = false;
        RemoteAudio.Reset();
        Audio.Stop();
        StopCamera();
        RemoteCamera.Enabled = false;
        RemoteCamera.Clear();
        ScreenChanged?.Invoke();
    }

    private void End(bool sendHangup, string reason)
    {
        if (State == CallState.Idle) return;
        if (sendHangup) _net.Send(Peer, new PacketWriter(Proto.Hangup).U32(Session));

        bool connected = State is CallState.InCall or CallState.Waiting || (_rejoining && State == CallState.Calling);
        var summary = new CallSummary(Peer, _outgoing, connected, connected ? DateTime.Now - CallStarted : TimeSpan.Zero, reason);

        StopMedia();
        Peer = default;
        _rejoining = false;
        ClearPersisted();
        SetState(CallState.Idle);

        Notice?.Invoke(reason);
        CallEnded?.Invoke(summary);
    }

    /// <summary>Пинги, таймауты, переподключение (вызывать из UI-таймера).</summary>
    public void Tick()
    {
        if (Audio.PendingWarning is { } w)
        {
            Audio.PendingWarning = null;
            if (State == CallState.InCall) Notice?.Invoke(w);
        }

        var now = DateTime.Now;

        // Звонок, в который можно вернуться, истёк
        if (Rejoinable is { } rj && now > rj.Until && State == CallState.Idle)
        {
            Rejoinable = null;
            ClearPersisted();
            CallEnded?.Invoke(new CallSummary(rj.Peer, rj.Outgoing, true, rj.Until - HoldTime - rj.Started, "Звонок завершён"));
            StateChanged?.Invoke();
        }

        if (State == CallState.Idle) return;

        if ((now - _lastPingSent).TotalSeconds >= 2)
        {
            _lastPingSent = now;
            switch (State)
            {
                case CallState.InCall:
                case CallState.Waiting when WaitReason == WaitReason.ConnectionLost:
                    _net.Send(Peer, new PacketWriter(Proto.Ping), P2PSend.Unreliable);
                    break;
                case CallState.Calling when _rejoining:
                    _net.Send(Peer, CallPacket(Proto.Rejoin));
                    break;
                case CallState.Calling:
                    _net.Send(Peer, CallPacket(Proto.Call)); // повтор вызова
                    break;
            }
        }

        // Связь жива, если идут пинги звонка или голос (служебные пакеты присутствия не считаются)
        var lastHeard = _lastPeerAlive > Audio.LastPacketIn ? _lastPeerAlive : Audio.LastPacketIn;
        if (State is CallState.Ringing or CallState.Calling) lastHeard = _net.LastSeen(Peer);
        var since = State == CallState.Waiting ? WaitingSince : CallStarted;
        var silent = now - (lastHeard > since ? lastHeard : since);

        switch (State)
        {
            case CallState.InCall:
                Persist(force: false);
                if (silent > LostAfter && now - _stateSince > LostAfter) StartWaiting(WaitReason.ConnectionLost);
                break;

            case CallState.Waiting:
                Persist(force: false);
                // связь вернулась сама
                if (WaitReason == WaitReason.ConnectionLost && now - lastHeard < TimeSpan.FromSeconds(2.5))
                    Resume(peerRestarted: false);
                else if (now - WaitingSince > HoldTime)
                    End(sendHangup: true, WaitReason == WaitReason.PeerLeft
                        ? $"{Names.Of(Peer)} не вернулся(ась) — звонок завершён"
                        : $"Связь с {Names.Of(Peer)} не восстановилась — звонок завершён");
                break;

            case CallState.Calling when _rejoining:
                if (now - _stateSince > TimeSpan.FromSeconds(15))
                {
                    _rejoining = false;
                    Peer = default;
                    SetState(CallState.Idle);
                    Notice?.Invoke("Не удалось вернуться в звонок — собеседник не отвечает");
                }
                break;

            case CallState.Calling:
                if ((now - CallStarted).TotalSeconds > 40) End(sendHangup: true, $"{Names.Of(Peer)} не отвечает");
                break;

            case CallState.Ringing:
                if (silent.TotalSeconds > 8) End(sendHangup: false, $"Пропущенный звонок от {Names.Of(Peer)}");
                break;
        }
    }

    private void SetState(CallState s)
    {
        if (State != s) _stateSince = DateTime.Now;
        State = s;
        StateChanged?.Invoke();
    }

    // ===================== Перезапуск программы =====================

    /// <summary>Запомнить звонок на диске (раз в 15 с), чтобы вернуться после падения/перезапуска.</summary>
    private void Persist(bool force)
    {
        if (!force && DateTime.Now - _lastPersist < TimeSpan.FromSeconds(15)) return;
        _lastPersist = DateTime.Now;
        _settings.ActiveCallPeer = Peer.Value;
        _settings.ActiveCallSession = Session;
        _settings.ActiveCallAlive = DateTime.Now;
        _settings.ActiveCallStarted = CallStarted;
        _settings.Save();
    }

    private void ClearPersisted()
    {
        if (_settings.ActiveCallPeer == 0) return;
        _settings.ActiveCallPeer = 0;
        _settings.ActiveCallSession = 0;
        _settings.Save();
    }

    private void RestoreAfterRestart()
    {
        if (_settings.ActiveCallPeer == 0) return;
        var until = _settings.ActiveCallAlive + HoldTime;
        if (DateTime.Now < until)
            Rejoinable = new RejoinInfo(_settings.ActiveCallPeer, _settings.ActiveCallSession, until, _settings.ActiveCallStarted, true);
        else
            ClearPersisted();
    }

    // ===================== Служебное =====================

    private PacketWriter CallPacket(byte type) => new PacketWriter(type).U8(Proto.Version).U32(Session);

    private static (int Ver, uint Session) ReadVerSession(PacketReader r)
    {
        int ver = r.Remaining > 0 ? r.U8() : 1;
        uint sid = r.Remaining >= 4 ? r.U32() : 0;
        return (ver, sid);
    }

    public void Dispose()
    {
        // Закрытие программы: собеседник останется ждать, а мы сможем вернуться после перезапуска
        if (State is CallState.InCall or CallState.Waiting && _peerVersion >= 3)
        {
            _net.Send(Peer, new PacketWriter(Proto.Leave).U32(Session));
            Persist(force: true);
            StopMedia();
        }
        else if (State != CallState.Idle)
        {
            End(sendHangup: true, "Звонок завершён");
        }
        Audio.Dispose();
        RemoteScreen.Dispose();
        RemoteAudio.Dispose();
        RemoteCamera.Dispose();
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
