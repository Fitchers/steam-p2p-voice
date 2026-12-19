using Concentus;
using Concentus.Enums;
using NAudio.Wave;
using Steamworks;
using SteamCall.Net;

namespace SteamCall.Audio;

/// <summary>
/// Голос разговора: микрофон (с эхоподавлением) → Opus → Steam P2P → Opus → буфер → динамики.
/// Кадры по 20 мс, 16 кГц моно. Потерянные пакеты восстанавливаются через FEC/PLC Opus.
/// </summary>
internal sealed class AudioEngine : IDisposable
{
    private const int Rate = MicCapture.SampleRate;
    private const int Frame = MicCapture.FrameSamples;
    private const int JitterTargetMs = 60;
    private const int JitterMaxMs = 220;
    private const int SpeakingRms = 600; // порог индикатора «говорит»

    private readonly Transport _net;
    private readonly WaveOutEvent _out;
    private readonly JitterBuffer _playback;
    private readonly object _decLock = new();

    private IMicCapture? _mic;
    private IOpusEncoder? _enc;
    private IOpusDecoder? _dec;
    private SteamId _peer;
    private volatile bool _active;
    private ushort _seqOut;
    private int _lastSeqIn = -1;
    private long _lastVoiceInTicks, _lastVoiceOutTicks;

    private readonly byte[] _encBuf = new byte[1500];
    private readonly short[] _decBuf = new short[Frame * 6];
    private readonly byte[] _pcmBytes = new byte[Frame * 6 * 2];

    private readonly GainProvider _gain;
    private VoiceProcessor? _proc;

    public bool Muted { get; set; }
    public bool Active => _active;
    public bool EchoCancellation => _mic?.EchoCancellation == true;
    public bool NoiseSuppressionActive => _proc is { RnnAvailable: true, NoiseSuppression: true };
    public DateTime LastVoiceIn => new(Interlocked.Read(ref _lastVoiceInTicks));
    public DateTime LastVoiceOut => new(Interlocked.Read(ref _lastVoiceOutTicks));

    /// <summary>Последний голосовой пакет от собеседника (любой, даже тихий) — признак живой связи.</summary>
    public DateTime LastPacketIn => new(Interlocked.Read(ref _lastPacketInTicks));
    private long _lastPacketInTicks;

    /// <summary>Шумоподавление RNNoise (как в Discord).</summary>
    public bool NoiseSuppression { get; set; } = true;
    /// <summary>Шумовой гейт: пока молчите — ничего не отправляется.</summary>
    public bool NoiseGate { get; set; } = true;

    /// <summary>Громкость собеседника, 0…2 (до 200%).</summary>
    public float PeerVolume
    {
        get => _gain.Gain;
        set => _gain.Gain = value;
    }

