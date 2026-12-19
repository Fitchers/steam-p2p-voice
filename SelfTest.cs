using FlashCap;
using System.Diagnostics;
using System.Text;
using Concentus;
using Concentus.Enums;
using SteamCall.Audio;
using SteamCall.Sharing;

namespace SteamCall;

/// <summary>
/// Самопроверка без Steam: SteamCall.exe --selftest &lt;файл-отчёт&gt;.
/// Проверяет эхоподавитель и микрофон (3 с, только в памяти), Opus, кодирование экрана и звуки.
/// </summary>
internal static class SelfTest
{
    /// <summary>
    /// Офлайн-проверка шумодава и гейта: речь из WAV (16 кГц моно) + шипение →
    /// сколько речи проходит гейт, сколько шума проходит, насколько глушится шипение.
    /// </summary>
    public static void RunVad(string wavPath, string reportPath)
    {
        var sb = new StringBuilder();
        using var reader = new NAudio.Wave.WaveFileReader(wavPath);
        var bytes = new byte[reader.Length];
        reader.ReadExactly(bytes);
        var clean = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, clean, 0, bytes.Length);

        // 1 с тишины — речь — 2 с тишины
        int pad = 16000;
        var src = new short[pad + clean.Length + pad * 2];
        Array.Copy(clean, 0, src, pad, clean.Length);

        foreach (var noiseRms in new[] { 0, 150, 400, 900 })
        {
            var rnd = new Random(1);
            using var proc = new VoiceProcessor();
            int speechFrames = 0, speechPassed = 0, noiseFrames = 0, noisePassed = 0;
            double noiseIn = 0, noiseOut = 0;
            var vads = new List<float>();

            for (int off = 0; off + MicCapture.FrameSamples <= src.Length; off += MicCapture.FrameSamples)
            {
                var frame = new short[MicCapture.FrameSamples];
                double cleanE = 0;
                for (int i = 0; i < frame.Length; i++)
                {
                    double n = noiseRms * Gauss(rnd);
                    cleanE += (double)src[off + i] * src[off + i];
                    frame[i] = (short)Math.Clamp(src[off + i] + n, short.MinValue, short.MaxValue);
                }
                bool speech = Math.Sqrt(cleanE / frame.Length) > 300;
                double inE = frame.Sum(v => (double)v * v);

                var outFrames = proc.Process(frame);
                vads.Add(proc.LastVad);
                if (speech) { speechFrames++; if (outFrames.Count > 0) speechPassed++; }
                else
                {
                    noiseFrames++;
                    if (outFrames.Count > 0) noisePassed++;
                    noiseIn += inE;
                    // без гейта: насколько RNNoise сам глушит шипение
                }
            }

            // Отдельно — подавление шипения самим RNNoise (гейт выключен)
            using var proc2 = new VoiceProcessor { NoiseGate = false };
            var rnd2 = new Random(1);
            for (int off = 0; off + MicCapture.FrameSamples <= pad; off += MicCapture.FrameSamples)
            {
                var frame = new short[MicCapture.FrameSamples];
                for (int i = 0; i < frame.Length; i++) frame[i] = (short)Math.Clamp(noiseRms * Gauss(rnd2), short.MinValue, short.MaxValue);
                var o = proc2.Process(frame)[0];
                if (off >= pad / 2) { noiseOut += o.Sum(v => (double)v * v); }
            }
            double reduction = noiseRms == 0 || noiseOut <= 0 ? 0 : 10 * Math.Log10((noiseRms * noiseRms * (pad / 2.0)) / noiseOut);

            sb.AppendLine($"noise RMS {noiseRms,4}: speech passed {speechPassed}/{speechFrames} ({100.0 * speechPassed / Math.Max(1, speechFrames):0}%), " +
                          $"noise passed {noisePassed}/{noiseFrames}, hiss reduction by RNNoise {reduction:0.0} dB, " +
                          $"VAD p50/p90 {Pct(vads, 50):0.00}/{Pct(vads, 90):0.00}");
        }
        File.WriteAllText(reportPath, sb.ToString());

