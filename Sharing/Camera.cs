using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using FlashCap;
using Steamworks;
using SteamCall.Net;

namespace SteamCall.Sharing;

/// <summary>Камеры компьютера (через FlashCap: DirectShow, при отсутствии — Media Foundation).</summary>
internal static class Cameras
{
    private static readonly PixelFormats[] Supported =
        [PixelFormats.YUYV, PixelFormats.UYVY, PixelFormats.JPEG, PixelFormats.RGB24, PixelFormats.RGB32, PixelFormats.ARGB32];

    public static List<CaptureDeviceDescriptor> List()
    {
        try
        {
            var all = new CaptureDevices().EnumerateDescriptors()
                .Where(d => d.Characteristics.Any(c => Supported.Contains(c.PixelFormat)))
                .ToList();
            // одна камера видна и через DirectShow, и через Media Foundation — берём DirectShow, без дублей
            return all
                .OrderBy(d => d.DeviceType == DeviceTypes.DirectShow ? 0 : d.DeviceType == DeviceTypes.MediaFoundation ? 1 : 2)
                .Where(d => d.DeviceType != DeviceTypes.VideoForWindows)
                .GroupBy(d => d.Name)
                .Select(g => g.First())
                .ToList();
        }
        catch { return []; }
    }

    /// <summary>Формат поближе к 640×360/480 и 30 к/с — хватает для лица и не грузит сеть.</summary>
    public static VideoCharacteristics? PickFormat(CaptureDeviceDescriptor d)
    {
        var ok = d.Characteristics.Where(c => Supported.Contains(c.PixelFormat) && c.Width >= 320).ToList();
        if (ok.Count == 0) return null;
        return ok
            .OrderBy(c => c.FramesPerSecond >= 24 ? 0 : c.FramesPerSecond >= 14 ? 1 : 2)
            .ThenBy(c => Math.Abs(c.Width - 640) + Math.Abs(c.Height - 400))
            .ThenBy(c => c.PixelFormat == PixelFormats.JPEG ? 0 : 1)
            .First();
    }
}

/// <summary>
/// Отправка камеры: в сеть всегда уходит самый свежий кадр (JPEG, до 640 px по ширине, до 20 к/с),
/// не больше двух неподтверждённых — скорость сама подстраивается под сеть. Плюс своё превью (зеркально).
/// </summary>
internal sealed class CameraSender : IDisposable
{
    private const int MaxWidth = 640;
    private const int MaxFps = 30;
    private const int Window = 3;
    private const long Quality = 60;

    private readonly Transport _net;
    private readonly SteamId _peer;
    private readonly CaptureDevice _device;
    private readonly SemaphoreSlim _window = new(Window, Window);
    private readonly AutoResetEvent _frameArrived = new(false);
    private readonly Thread _thread;
    private volatile byte[]? _latest;
    private volatile bool _running = true;

    public string DeviceName { get; }
    public readonly object PreviewLock = new();
    public Bitmap? Preview { get; private set; }
    public event Action? PreviewUpdated;