    public AudioEngine(Transport net)
    {
        _net = net;
        _net.VoiceReceived += OnVoicePacket;

        _playback = new JitterBuffer(new WaveFormat(Rate, 16, 1), JitterTargetMs, JitterMaxMs);
        _gain = new GainProvider(_playback);
        _out = new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 3 };
        _out.Init(_gain);
        _out.Play();
    }

    /// <summary>Начать разговор с peer. Возвращает предупреждение, если эхоподавление недоступно.</summary>
    public string? Start(SteamId peer)
    {
        Stop();
        _peer = peer;
        _seqOut = 0;
        _lastSeqIn = -1;
        _playback.Clear();

        _enc = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        _enc.Bitrate = 28000;
        _enc.Complexity = 6;
        _enc.UseVBR = true;
        _enc.UseInbandFEC = true;   // избыточность для восстановления потерь
        _enc.PacketLossPercent = 8;
        _enc.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        lock (_decLock) _dec = OpusCodecFactory.CreateDecoder(Rate, 1);

        lock (_micLock) _proc = new VoiceProcessor { NoiseSuppression = NoiseSuppression, NoiseGate = NoiseGate };
        string? rnnWarning = !_proc.RnnAvailable && NoiseSuppression ? "Шумоподавление RNNoise недоступно" : null;

        _active = true;
        int session = Interlocked.Increment(ref _session);

        // Микрофон запускаем в фоне: первый старт эхоподавителя Windows бывает долгим, окно не должно замирать
        Task.Run(() =>
        {
            IMicCapture? mic = null;
            string? warning;
            try { mic = MicCapture.Create(out warning); }
            catch (Exception e) { warning = "Микрофон не запустился: " + e.Message; }

            lock (_micLock)
            {
                if (session != _session || !_active) { mic?.Dispose(); return; }
                if (mic != null)
                {
                    mic.FrameReady += OnMicFrame;
                    _mic = mic;
                }
            }
            var all = string.Join(". ", new[] { warning, rnnWarning }.Where(w => w != null));
            if (all.Length > 0) PendingWarning = all;
        });
        return null;
    }

    /// <summary>Предупреждение из фонового запуска микрофона — забирает UI (CallManager.Tick).</summary>
    public string? PendingWarning { get; set; }

    private readonly object _micLock = new();
    private int _session;

    public void Stop()
    {
        IMicCapture? mic;
        lock (_micLock)
        {
            _active = false;
            Interlocked.Increment(ref _session);
            mic = _mic;
            _mic = null;
        }
        mic?.Dispose(); // вне блокировки: ждёт завершения потока захвата
        lock (_micLock)
        {
            _proc?.Dispose();
            _proc = null;
        }
        _playback.Clear();
    }

    /// <summary>Применить настройки шумодава на лету.</summary>
    public void ApplyProcessing()
    {
        if (_proc == null) return;
        _proc.NoiseSuppression = NoiseSuppression;
        _proc.NoiseGate = NoiseGate;
    }

    // ---------- Отправка (поток микрофона) ----------

    private void OnMicFrame(short[] pcm)
    {
        IReadOnlyList<short[]> frames;
        IOpusEncoder? enc;
        lock (_micLock)
        {
            enc = _enc;
            var proc = _proc;
            if (!_active || enc == null || proc == null) return;
            // Шумодав + автогромкость + гейт (и при выключенном микрофоне, чтобы фильтры не «остывали»)
            frames = proc.Process(pcm);
        }
        if (Muted || frames.Count == 0) return;

        foreach (var f in frames)
        {
            if (Rms(f) > SpeakingRms) Interlocked.Exchange(ref _lastVoiceOutTicks, DateTime.Now.Ticks);

            int len = enc.Encode(f, Frame, _encBuf, _encBuf.Length);
            if (len <= 0) continue;

            var pkt = new byte[3 + len];
            pkt[0] = Proto.Voice;
            pkt[1] = (byte)_seqOut;
            pkt[2] = (byte)(_seqOut >> 8);
            Buffer.BlockCopy(_encBuf, 0, pkt, 3, len);
            _seqOut++;

            _net.Send(_peer, pkt, P2PSend.Unreliable);
        }
    }

    // ---------- Приём (сетевой поток) ----------

    /// <summary>Собеседник вернулся в звонок с новым потоком (нумерация с нуля) — начинаем приём заново.</summary>
    public void ResetIncoming()
    {
        lock (_decLock)
        {
            _lastSeqIn = -1;
            _dec?.ResetState();
        }
        _playback.Clear();
    }

    private void OnVoicePacket(SteamId from, byte[] data)
    {
        if (!_active || from != _peer || data.Length < 4) return;
        Interlocked.Exchange(ref _lastPacketInTicks, DateTime.Now.Ticks);

        lock (_decLock)
        {
            if (_dec == null) return;
            int seq = data[1] | (data[2] << 8);
            var opus = new ReadOnlySpan<byte>(data, 3, data.Length - 3);

            if (_lastSeqIn >= 0)
            {
                int gap = (ushort)(seq - _lastSeqIn);
                if (gap == 0 || gap > 30000) return; // дубликат или опоздавший пакет

                int missing = gap - 1;
                if (missing is > 0 and <= 5)
                {
                    // Пропущенные кадры: последний восстанавливаем из FEC текущего пакета, остальные — PLC
                    for (int i = 0; i < missing - 1; i++) DecodeAndQueue(ReadOnlySpan<byte>.Empty, fec: false);
                    DecodeAndQueue(opus, fec: true);
                }
            }
            _lastSeqIn = seq;
            DecodeAndQueue(opus, fec: false);
        }
    }

    private void DecodeAndQueue(ReadOnlySpan<byte> opus, bool fec)
    {
        int samples = _dec!.Decode(opus, _decBuf, Frame, fec);
        if (samples <= 0) return;

        if (Rms(_decBuf.AsSpan(0, samples)) > SpeakingRms) Interlocked.Exchange(ref _lastVoiceInTicks, DateTime.Now.Ticks);

        Buffer.BlockCopy(_decBuf, 0, _pcmBytes, 0, samples * 2);
        _playback.Add(_pcmBytes, 0, samples * 2);
    }

    private static double Rms(ReadOnlySpan<short> s)
    {
        if (s.Length == 0) return 0;
        double sum = 0;
        foreach (var v in s) sum += (double)v * v;
        return Math.Sqrt(sum / s.Length);
    }

    public void Dispose()
    {
        Stop();
        _net.VoiceReceived -= OnVoicePacket;
        _out.Dispose();
    }
}