        static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
        static float Pct(List<float> v, int p) { var s = v.OrderBy(x => x).ToList(); return s[Math.Min(s.Count - 1, s.Count * p / 100)]; }
    }

    /// <summary>Камера: выбор формата, захват 2 с, сжатие в JPEG как при отправке, декодирование как у получателя.</summary>
    public static void RunCamera(string reportPath)
    {
        var sb = new StringBuilder();
        try
        {
            var cams = Cameras.List();
            sb.AppendLine($"[camera] found: {string.Join("; ", cams.Select(c => $"{c.Name} ({c.DeviceType})"))}");
            if (cams.Count == 0) { File.WriteAllText(reportPath, sb.ToString()); return; }

            var fmt = Cameras.PickFormat(cams[0])!;
            sb.AppendLine($"[camera] format: {fmt.Width}x{fmt.Height} {fmt.PixelFormat} {fmt.FramesPerSecond}");

            int frames = 0;
            long jpegBytes = 0;
            double encMs = 0, decMs = 0;
            string outSize = "";
            var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);

            var device = cams[0].OpenAsync(fmt, scope =>
            {
                var raw = scope.Buffer.ExtractImage();
                var sw = Stopwatch.StartNew();
                using var src = new Bitmap(new MemoryStream(raw));
                int w = Math.Min(640, src.Width), h = (int)Math.Round(src.Height * (double)w / src.Width);
                using var frame = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(frame)) g.DrawImage(src, 0, 0, w, h);
                using var ms = new MemoryStream();
                using var p = new System.Drawing.Imaging.EncoderParameters(1);
                p.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 60L);
                frame.Save(ms, codec, p);
                encMs += sw.Elapsed.TotalMilliseconds;

                sw.Restart();
                using var back = new Bitmap(new MemoryStream(ms.ToArray()));
                decMs += sw.Elapsed.TotalMilliseconds;
                outSize = $"{back.Width}x{back.Height}";
                frames++;
                jpegBytes += ms.Length;
            }).GetAwaiter().GetResult();

            device.StartAsync().GetAwaiter().GetResult();
            Thread.Sleep(2500);
            device.StopAsync().GetAwaiter().GetResult();
            device.Dispose();

            sb.AppendLine($"[camera] frames: {frames} in 2.5 s, out {outSize}, avg JPEG {jpegBytes / Math.Max(1, frames) / 1024} KB, " +
                          $"encode {encMs / Math.Max(1, frames):0.0} ms, decode {decMs / Math.Max(1, frames):0.0} ms per frame");
            sb.AppendLine($"[camera] traffic at 20 fps ≈ {jpegBytes / Math.Max(1, frames) * 20 / 1024} KB/s");
        }
        catch (Exception e) { sb.AppendLine("[camera] FAILED: " + e); }
        File.WriteAllText(reportPath, sb.ToString());
    }

    /// <summary>
    /// Удалённый ввод: печать через SendInput в СВОЁ окно (только если оно точно активно — иначе пропускаем,
    /// чтобы не напечатать в чужую программу). Мышь не трогаем.
    /// </summary>
    public static void RunInput(string reportPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[input] sizeof(INPUT) ok: {InputInjectorProbe.SizeOk()}");
        using var form = new Form { Text = "SteamTalk input test", StartPosition = FormStartPosition.CenterScreen, Size = new Size(400, 120), TopMost = true };
        var box = new TextBox { Dock = DockStyle.Fill };
        form.Controls.Add(box);
        form.Shown += async (_, _) =>
        {
            form.Activate();
            box.Focus();
            await Task.Delay(400);
            if (GetForegroundWindow() != form.Handle)
            {
                sb.AppendLine("[input] SKIPPED: test window did not become active (won't type into other apps)");
                form.Close();
                return;
            }
            var inj = new InputInjector(System.Windows.Forms.Screen.PrimaryScreen!.Bounds);
            foreach (var c in "Привет, test 123!") inj.Char(c);
            // Ctrl+A, затем Backspace — выделить всё и стереть, затем напечатать снова
            inj.Key(0x11, false); inj.Key(0x41, false); inj.Key(0x41, true); inj.Key(0x11, true);
            inj.Key(0x08, false); inj.Key(0x08, true);
            foreach (var c in "ok") inj.Char(c);
            await Task.Delay(400);
            sb.AppendLine($"[input] typed text in own window: '{box.Text}' (expected 'ok')");
            form.Close();
        };
        Application.Run(form);
        File.WriteAllText(reportPath, sb.ToString());
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    public static void Run(string reportPath)
    {
        var sb = new StringBuilder();
        void Log(string s) => sb.AppendLine(s);

        Log($"SteamCall self-test {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        // --- Микрофон с эхоподавлением ---
        try
        {
            var sw = Stopwatch.StartNew();
            int frames = 0;
            double maxRms = 0;
            var enc = OpusCodecFactory.CreateEncoder(MicCapture.SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            var dec = OpusCodecFactory.CreateDecoder(MicCapture.SampleRate, 1);
            long opusBytes = 0;
            var outBuf = new byte[1500];
            var pcmOut = new short[MicCapture.FrameSamples];

            using var proc = new VoiceProcessor();
            int sentFrames = 0;
            float maxVad = 0;
            Log($"[rnnoise] available: {proc.RnnAvailable}");

            var swMic = Stopwatch.StartNew();
            using var mic = MicCapture.Create(out var warning);
            Log($"[mic] MicCapture.Create took {swMic.ElapsedMilliseconds} ms");
            Log($"[mic] mode: {(mic.EchoCancellation ? "Voice Capture DSP (echo cancellation ON)" : "plain WaveIn (no AEC)")}, start {sw.ElapsedMilliseconds} ms");
            if (mic is EchoCancelCapture aec) Log("[mic] DSP optional settings skipped: " + (aec.SkippedSettings.Count == 0 ? "none" : string.Join(", ", aec.SkippedSettings)));
            if (warning != null) Log("[mic] warning: " + warning);

            var procMs = new List<double>();
            mic.FrameReady += f =>
            {
                Interlocked.Increment(ref frames);
                double sum = 0;
                foreach (var v in f) sum += (double)v * v;
                maxRms = Math.Max(maxRms, Math.Sqrt(sum / f.Length));

                var t = Stopwatch.StartNew();
                var outFrames = proc.Process(f);
                procMs.Add(t.Elapsed.TotalMilliseconds);
                maxVad = Math.Max(maxVad, proc.LastVad);
                foreach (var o in outFrames)
                {
                    sentFrames++;
                    int n = enc.Encode(o, MicCapture.FrameSamples, outBuf, outBuf.Length);
                    opusBytes += n;
                    dec.Decode(outBuf.AsSpan(0, n), pcmOut, MicCapture.FrameSamples, false);
                }
            };
            Thread.Sleep(3000);
            Log($"[mic] frames in 3 s: {frames} (expected ~150), max RMS {maxRms:0}");
            Log($"[rnnoise] avg {(procMs.Count > 0 ? procMs.Average() : 0):0.00} ms/frame (budget 20 ms), max VAD {maxVad:0.00}, " +
                $"gate passed {sentFrames}/{frames} frames, opus {opusBytes} bytes");
        }
        catch (Exception e) { Log("[mic] FAILED: " + e); }

        // --- Opus: синус туда-обратно ---
        try
        {
            var enc = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            var dec = OpusCodecFactory.CreateDecoder(16000, 1);
            var frame = new short[320];
            var outPcm = new short[320];
            var pkt = new byte[1500];
            double inE = 0, outE = 0;
            for (int f = 0; f < 50; f++)
            {
                for (int i = 0; i < 320; i++) frame[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (f * 320 + i) / 16000.0));
                int n = enc.Encode(frame, 320, pkt, pkt.Length);
                int m = dec.Decode(pkt.AsSpan(0, n), outPcm, 320, false);
                if (f > 5) for (int i = 0; i < m; i++) { inE += (double)frame[i] * frame[i]; outE += (double)outPcm[i] * outPcm[i]; }
            }
            int plc = dec.Decode(ReadOnlySpan<byte>.Empty, outPcm, 320, false);
            Log($"[opus] energy ratio out/in: {outE / inE:0.00} (≈1 is good), PLC samples: {plc}");
        }
        catch (Exception e) { Log("[opus] FAILED: " + e); }

        // --- Экран ---
        try
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            using var encoder = new ScreenEncoder(bounds);
            using var decoder = new ScreenDecoder();
            decoder.Reset(encoder.Width, encoder.Height);

            var sw = Stopwatch.StartNew();
            var key = encoder.EncodeFrame(1, keyframe: true, out int keyTiles);
            long t1 = sw.ElapsedMilliseconds;
            long keyBytes = key.Sum(c => c.Length);
            foreach (var c in key) decoder.Apply(c, out _, out _, out _);
            long t2 = sw.ElapsedMilliseconds;

            Thread.Sleep(200);
            sw.Restart();
            var delta = encoder.EncodeFrame(2, keyframe: false, out int deltaTiles);
            long t3 = sw.ElapsedMilliseconds;

            Log($"[screen] {bounds.Width}x{bounds.Height} -> {encoder.Width}x{encoder.Height}; keyframe: {keyTiles} tiles, {key.Count} chunks, {keyBytes / 1024} KB, encode {t1} ms, decode {t2 - t1} ms");
            Log($"[screen] next frame: {deltaTiles} changed tiles, {delta.Sum(c => c.Length) / 1024} KB, encode {t3} ms; max chunk {key.Max(c => c.Length) / 1024} KB");

            // Скорость: 60 кадров подряд (спокойный экран) и 10 «полностью новых» (как видео)
            sw.Restart();
            for (uint i = 0; i < 60; i++) encoder.EncodeFrame(10 + i, keyframe: false, out _);
            var calmFps = 60 / sw.Elapsed.TotalSeconds;
            sw.Restart();
            for (uint i = 0; i < 10; i++) encoder.EncodeFrame(100 + i, keyframe: true, out _);
            var fullFps = 10 / sw.Elapsed.TotalSeconds;
            Log($"[screen] encoder speed: calm screen {calmFps:0} fps, full change (keyframe q70) {fullFps:0} fps — target 30");
            lock (decoder.Lock) Log($"[screen] decoded canvas: {decoder.Canvas!.Width}x{decoder.Canvas.Height}");
        }
        catch (Exception e) { Log("[screen] FAILED: " + e); }

        // --- Звук компьютера для трансляции (без звука самого SteamCall) ---
        try
        {
            using var cap = new ProcessLoopbackCapture();
            long bytes = 0;
            cap.DataAvailable += (_, n) => Interlocked.Add(ref bytes, n);
            var sw = Stopwatch.StartNew();
            cap.Start();
            Thread.Sleep(1500);
            Log($"[stream-audio] process loopback OK, start {sw.ElapsedMilliseconds - 1500} ms, captured {bytes} bytes in 1.5 s (expected ~288000)");
        }
        catch (Exception e) { Log("[stream-audio] FAILED: " + e.Message); }

        // --- Звуки ---
        try
        {
            using var sounds = new Sounds();
            foreach (var k in Enum.GetValues<Sounds.Kind>())
                Log($"[sound] {k}: {(sounds.Duration(k) is { } d ? $"{d.TotalSeconds:0.00} s" : "MISSING")}");
        }
        catch (Exception e) { Log("[sound] FAILED: " + e); }

        File.WriteAllText(reportPath, sb.ToString());
    }
}
