using NAudio.Wave;

namespace SteamCall.Audio;

/// <summary>Регулятор громкости для 16-битного PCM: 0 … 2 (до 200%), с ограничением без треска.</summary>
internal sealed class GainProvider : IWaveProvider
{
    private readonly IWaveProvider _src;
    private volatile float _gain = 1f;

    public GainProvider(IWaveProvider src) => _src = src;

    public WaveFormat WaveFormat => _src.WaveFormat;

    public float Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, 0f, 2f);
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        int n = _src.Read(buffer, offset, count);
        float g = _gain;
        if (Math.Abs(g - 1f) < 0.005f) return n;

        for (int i = offset; i + 1 < offset + n; i += 2)
        {
            float v = (short)(buffer[i] | (buffer[i + 1] << 8)) * g;
            if (v > 28000) v = 28000 + (v - 28000) * 0.2f;       // мягкое ограничение
            else if (v < -28000) v = -28000 + (v + 28000) * 0.2f;
            short s = (short)Math.Clamp(v, short.MinValue, short.MaxValue);
            buffer[i] = (byte)s;
            buffer[i + 1] = (byte)(s >> 8);
        }
        return n;
    }
}
