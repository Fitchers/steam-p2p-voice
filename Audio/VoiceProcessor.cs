using System.Runtime.InteropServices;

namespace SteamCall.Audio;

/// <summary>
/// Обработка микрофона «как в Discord»:
///  1) RNNoise — нейросетевое шумоподавление (шипение, гул, вентилятор, клавиатура);
///  2) автогромкость — тихий голос подтягивается, громкий не перегружается;
///  3) шумовой гейт по детектору речи RNNoise — пока вы молчите, в сеть ничего не уходит.
/// Вход/выход: кадры 20 мс, 16 кГц. RNNoise работает на 48 кГц, поэтому внутри передискретизация ×3.
/// </summary>
internal sealed class VoiceProcessor : IDisposable
{
    private const int Frame16 = MicCapture.FrameSamples;  // 320
    private const int Frame48 = Frame16 * 3;              // 960
    private const int RnnFrame = 480;                     // 10 мс @ 48 кГц

    private const float VadOpen = 0.60f;      // уверенность «это речь», чтобы открыть гейт
    private const float VadKeep = 0.25f;      // пока выше — держим открытым
    private const int HangoverFrames = 15;    // 300 мс после конца речи
    private const float AgcTarget = 4000f;    // целевой RMS речи
    private const float AgcMaxGain = 4f, AgcMinGain = 0.5f;

    private readonly IntPtr _rnn;
    private readonly Fir _up = new(Kernel, 3f);
    private readonly Fir _down = new(Kernel, 1f);
    private readonly float[] _buf48 = new float[Frame48];
    private readonly float[] _rnnIn = new float[RnnFrame];
    private readonly float[] _rnnOut = new float[RnnFrame];
    private short[]? _prevFrame;
    private int _hangover;
    private float _gain = 1f;

    public bool NoiseSuppression { get; set; } = true;
    public bool NoiseGate { get; set; } = true;
    public bool RnnAvailable => _rnn != IntPtr.Zero;
    public float LastVad { get; private set; }

    public VoiceProcessor()
    {
        try { _rnn = rnnoise_create(IntPtr.Zero); }
        catch { _rnn = IntPtr.Zero; } // нет rnnoise.dll — работаем без шумодава
    }

    /// <summary>
    /// Обработать кадр. Возвращает кадры к отправке (0, 1 или 2 — при открытии гейта
    /// отправляем и предыдущий кадр, чтобы не съесть начало слова).
    /// </summary>
    public IReadOnlyList<short[]> Process(short[] frame16)
    {
        float vad = 1f;
        short[] outFrame = frame16;

        if (NoiseSuppression && _rnn != IntPtr.Zero)
        {
            // 16 → 48 кГц (вставка нулей + НЧ-фильтр)
            for (int i = 0; i < Frame16; i++)
            {
                _buf48[i * 3] = _up.Push(frame16[i]);
                _buf48[i * 3 + 1] = _up.Push(0);
                _buf48[i * 3 + 2] = _up.Push(0);
            }

            // RNNoise по 10 мс
            vad = 0;
            for (int part = 0; part < Frame48 / RnnFrame; part++)
            {
                Array.Copy(_buf48, part * RnnFrame, _rnnIn, 0, RnnFrame);
                vad = Math.Max(vad, rnnoise_process_frame(_rnn, _rnnOut, _rnnIn));
                Array.Copy(_rnnOut, 0, _buf48, part * RnnFrame, RnnFrame);
            }

            // 48 → 16 кГц (НЧ-фильтр + прореживание)
            outFrame = new short[Frame16];
            for (int i = 0; i < Frame16; i++)
            {
                _down.Push(_buf48[i * 3]);
                _down.Push(_buf48[i * 3 + 1]);
                outFrame[i] = Clamp(_down.Push(_buf48[i * 3 + 2]));
            }
        }
        LastVad = vad;

        ApplyAgc(outFrame, vad);

        if (!NoiseGate || _rnn == IntPtr.Zero || !NoiseSuppression)
        {
            _prevFrame = outFrame;
            return [outFrame];
        }

        bool wasOpen = _hangover > 0;
        if (vad >= VadOpen || (wasOpen && vad >= VadKeep)) _hangover = HangoverFrames;
        else if (_hangover > 0) _hangover--;

        var prev = _prevFrame;
        _prevFrame = outFrame;

        if (_hangover <= 0) return [];
        if (!wasOpen && prev != null) return [prev, outFrame]; // начало фразы
        return [outFrame];
    }

    /// <summary>Мягкая автогромкость: подстраиваемся только на речи, медленно.</summary>
    private void ApplyAgc(short[] f, float vad)
    {
        if (vad > 0.8f)
        {
            double sum = 0;
            foreach (var s in f) sum += (double)s * s;
            var rms = (float)Math.Sqrt(sum / f.Length);
            if (rms > 200)
            {
                var want = Math.Clamp(AgcTarget / rms, AgcMinGain, AgcMaxGain);
                _gain += (want - _gain) * (want < _gain ? 0.2f : 0.03f); // вниз быстро, вверх медленно
            }
        }
        if (Math.Abs(_gain - 1f) < 0.01f) return;
        for (int i = 0; i < f.Length; i++)
        {
            float v = f[i] * _gain;
            // мягкий ограничитель вместо жёсткого клиппинга
            if (v > 24000) v = 24000 + (v - 24000) * 0.25f;
            else if (v < -24000) v = -24000 + (v + 24000) * 0.25f;
            f[i] = Clamp(v);
        }
    }

    private static short Clamp(float v) => (short)Math.Clamp(MathF.Round(v), short.MinValue, short.MaxValue);

    public void Dispose()
    {
        if (_rnn != IntPtr.Zero) rnnoise_destroy(_rnn);
    }

    // ---------- НЧ-фильтр для передискретизации ×3 (окно Блэкмана, срез 7.2 кГц при 48 кГц) ----------

    private static readonly float[] Kernel = BuildKernel(63, 7200f / 48000f);

    private static float[] BuildKernel(int taps, float fc)
    {
        var k = new float[taps];
        int m = taps - 1;
        double sum = 0;
        for (int i = 0; i < taps; i++)
        {
            double x = i - m / 2.0;
            double sinc = x == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
            double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / m) + 0.08 * Math.Cos(4 * Math.PI * i / m);
            k[i] = (float)(sinc * w);
            sum += k[i];
        }
        for (int i = 0; i < taps; i++) k[i] = (float)(k[i] / sum);
        return k;
    }

    private sealed class Fir
    {
        private readonly float[] _k;
        private readonly float[] _hist;
        private readonly float _gain;
        private int _pos;

        public Fir(float[] kernel, float gain)
        {
            _k = kernel;
            _hist = new float[kernel.Length];
            _gain = gain;
        }

        public float Push(float x)
        {
            _hist[_pos] = x;
            float acc = 0;
            int idx = _pos;
            for (int i = 0; i < _k.Length; i++)
            {
                acc += _k[i] * _hist[idx];
                if (--idx < 0) idx = _hist.Length - 1;
            }
            if (++_pos == _hist.Length) _pos = 0;
            return acc * _gain;
        }
    }

    // ---------- rnnoise.dll (Xiph RNNoise, MIT) ----------

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern void rnnoise_destroy(IntPtr st);

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern float rnnoise_process_frame(IntPtr st, float[] output, float[] input);
}
