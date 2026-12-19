using System.Runtime.InteropServices;
using NAudio.Wave;

namespace SteamCall.Audio;

/// <summary>Источник микрофона: выдаёт кадры по 20 мс, 16 кГц, моно, 16 бит.</summary>
internal interface IMicCapture : IDisposable
{
    event Action<short[]>? FrameReady; // поток захвата
    bool EchoCancellation { get; }
    void Start();
}

internal static class MicCapture
{
    public const int SampleRate = 16000;
    public const int FrameSamples = 320; // 20 мс

    /// <summary>Сначала пробуем захват с эхоподавлением Windows, если не вышло — обычный микрофон.</summary>
    public static IMicCapture Create(out string? warning)
    {
        warning = null;
        try
        {
            var aec = new EchoCancelCapture();
            aec.Start();
            return aec;
        }
        catch (Exception e)
        {
            warning = "Эхоподавление недоступно (" + e.Message + ") — используйте наушники";
        }

        var plain = new PlainCapture();
        plain.Start();
        return plain;
    }
}

/// <summary>Нарезает поток сэмплов на кадры по 20 мс.</summary>
internal sealed class FrameSlicer
{
    private readonly short[] _frame = new short[MicCapture.FrameSamples];
    private int _fill;
    private readonly Action<short[]> _emit;

    public FrameSlicer(Action<short[]> emit) => _emit = emit;

    public void Push(byte[] pcm16, int bytes)
    {
        for (int i = 0; i + 1 < bytes; i += 2)
        {
            _frame[_fill++] = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            if (_fill == _frame.Length)
            {
                _emit((short[])_frame.Clone());
                _fill = 0;
            }
        }
    }
}

/// <summary>
/// Микрофон с эхоподавлением через Voice Capture DSP Windows (CLSID_CWMAudioAEC).
/// В режиме SINGLE_CHANNEL_AEC DSP сам захватывает микрофон и «слушает» устройство вывода по умолчанию,
/// вычитая из микрофона всё, что играет из динамиков (голос собеседника, гудки, игры).
/// Плюс шумоподавление.
/// </summary>
internal sealed class EchoCancelCapture : IMicCapture
{
    public event Action<short[]>? FrameReady;
    public bool EchoCancellation => true;

    private static readonly Guid ClsidAec = new("745057c7-f353-4f2d-a7ee-58434477730e");
    private static readonly Guid AecProps = new("6f52c567-0360-4bd2-9617-ccbf1421c939");
    private const uint PidSystemMode = 2, PidSourceMode = 3, PidFeatureMode = 5, PidNs = 8, PidAgc = 9, PidAes = 10, PidNoiseFill = 13;

    /// <summary>Необязательные настройки DSP, которые не удалось применить (для самопроверки).</summary>
    public IReadOnlyList<string> SkippedSettings { get; private set; } = [];