    private CameraSender(Transport net, SteamId peer, CaptureDevice device, string name)
    {
        _net = net;
        _peer = peer;
        _device = device;
        DeviceName = name;
        _thread = new Thread(SendLoop) { IsBackground = true, Name = "SteamTalk camera send", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public static async Task<CameraSender> StartAsync(Transport net, SteamId peer, CaptureDeviceDescriptor descriptor)
    {
        var format = Cameras.PickFormat(descriptor) ?? throw new InvalidOperationException("камера не отдаёт поддерживаемый формат");
        CameraSender? sender = null;
        var device = await descriptor.OpenAsync(format, scope =>
        {
            // колбэк камеры: только запоминаем кадр, вся тяжёлая работа — в своём потоке
            var s = sender;
            if (s == null) return;
            s._latest = scope.Buffer.ExtractImage();
            s._frameArrived.Set();
        });
        sender = new CameraSender(net, peer, device, descriptor.Name);
        await device.StartAsync();
        return sender;
    }

    public void OnAck()
    {
        try { _window.Release(); } catch (SemaphoreFullException) { }
    }

    private void SendLoop()
    {
        uint frameId = 0;
        var minInterval = TimeSpan.FromMilliseconds(1000.0 / MaxFps);
        var last = DateTime.MinValue;
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

        while (_running)
        {
            if (!_frameArrived.WaitOne(500)) continue;
            var wait = minInterval - (DateTime.Now - last);
            if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            var raw = _latest;
            if (raw == null || !_running) continue;

            try
            {
                using var src = new Bitmap(new MemoryStream(raw));
                int w = Math.Min(MaxWidth, src.Width);
                int h = (int)Math.Round(src.Height * (double)w / src.Width);
                using var frame = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(frame))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.DrawImage(src, 0, 0, w, h);
                }

                UpdatePreview(frame);

                // ждём подтверждения предыдущих кадров (если их нет 3 с — сбрасываем окно)
                if (!_window.Wait(3000))
                {
                    try { _window.Release(Window); } catch (SemaphoreFullException) { }
                    continue;
                }

                using var ms = new MemoryStream();
                using var p = new EncoderParameters(1);
                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Quality);
                frame.Save(ms, codec, p);
                var pkt = new PacketWriter(Proto.CameraFrame).U32(++frameId).Bytes(ms.GetBuffer().AsSpan(0, (int)ms.Length)).ToArray();
                _net.Send(_peer, pkt, P2PSend.Reliable, Proto.ChCamera);
                last = DateTime.Now;
            }
            catch
            {
                // битый кадр — пропускаем
            }
        }
    }

    private void UpdatePreview(Bitmap frame)
    {
        var copy = new Bitmap(frame);
        copy.RotateFlip(RotateFlipType.RotateNoneFlipX); // своё изображение — как в зеркале
        lock (PreviewLock)
        {
            Preview?.Dispose();
            Preview = copy;
        }
        PreviewUpdated?.Invoke();
    }

    public void Dispose()
    {
        _running = false;
        _frameArrived.Set();
        try { _window.Release(); } catch { }
        _thread.Join(1000);
        try { _device.StopAsync().Wait(2000); } catch { }
        try { _device.Dispose(); } catch { }
        _net.Send(_peer, new PacketWriter(Proto.CameraStop));
        lock (PreviewLock) { Preview?.Dispose(); Preview = null; }
    }
}

/// <summary>Приём камеры собеседника: подтверждаем каждый кадр сразу, декодируем последний.</summary>
internal sealed class CameraReceiver : IDisposable
{
    private readonly Transport _net;
    private DateTime _lastFrame = DateTime.MinValue;

    public readonly object Lock = new();
    public Bitmap? Frame { get; private set; }
    public SteamId Peer { get; set; }
    public volatile bool Enabled;
    public event Action? FrameReady; // сетевой поток

    /// <summary>Камера собеседника включена (кадры шли последние 3 с).</summary>
    public bool Active => Frame != null && DateTime.Now - _lastFrame < TimeSpan.FromSeconds(3);

    public CameraReceiver(Transport net) => _net = net;

    /// <summary>Кадр (сетевой поток).</summary>
    public void OnData(SteamId from, byte[] data)
    {
        if (data[0] != Proto.CameraFrame || data.Length < 6) return;
        var r = new PacketReader(data);
        var id = r.U32();
        _net.Send(from, new PacketWriter(Proto.CameraAck).U32(id), P2PSend.Reliable, Proto.ChCamera);
        if (!Enabled || from != Peer) return;

        try
        {
            var bmp = new Bitmap(new MemoryStream(r.Rest().ToArray()));
            lock (Lock)
            {
                Frame?.Dispose();
                Frame = bmp;
            }
            _lastFrame = DateTime.Now;
            FrameReady?.Invoke();
        }
        catch { }
    }

    public void Clear()
    {
        lock (Lock)
        {
            Frame?.Dispose();
            Frame = null;
        }
        FrameReady?.Invoke();
    }

    public void Dispose() => Clear();
}
