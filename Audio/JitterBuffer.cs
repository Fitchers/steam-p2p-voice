using NAudio.Wave;

namespace SteamCall.Audio;

/// <summary>
/// Буфер воспроизведения против рывков сети (jitter buffer) для 16-бит моно PCM.
/// Перед стартом (и после опустошения) копит targetMs звука и только потом играет —
/// так неровно приходящие пакеты сливаются в непрерывный поток.
/// Если задержка выросла больше maxMs — плавно ужимает её обратно до targetMs.
/// </summary>
internal sealed class JitterBuffer : IWaveProvider
{
    private readonly object _lock = new();
    private readonly byte[] _buf;
    private readonly int _target;
    private readonly int _max;
    private int _read;
    private int _count;
    private bool _buffering = true;

    public WaveFormat WaveFormat { get; }

    public JitterBuffer(WaveFormat format, int targetMs, int maxMs)
    {
        WaveFormat = format;
        var bps = format.AverageBytesPerSecond;
        _buf = new byte[bps * 2]; // до 2 секунд
        _target = Even(bps * targetMs / 1000);
        _max = Even(bps * maxMs / 1000);
    }

    public TimeSpan Buffered
    {
        get { lock (_lock) return TimeSpan.FromSeconds((double)_count / WaveFormat.AverageBytesPerSecond); }
    }

    public void Add(byte[] data, int offset, int count)
    {
        count = Even(count);
        if (count <= 0) return;

        lock (_lock)
        {
            if (count > _buf.Length) { offset += count - _buf.Length; count = _buf.Length; }

            // места не хватает — выкидываем самое старое
            var overflow = _count + count - _buf.Length;
            if (overflow > 0) Skip(Even(overflow + 1));

            var write = (_read + _count) % _buf.Length;
            var first = Math.Min(count, _buf.Length - write);
            Buffer.BlockCopy(data, offset, _buf, write, first);
            if (count > first) Buffer.BlockCopy(data, offset + first, _buf, 0, count - first);
            _count += count;

            // накопилась лишняя задержка (например, после подвисания сети) — догоняем
            if (_count > _max) Skip(_count - _target);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (_buffering && _count >= _target) _buffering = false;

            var n = _buffering ? 0 : Math.Min(count, _count);
            if (n > 0)
            {
                var first = Math.Min(n, _buf.Length - _read);
                Buffer.BlockCopy(_buf, _read, buffer, offset, first);
                if (n > first) Buffer.BlockCopy(_buf, 0, buffer, offset + first, n - first);
                _read = (_read + n) % _buf.Length;
                _count -= n;
            }

            if (n < count)
            {
                Array.Clear(buffer, offset + n, count - n); // тишина
                if (!_buffering && n < count) _buffering = true; // опустели — снова копим запас
            }
            return count; // для WaveOut поток бесконечный
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _read = 0;
            _count = 0;
            _buffering = true;
        }
    }

    private void Skip(int bytes)
    {
        bytes = Math.Min(Even(bytes), _count);
        _read = (_read + bytes) % _buf.Length;
        _count -= bytes;
    }

    private static int Even(int v) => v & ~1;
}
