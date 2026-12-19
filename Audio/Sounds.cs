using NAudio.Wave;

namespace SteamCall.Audio;

/// <summary>
/// Звуки звонка (сгенерированы ElevenLabs Sound Effects, лежат в Assets/Sounds и вшиты в exe):
/// гудок исходящего вызова, мелодия входящего, новое сообщение, конец звонка.
/// </summary>
internal sealed class Sounds : IDisposable
{
    public enum Kind { Ringback, Ringtone, Message, Hangup }

    private readonly Dictionary<Kind, (byte[] Pcm, WaveFormat Format)> _clips = new();
    private WaveOutEvent? _loopOut;
    private Kind? _looping;

    public bool Enabled { get; set; } = true;

    public Sounds()
    {
        foreach (var k in Enum.GetValues<Kind>())
        {
            try { _clips[k] = Decode(k); } catch { /* без звука, но без падения */ }
        }
    }

    private static (byte[], WaveFormat) Decode(Kind k)
    {
        var asm = typeof(Sounds).Assembly;
        var name = asm.GetManifestResourceNames().First(n => n.EndsWith($".{k.ToString().ToLowerInvariant()}.mp3"));
        using var res = asm.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        res.CopyTo(ms);
        ms.Position = 0;
        using var reader = new Mp3FileReader(ms);
        using var pcm = new MemoryStream();
        reader.CopyTo(pcm);
        return (pcm.ToArray(), reader.WaveFormat);
    }

    public TimeSpan? Duration(Kind k) =>
        _clips.TryGetValue(k, out var c) ? TimeSpan.FromSeconds((double)c.Pcm.Length / c.Format.AverageBytesPerSecond) : null;

    /// <summary>Короткий звук один раз.</summary>
    public void Play(Kind k)
    {
        if (!Enabled || !_clips.TryGetValue(k, out var clip)) return;
        var outDev = new WaveOutEvent();
        outDev.Init(new RawSourceWaveStream(new MemoryStream(clip.Pcm), clip.Format));
        outDev.PlaybackStopped += (_, _) => outDev.Dispose();
        outDev.Play();
    }

    /// <summary>Играть по кругу (гудки), пока не вызван StopLoop.</summary>
    public void Loop(Kind k)
    {
        if (_looping == k) return;
        StopLoop();
        if (!Enabled || !_clips.TryGetValue(k, out var clip)) return;

        _looping = k;
        _loopOut = new WaveOutEvent();
        _loopOut.Init(new LoopStream(clip.Pcm, clip.Format, pauseMs: k == Kind.Ringback ? 600 : 900));
        _loopOut.Play();
    }

    public void StopLoop()
    {
        _looping = null;
        var o = _loopOut;
        _loopOut = null;
        if (o == null) return;
        try { o.Stop(); } catch { }
        o.Dispose();
    }

    public void Dispose() => StopLoop();

    /// <summary>Клип + пауза, бесконечно.</summary>
    private sealed class LoopStream : IWaveProvider
    {
        private readonly byte[] _data;
        private int _pos;
        public WaveFormat WaveFormat { get; }

        public LoopStream(byte[] pcm, WaveFormat format, int pauseMs)
        {
            WaveFormat = format;
            var pause = format.AverageBytesPerSecond * pauseMs / 1000;
            pause -= pause % format.BlockAlign;
            _data = new byte[pcm.Length + pause];
            Buffer.BlockCopy(pcm, 0, _data, 0, pcm.Length);
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = Math.Min(count - done, _data.Length - _pos);
                Buffer.BlockCopy(_data, _pos, buffer, offset + done, n);
                done += n;
                _pos = (_pos + n) % _data.Length;
            }
            return count;
        }
    }
}
