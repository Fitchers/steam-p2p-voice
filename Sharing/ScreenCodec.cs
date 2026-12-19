using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SteamCall.Net;

namespace SteamCall.Sharing;

/// <summary>
/// Кодирование экрана: снимок → плитки 128×128 → только изменившиеся плитки в JPEG → пакеты ~48 КБ.
/// </summary>
internal sealed class ScreenEncoder : IDisposable
{
    public const int Tile = 128;
    private const int MaxWidth = 1920;
    private const int ChunkTarget = 48 * 1024;
    private const long JpegQuality = 70;      // спокойный экран: чёткий текст
    private const long JpegQualityMotion = 50; // меняется больше 40% экрана (видео, игра): быстрее и легче

    private readonly Rectangle _src;
    private readonly Bitmap _capture;
    private readonly Bitmap? _scaled;
    private byte[]? _prev;
    private byte[] _cur;

    public int Width { get; }
    public int Height { get; }

    public ScreenEncoder(Rectangle sourceBounds)
    {
        _src = sourceBounds;
        _capture = new Bitmap(_src.Width, _src.Height, PixelFormat.Format32bppRgb);

        if (_src.Width > MaxWidth)
        {
            Width = MaxWidth;
            Height = (int)Math.Round(_src.Height * (double)MaxWidth / _src.Width);
            _scaled = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        }
        else
        {
            Width = _src.Width;
            Height = _src.Height;
        }
        _cur = new byte[Width * Height * 4];
    }

    /// <summary>Снять экран и закодировать изменения. Пустой список — ничего не изменилось.</summary>
    public List<byte[]> EncodeFrame(uint frameId, bool keyframe, out int changedTiles)
    {
        Capture();

        // Какие плитки изменились
        var tiles = new List<Rectangle>();
        for (int ty = 0; ty < Height; ty += Tile)
        for (int tx = 0; tx < Width; tx += Tile)
        {
            var r = new Rectangle(tx, ty, Math.Min(Tile, Width - tx), Math.Min(Tile, Height - ty));
            if (keyframe || _prev == null || TileChanged(r)) tiles.Add(r);
        }
        changedTiles = tiles.Count;

        (_prev, _cur) = (_cur, _prev ?? new byte[_cur.Length]);
        if (tiles.Count == 0) return [];

        // Параллельное JPEG-кодирование плиток (из _prev — это уже текущий кадр)
        var frame = _prev;
        var encoded = new byte[tiles.Count][];
        int totalTiles = ((Width + Tile - 1) / Tile) * ((Height + Tile - 1) / Tile);
        long quality = !keyframe && tiles.Count > totalTiles * 0.4 ? JpegQualityMotion : JpegQuality;
        Parallel.For(0, tiles.Count, i => encoded[i] = EncodeTile(frame!, tiles[i], quality));

        // Упаковка в пакеты
        var chunks = new List<byte[]>();
        int start = 0;
        while (start < tiles.Count)
        {
            int end = start, size = 0;
            while (end < tiles.Count && (end == start || size + encoded[end].Length < ChunkTarget))
                size += encoded[end++].Length + 8;

            var w = new PacketWriter(Proto.ScreenChunk)
                .U32(frameId).U16((ushort)chunks.Count).U8((byte)(end == tiles.Count ? 1 : 0)).U16((ushort)(end - start));
            for (int i = start; i < end; i++)
                w.U16((ushort)tiles[i].X).U16((ushort)tiles[i].Y).I32(encoded[i].Length).Bytes(encoded[i]);
            chunks.Add(w.ToArray());
            start = end;
        }
        return chunks;
    }

    private void Capture()
    {
        using (var g = Graphics.FromImage(_capture))
        {
            g.CopyFromScreen(_src.Location, Point.Empty, _src.Size, CopyPixelOperation.SourceCopy);
            DrawCursor(g);
        }

        var frame = _capture;
        if (_scaled != null)
        {
            using var g = Graphics.FromImage(_scaled);
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
            g.DrawImage(_capture, 0, 0, Width, Height);
            frame = _scaled;
        }

        var data = frame.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, _cur, y * Width * 4, Width * 4);
        }
        finally { frame.UnlockBits(data); }
    }

    private bool TileChanged(Rectangle r)
    {
        int rowBytes = r.Width * 4;
        for (int y = r.Y; y < r.Bottom; y++)
        {
            int off = (y * Width + r.X) * 4;
            if (!_cur.AsSpan(off, rowBytes).SequenceEqual(_prev.AsSpan(off, rowBytes))) return true;
        }
        return false;
    }

    private byte[] EncodeTile(byte[] frame, Rectangle r, long quality)
    {
        using var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < r.Height; y++)
                Marshal.Copy(frame, ((r.Y + y) * Width + r.X) * 4, data.Scan0 + y * data.Stride, r.Width * 4);
        }
        finally { bmp.UnlockBits(data); }

        using var ms = new MemoryStream();
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        bmp.Save(ms, JpegCodec, p);
        return ms.ToArray();
    }

    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    // ---------- Курсор мыши ----------

    private void DrawCursor(Graphics g)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != 1 /* CURSOR_SHOWING */ || ci.hCursor == IntPtr.Zero) return;
        if (!GetIconInfo(ci.hCursor, out var ii)) return;
        try
        {
            int x = ci.ptScreenPos.X - ii.xHotspot - _src.X;
            int y = ci.ptScreenPos.Y - ii.yHotspot - _src.Y;
            if (x < -64 || y < -64 || x > _src.Width || y > _src.Height) return;
            var hdc = g.GetHdc();
            try { DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3 /* DI_NORMAL */); }
            finally { g.ReleaseHdc(hdc); }
        }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }
    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int cx, int cy, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);

    public void Dispose()
    {
        _capture.Dispose();
        _scaled?.Dispose();
    }
}

/// <summary>Сборка экрана собеседника из пришедших плиток.</summary>
internal sealed class ScreenDecoder : IDisposable
{
    public readonly object Lock = new();
    public Bitmap? Canvas { get; private set; }

    public void Reset(int width, int height)
    {
        lock (Lock)
        {
            Canvas?.Dispose();
            Canvas = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(Canvas);
            g.Clear(Color.Black);
        }
    }

    /// <summary>Применить пакет плиток. Возвращает номер кадра/пакета и признак последнего пакета кадра.</summary>
    public void Apply(byte[] packet, out uint frame, out ushort chunk, out bool last)
    {
        var r = new PacketReader(packet);
        frame = r.U32();
        chunk = r.U16();
        last = r.U8() == 1;
        int count = r.U16();

        var decoded = new List<(int X, int Y, Bitmap Bmp)>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                int x = r.U16(), y = r.U16(), len = r.I32();
                var jpeg = r.Bytes(len).ToArray();
                decoded.Add((x, y, new Bitmap(new MemoryStream(jpeg))));
            }

            lock (Lock)
            {
                if (Canvas == null) return;
                using var g = Graphics.FromImage(Canvas);
                g.CompositingMode = CompositingMode.SourceCopy;
                foreach (var t in decoded) g.DrawImageUnscaled(t.Bmp, t.X, t.Y);
            }
        }
        finally
        {
            foreach (var t in decoded) t.Bmp.Dispose();
        }
    }

    public void Dispose()
    {
        lock (Lock) { Canvas?.Dispose(); Canvas = null; }
    }
}
