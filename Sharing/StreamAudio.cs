using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;
using NAudio.Wave;
using Steamworks;
using SteamCall.Audio;
using SteamCall.Net;

namespace SteamCall.Sharing;

/// <summary>
/// Захват всего звука компьютера, КРОМЕ звука самого SteamCall (голос собеседника, гудки),
/// через process loopback Windows 10 2004+/11. Иначе собеседник слышал бы сам себя в трансляции.
/// Формат: 48 кГц, стерео, 16 бит.
/// </summary>
internal sealed class ProcessLoopbackCapture : IDisposable
{
    public const int Rate = 48000, Channels = 2;

    public event Action<byte[], int>? DataAvailable; // поток захвата

    private Thread? _thread;
    private volatile bool _running;
    private Exception? _error;
    private readonly ManualResetEventSlim _started = new();

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "SteamCall stream audio", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_started.Wait(5000)) { _running = false; throw new TimeoutException("Захват звука не запустился"); }
        if (_error != null) { _running = false; throw _error; }
    }

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        try
        {
            client = Activate();

            var wfx = new WaveFormatEx
            {
                wFormatTag = 1, nChannels = Channels, nSamplesPerSec = Rate,
                wBitsPerSample = 16, nBlockAlign = Channels * 2, nAvgBytesPerSec = Rate * Channels * 2
            };
            const uint loopback = 0x00020000, autoConvert = 0x80000000, srcQuality = 0x08000000;
            Marshal.ThrowExceptionForHR(client.Initialize(0 /* shared */, loopback | autoConvert | srcQuality, 2_000_000, 0, ref wfx, IntPtr.Zero));

            var iidCapture = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
            Marshal.ThrowExceptionForHR(client.GetService(ref iidCapture, out var svc));
            capture = (IAudioCaptureClient)svc;
            Marshal.ThrowExceptionForHR(client.Start());
            _started.Set();

            var buf = new byte[Rate * Channels * 2];
            while (_running)
            {
                Thread.Sleep(10);
                while (capture.GetNextPacketSize(out var frames) == 0 && frames > 0)
                {
                    Marshal.ThrowExceptionForHR(capture.GetBuffer(out var data, out var n, out var flags, out _, out _));
                    int bytes = (int)n * Channels * 2;
                    if (bytes > buf.Length) bytes = buf.Length;
                    if ((flags & 0x2) != 0) Array.Clear(buf, 0, bytes); // AUDCLNT_BUFFERFLAGS_SILENT
                    else Marshal.Copy(data, buf, 0, bytes);
                    capture.ReleaseBuffer(n);
                    DataAvailable?.Invoke(buf, bytes);
                }
            }
            client.Stop();
        }
        catch (Exception e)
        {
            _error ??= e;
            _started.Set();
        }
        finally
        {
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
        }
    }

    /// <summary>ActivateAudioInterfaceAsync("VAD\Process_Loopback") с исключением нашего процесса.</summary>
    private static IAudioClient Activate()
    {
        var p = new AudioClientActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)Environment.ProcessId,
            ProcessLoopbackMode = 1 // PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE
        };
        int size = Marshal.SizeOf<AudioClientActivationParams>();
        var pParams = Marshal.AllocHGlobal(size);
        var pVariant = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.StructureToPtr(p, pParams, false);
            // PROPVARIANT { vt = VT_BLOB; blob = { cbSize, pBlobData } }
            for (int i = 0; i < 24; i++) Marshal.WriteByte(pVariant, i, 0);
            Marshal.WriteInt16(pVariant, 0, 65);
            Marshal.WriteInt32(pVariant, 8, size);
            Marshal.WriteIntPtr(pVariant, 16, pParams);

            var handler = new CompletionHandler();
            var iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iidAudioClient, pVariant, handler, out _));
            if (!handler.Done.Wait(5000)) throw new TimeoutException("Активация захвата звука зависла");
            Marshal.ThrowExceptionForHR(handler.Result);
            return (IAudioClient)handler.Client!;
        }
        finally
        {
            Marshal.FreeHGlobal(pVariant);
            Marshal.FreeHGlobal(pParams);
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);
    }

    // ---------- COM ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams { public int ActivationType; public uint TargetProcessId; public int ProcessLoopbackMode; }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag; public ushort nChannels; public int nSamplesPerSec; public int nAvgBytesPerSec;
        public ushort nBlockAlign; public ushort wBitsPerSample; public ushort cbSize;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid riid,
        IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new();
        public int Result = unchecked((int)0x80004005);
        public object? Client;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try
            {
                op.GetActivateResult(out var hr, out var iface);
                Result = hr;
                Client = iface;
            }
            catch (Exception e) { Result = e.HResult; }
            finally { Done.Set(); }
            return 0;
        }
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, ref WaveFormatEx format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long def, out long min);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}