    private Thread? _thread;
    private volatile bool _running;
    private Exception? _initError;
    private readonly ManualResetEventSlim _initDone = new();

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "SteamCall mic (AEC)", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        if (!_initDone.Wait(TimeSpan.FromSeconds(5))) { _running = false; throw new TimeoutException("DSP не запустился"); }
        if (_initError != null) { _running = false; throw _initError; }
    }

    private void Run()
    {
        object? com = null;
        IMediaObject? dmo = null;
        OutputBuffer? outBuf = null;
        IntPtr outBufPtr = IntPtr.Zero;
        bool allocated = false;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidAec, throwOnError: true)!)!;
            var props = (IPropertyStore)com;
            SetInt(props, PidSystemMode, 0);        // SINGLE_CHANNEL_AEC
            SetBool(props, PidSourceMode, true);    // DSP сам захватывает звук
            // Необязательные настройки: если какая-то не применится, эхоподавление всё равно работает
            var notes = new List<string>();
            void Try(string what, Action set) { try { set(); } catch { notes.Add(what); } }
            Try("feature mode", () => SetBool(props, PidFeatureMode, true)); // разрешаем свои настройки:
            Try("ns", () => SetInt(props, PidNs, 1));                       //   шумоподавление Windows
            Try("agc", () => SetBool(props, PidAgc, false));                //   без авто-громкости (уровень микрофона в системе не трогаем)
            Try("aes", () => SetInt(props, PidAes, 1));                     //   доп. подавление остаточного эха (громкие динамики)
            Try("noise fill", () => SetBool(props, PidNoiseFill, false));   //   без «комфортного шума» (давал шипение)
            SkippedSettings = notes;

            dmo = (IMediaObject)com;
            SetOutputPcm(dmo, MicCapture.SampleRate);
            Marshal.ThrowExceptionForHR(dmo.AllocateStreamingResources());
            allocated = true;

            outBuf = new OutputBuffer(MicCapture.SampleRate * 2); // до 1 с
            outBufPtr = Marshal.GetComInterfaceForObject<OutputBuffer, IMediaBuffer>(outBuf);
            var bytes = new byte[MicCapture.SampleRate * 2];
            var slicer = new FrameSlicer(f => FrameReady?.Invoke(f));

            // Первый вызов — проверка, что DSP реально работает
            var odb = new DmoOutputDataBuffer { pBuffer = outBufPtr };
            int hr = dmo.ProcessOutput(0, 1, ref odb, out _);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            _initDone.Set();

            while (_running)
            {
                do
                {
                    outBuf.Length = 0;
                    odb = new DmoOutputDataBuffer { pBuffer = outBufPtr };
                    hr = dmo.ProcessOutput(0, 1, ref odb, out _);
                    if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                    int len = outBuf.Length;
                    if (len > 0)
                    {
                        Marshal.Copy(outBuf.Data, bytes, 0, len);
                        slicer.Push(bytes, len);
                    }
                } while ((odb.dwStatus & 0x01000000 /* INCOMPLETE */) != 0 && _running);

                Thread.Sleep(10);
            }
        }
        catch (Exception e)
        {
            _initError ??= e;
            _initDone.Set();
        }
        finally
        {
            try { if (allocated) dmo?.FreeStreamingResources(); } catch { }
            if (outBufPtr != IntPtr.Zero) Marshal.Release(outBufPtr);
            outBuf?.Dispose();
            if (com != null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
        }
    }

    private static void SetOutputPcm(IMediaObject dmo, int rate)
    {
        // WAVEFORMATEX: PCM, моно, 16 бит
        var wfx = Marshal.AllocCoTaskMem(18);
        try
        {
            Marshal.WriteInt16(wfx, 0, 1);            // wFormatTag = PCM
            Marshal.WriteInt16(wfx, 2, 1);            // nChannels
            Marshal.WriteInt32(wfx, 4, rate);         // nSamplesPerSec
            Marshal.WriteInt32(wfx, 8, rate * 2);     // nAvgBytesPerSec
            Marshal.WriteInt16(wfx, 12, 2);           // nBlockAlign
            Marshal.WriteInt16(wfx, 14, 16);          // wBitsPerSample
            Marshal.WriteInt16(wfx, 16, 0);           // cbSize

            var mt = new DmoMediaType
            {
                majortype = new Guid("73647561-0000-0010-8000-00AA00389B71"), // MEDIATYPE_Audio
                subtype = new Guid("00000001-0000-0010-8000-00AA00389B71"),   // MEDIASUBTYPE_PCM
                bFixedSizeSamples = 1,
                lSampleSize = 2,
                formattype = new Guid("05589f81-c356-11ce-bf01-00aa0055595a"), // FORMAT_WaveFormatEx
                cbFormat = 18,
                pbFormat = wfx
            };
            Marshal.ThrowExceptionForHR(dmo.SetOutputType(0, ref mt, 0));
        }
        finally
        {
            Marshal.FreeCoTaskMem(wfx);
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1000);
    }

    // ---------- COM: IPropertyStore ----------

    private static void SetInt(IPropertyStore ps, uint pid, int value)
    {
        var key = new PropertyKey { fmtid = AecProps, pid = pid };
        var pv = new PropVariant { vt = 3 /* VT_I4 */, intVal = value };
        Marshal.ThrowExceptionForHR(ps.SetValue(ref key, ref pv));
    }

    private static void SetBool(IPropertyStore ps, uint pid, bool value)
    {
        var key = new PropertyKey { fmtid = AecProps, pid = pid };
        var pv = new PropVariant { vt = 11 /* VT_BOOL */, boolVal = (short)(value ? -1 : 0) };
        Marshal.ThrowExceptionForHR(ps.SetValue(ref key, ref pv));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int intVal;
        [FieldOffset(8)] public short boolVal;
    }

    // ---------- COM: DMO ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct DmoMediaType
    {
        public Guid majortype, subtype;
        public int bFixedSizeSamples, bTemporalCompression;
        public uint lSampleSize;
        public Guid formattype;
        public IntPtr pUnk;
        public uint cbFormat;
        public IntPtr pbFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DmoOutputDataBuffer
    {
        public IntPtr pBuffer;
        public uint dwStatus;
        public long rtTimestamp, rtTimelength;
    }

    [ComImport, Guid("d8ad0f58-5494-4102-97c5-ec798e59bcf4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaObject
    {
        [PreserveSig] int GetStreamCount(out uint inputs, out uint outputs);
        [PreserveSig] int GetInputStreamInfo(uint index, out uint flags);
        [PreserveSig] int GetOutputStreamInfo(uint index, out uint flags);
        [PreserveSig] int GetInputType(uint index, uint typeIndex, IntPtr pmt);
        [PreserveSig] int GetOutputType(uint index, uint typeIndex, IntPtr pmt);
        [PreserveSig] int SetInputType(uint index, IntPtr pmt, uint flags);
        [PreserveSig] int SetOutputType(uint index, ref DmoMediaType pmt, uint flags);
        [PreserveSig] int GetInputCurrentType(uint index, IntPtr pmt);
        [PreserveSig] int GetOutputCurrentType(uint index, IntPtr pmt);
        [PreserveSig] int GetInputSizeInfo(uint index, out uint size, out uint lookahead, out uint alignment);
        [PreserveSig] int GetOutputSizeInfo(uint index, out uint size, out uint alignment);
        [PreserveSig] int GetInputMaxLatency(uint index, out long latency);
        [PreserveSig] int SetInputMaxLatency(uint index, long latency);
        [PreserveSig] int Flush();
        [PreserveSig] int Discontinuity(uint index);
        [PreserveSig] int AllocateStreamingResources();
        [PreserveSig] int FreeStreamingResources();
        [PreserveSig] int GetInputStatus(uint index, out uint flags);
        [PreserveSig] int ProcessInput(uint index, IntPtr buffer, uint flags, long time, long timeLength);
        [PreserveSig] int ProcessOutput(uint flags, uint count, ref DmoOutputDataBuffer buffers, out uint status);
        [PreserveSig] int Lock(int lockFlag);
    }

    [ComImport, Guid("59eff8b9-938c-4a26-82f2-95cb84cdc837"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMediaBuffer
    {
        [PreserveSig] int SetLength(uint length);
        [PreserveSig] int GetMaxLength(IntPtr pMaxLength);
        [PreserveSig] int GetBufferAndLength(IntPtr ppBuffer, IntPtr pcbLength);
    }

    /// <summary>Буфер вывода DSP в неуправляемой памяти.</summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class OutputBuffer : IMediaBuffer, IDisposable
    {
        public IntPtr Data { get; }
        public int Capacity { get; }
        public int Length { get; set; }

        public OutputBuffer(int capacity)
        {
            Capacity = capacity;
            Data = Marshal.AllocHGlobal(capacity);
        }

        public int SetLength(uint length)
        {
            if (length > Capacity) return unchecked((int)0x80070057); // E_INVALIDARG
            Length = (int)length;
            return 0;
        }

        public int GetMaxLength(IntPtr pMaxLength)
        {
            if (pMaxLength != IntPtr.Zero) Marshal.WriteInt32(pMaxLength, Capacity);
            return 0;
        }

        public int GetBufferAndLength(IntPtr ppBuffer, IntPtr pcbLength)
        {
            if (ppBuffer != IntPtr.Zero) Marshal.WriteIntPtr(ppBuffer, Data);
            if (pcbLength != IntPtr.Zero) Marshal.WriteInt32(pcbLength, Length);
            return 0;
        }

        public void Dispose() => Marshal.FreeHGlobal(Data);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }
}

/// <summary>Обычный микрофон без эхоподавления (запасной вариант).</summary>
internal sealed class PlainCapture : IMicCapture
{
    public event Action<short[]>? FrameReady;
    public bool EchoCancellation => false;

    private readonly WaveInEvent _wave = new()
    {
        WaveFormat = new WaveFormat(MicCapture.SampleRate, 16, 1),
        BufferMilliseconds = 20,
        NumberOfBuffers = 4
    };
    private readonly FrameSlicer _slicer;

    public PlainCapture()
    {
        _slicer = new FrameSlicer(f => FrameReady?.Invoke(f));
        _wave.DataAvailable += (_, e) => _slicer.Push(e.Buffer, e.BytesRecorded);
    }

    public void Start() => _wave.StartRecording();

    public void Dispose()
    {
        try { _wave.StopRecording(); } catch { }
        _wave.Dispose();
    }
}