/// <summary>Отправка звука трансляции: Opus стерео 48 кГц, 96 кбит/с, кадры 20 мс. Тишину не шлём.</summary>
internal sealed class StreamAudioSender : IDisposable
{
    private const int FrameSamples = 960; // 20 мс на канал
    private readonly Transport _net;
    private readonly SteamId _peer;
    private readonly ProcessLoopbackCapture _capture = new();
    private readonly IOpusEncoder _enc;
    private readonly short[] _frame = new short[FrameSamples * 2];
    private readonly byte[] _out = new byte[1200];
    private int _fill;
    private ushort _seq;

    public StreamAudioSender(Transport net, SteamId peer)
    {
        _net = net;
        _peer = peer;
        _enc = OpusCodecFactory.CreateEncoder(ProcessLoopbackCapture.Rate, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
        _enc.Bitrate = 96000;
        _enc.Complexity = 5;
        _enc.UseVBR = true;
        _capture.DataAvailable += OnData;
        _capture.Start(); // бросает исключение, если Windows не поддерживает
    }

    private void OnData(byte[] buf, int bytes)
    {
        for (int i = 0; i + 1 < bytes; i += 2)
        {
            _frame[_fill++] = (short)(buf[i] | (buf[i + 1] << 8));
            if (_fill < _frame.Length) continue;
            _fill = 0;

            bool silent = true;
            foreach (var s in _frame) if (s > 8 || s < -8) { silent = false; break; }
            if (silent) continue;

            int len = _enc.Encode(_frame, FrameSamples, _out, _out.Length);
            if (len <= 0) continue;
            var pkt = new byte[3 + len];
            pkt[0] = Proto.ScreenAudio;
            pkt[1] = (byte)_seq;
            pkt[2] = (byte)(_seq >> 8);
            Buffer.BlockCopy(_out, 0, pkt, 3, len);
            _seq++;
            _net.Send(_peer, pkt, P2PSend.Unreliable);
        }
    }

    public void Dispose() => _capture.Dispose();
}

/// <summary>Приём и воспроизведение звука трансляции со своим регулятором громкости.</summary>
internal sealed class StreamAudioReceiver : IDisposable
{
    private readonly JitterBuffer _buffer = new(new WaveFormat(ProcessLoopbackCapture.Rate, 16, 2), 100, 300);
    private readonly GainProvider _gain;
    private readonly WaveOutEvent _out = new() { DesiredLatency = 100, NumberOfBuffers = 3 };
    private readonly IOpusDecoder _dec = OpusCodecFactory.CreateDecoder(ProcessLoopbackCapture.Rate, 2);
    private readonly short[] _pcm = new short[960 * 2 * 6];
    private readonly byte[] _bytes = new byte[960 * 2 * 6 * 2];
    private readonly object _lock = new();
    private int _lastSeq = -1;
    private long _lastTicks;

    public volatile bool Active;
    public SteamId Peer { get; set; }

    public float Volume { get => _gain.Gain; set => _gain.Gain = value; }
    public bool HasSound => DateTime.Now.Ticks - Interlocked.Read(ref _lastTicks) < TimeSpan.TicksPerSecond;

    public StreamAudioReceiver()
    {
        _gain = new GainProvider(_buffer);
        _out.Init(_gain);
        _out.Play();
    }

    /// <summary>Пакет звука (сетевой поток).</summary>
    public void OnPacket(SteamId from, byte[] data)
    {
        if (!Active || from != Peer || data.Length < 4) return;
        lock (_lock)
        {
            int seq = data[1] | (data[2] << 8);
            if (_lastSeq >= 0)
            {
                int gap = (ushort)(seq - _lastSeq);
                if (gap == 0 || gap > 30000) return;
                if (gap is > 1 and <= 4)
                    for (int i = 0; i < gap - 1; i++) Queue(_dec.Decode(ReadOnlySpan<byte>.Empty, _pcm, 960, false));
            }
            _lastSeq = seq;
            Queue(_dec.Decode(new ReadOnlySpan<byte>(data, 3, data.Length - 3), _pcm, 960, false));
            Interlocked.Exchange(ref _lastTicks, DateTime.Now.Ticks);
        }
    }

    private void Queue(int samplesPerChannel)
    {
        if (samplesPerChannel <= 0) return;
        int bytes = samplesPerChannel * 2 * 2;
        Buffer.BlockCopy(_pcm, 0, _bytes, 0, bytes);
        _buffer.Add(_bytes, 0, bytes);
    }

    public void Reset()
    {
        lock (_lock) { _lastSeq = -1; _buffer.Clear(); _dec.ResetState(); }
    }

    public void Dispose() => _out.Dispose();
}
