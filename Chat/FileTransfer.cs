using System.Collections.Concurrent;
using Steamworks;
using SteamCall.Net;

namespace SteamCall.Chat;

internal enum FileState { WaitingAccept, Incoming, Transferring, Done, Declined, Canceled, Failed }

/// <summary>Передача одного файла (входящая или исходящая).</summary>
internal sealed class FileJob
{
    public uint Id { get; init; }
    public SteamId Peer { get; init; }
    public bool Outgoing { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public string? LocalPath { get; set; }

    public volatile FileState State;
    private long _transferred;
    public long Transferred { get => Interlocked.Read(ref _transferred); set => Interlocked.Exchange(ref _transferred, value); }
    public DateTime Started { get; set; }
    public string? Error { get; set; }

    internal FileStream? Stream;
    internal SemaphoreSlim? Window;
    internal Thread? Worker;

    public bool Finished => State is FileState.Done or FileState.Declined or FileState.Canceled or FileState.Failed;
    public double Progress => Size <= 0 ? 1 : Math.Clamp((double)Transferred / Size, 0, 1);

    public double BytesPerSecond
    {
        get
        {
            var s = (DateTime.Now - Started).TotalSeconds;
            return s > 0.3 ? Transferred / s : 0;
        }
    }
}

/// <summary>
/// Файлы через Steam P2P: предложение → «Принять» у получателя → передача кусками по 32 КБ
/// с подтверждениями (не больше 4 кусков в пути, чтобы не мешать голосу) → «готово».
/// </summary>
internal sealed class FileTransferService
{
    private const int ChunkSize = 32 * 1024;
    private const int Window = 4;

    private readonly Transport? _net;
    private readonly ConcurrentDictionary<(ulong Peer, uint Id, bool Outgoing), FileJob> _jobs = new();

    public event Action<FileJob>? JobAdded;   // UI-поток
    public event Action<FileJob>? JobChanged; // UI-поток

    public FileTransferService(Transport? net)
    {
        _net = net;
        if (_net == null) return;
        _net.ControlReceived += OnControl;
        _net.FileDataReceived += OnData;
    }

    public bool AnyActive => _jobs.Values.Any(j => j.State == FileState.Transferring);

    // ===================== Отправка =====================

    public FileJob? Offer(SteamId peer, string path)
    {
        if (_net == null) return null;
        var info = new FileInfo(path);
        if (!info.Exists) return null;

        var job = new FileJob
        {
            Id = (uint)Random.Shared.Next(), Peer = peer, Outgoing = true,
            Name = info.Name, Size = info.Length, LocalPath = info.FullName, State = FileState.WaitingAccept
        };
        _jobs[(peer.Value, job.Id, true)] = job;
        _net.Send(peer, new PacketWriter(Proto.FileOffer).U32(job.Id).I64(job.Size).Utf8(job.Name));
        JobAdded?.Invoke(job);
        return job;
    }

    private void StartSending(FileJob job)
    {
        try
        {
            job.Stream = new FileStream(job.LocalPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        }
        catch (Exception e)
        {
            Fail(job, "Не удалось открыть файл: " + e.Message, notify: true);
            return;
        }

        job.State = FileState.Transferring;
        job.Started = DateTime.Now;
        job.Window = new SemaphoreSlim(Window, Window);
        job.Worker = new Thread(() => SendLoop(job)) { IsBackground = true, Name = "SteamCall file send" };
        job.Worker.Start();
        JobChanged?.Invoke(job);
    }

    private void SendLoop(FileJob job)
    {
        var buf = new byte[ChunkSize];
        long offset = 0;
        try
        {
            while (job.State == FileState.Transferring && offset < job.Size)
            {
                if (!job.Window!.Wait(1000)) continue;
                int n = job.Stream!.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                var pkt = new PacketWriter(Proto.FileChunk).U32(job.Id).I64(offset).Bytes(buf.AsSpan(0, n)).ToArray();
                if (!_net!.Send(job.Peer, pkt, P2PSend.Reliable, Proto.ChFile))
                {
                    job.State = FileState.Failed;
                    job.Error = "Соединение потеряно";
                    break;
                }
                offset += n;
            }
        }
        catch (Exception e)
        {
            job.State = FileState.Failed;
            job.Error = e.Message;
        }
        finally
        {
            job.Stream?.Dispose();
            job.Stream = null;
        }
    }

    // ===================== Приём =====================

    /// <summary>Принять входящий файл и сохранить в savePath.</summary>
    public void Accept(FileJob job, string savePath)
    {
        if (job.Outgoing || job.State != FileState.Incoming || _net == null) return;
        try
        {
            job.Stream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        }
        catch (Exception e)
        {
            Fail(job, "Не удалось создать файл: " + e.Message, notify: true);
            return;
        }
        job.LocalPath = savePath;
        job.State = FileState.Transferring;
        job.Started = DateTime.Now;
        _net.Send(job.Peer, new PacketWriter(Proto.FileAccept).U32(job.Id));
        JobChanged?.Invoke(job);

        if (job.Size == 0) CompleteIncoming(job);
    }

    public void Decline(FileJob job)
    {
        if (job.Outgoing || job.State != FileState.Incoming) return;
        job.State = FileState.Declined;
        _net?.Send(job.Peer, new PacketWriter(Proto.FileDecline).U32(job.Id));
        JobChanged?.Invoke(job);
    }

    public void Cancel(FileJob job)
    {
        if (job.Finished) return;
        job.State = FileState.Canceled;
        _net?.Send(job.Peer, new PacketWriter(Proto.FileCancel).U32(job.Id).U8((byte)(job.Outgoing ? 1 : 0)));
        Cleanup(job, deletePartial: !job.Outgoing);
        JobChanged?.Invoke(job);
    }

    // ===================== Пакеты =====================

    private void OnControl(SteamId from, PacketReader r)
    {
        switch (r.Type)
        {
            case Proto.FileOffer:
            {
                var id = r.U32();
                var size = r.I64();
                var name = SafeName(r.Utf8Rest());
                if (_jobs.ContainsKey((from.Value, id, false))) return;
                var job = new FileJob { Id = id, Peer = from, Outgoing = false, Name = name, Size = size, State = FileState.Incoming };
                _jobs[(from.Value, id, false)] = job;
                JobAdded?.Invoke(job);
                break;
            }
            case Proto.FileAccept when Find(from, r.U32(), true) is { State: FileState.WaitingAccept } job:
                StartSending(job);
                break;
            case Proto.FileDecline when Find(from, r.U32(), true) is { State: FileState.WaitingAccept } job:
                job.State = FileState.Declined;
                JobChanged?.Invoke(job);
                break;
            case Proto.FileCancel:
            {
                var id = r.U32();
                bool fromSender = r.U8() == 1;
                // отменил отправитель → это наш входящий; отменил получатель → наш исходящий
                if (Find(from, id, outgoing: !fromSender) is { Finished: false } job)
                {
                    job.State = FileState.Canceled;
                    job.Error = $"{Names.Of(from)} отменил(а) передачу";
                    Cleanup(job, deletePartial: !job.Outgoing);
                    JobChanged?.Invoke(job);
                }
                break;
            }
            case Proto.FileComplete when Find(from, r.U32(), true) is { } job:
                job.Transferred = job.Size;
                job.State = FileState.Done;
                JobChanged?.Invoke(job);
                break;
        }
    }

    /// <summary>Куски файла и подтверждения (сетевой поток).</summary>
    private void OnData(SteamId from, byte[] data)
    {
        var r = new PacketReader(data);
        if (r.Type == Proto.FileChunk)
        {
            var id = r.U32();
            var offset = r.I64();
            if (Find(from, id, false) is not { State: FileState.Transferring, Stream: { } fs } job) return;
            try
            {
                var bytes = r.Rest();
                if (offset != fs.Position) fs.Position = offset;
                fs.Write(bytes);
                job.Transferred = offset + bytes.Length;
                _net!.Send(from, new PacketWriter(Proto.FileChunkAck).U32(id), P2PSend.Reliable, Proto.ChFile);
                if (job.Transferred >= job.Size) CompleteIncoming(job);
            }
            catch (Exception e)
            {
                job.State = FileState.Failed;
                job.Error = "Ошибка записи: " + e.Message;
                _net!.Send(from, new PacketWriter(Proto.FileCancel).U32(id).U8(0));
                Cleanup(job, deletePartial: true);
            }
        }
        else if (r.Type == Proto.FileChunkAck)
        {
            var id = r.U32();
            if (Find(from, id, true) is { Window: { } w } job)
            {
                job.Transferred = Math.Min(job.Size, job.Transferred + ChunkSize);
                try { w.Release(); } catch (SemaphoreFullException) { }
            }
        }
    }

    private void CompleteIncoming(FileJob job)
    {
        job.Stream?.Flush();
        job.Stream?.Dispose();
        job.Stream = null;
        job.Transferred = job.Size;
        job.State = FileState.Done;
        _net?.Send(job.Peer, new PacketWriter(Proto.FileComplete).U32(job.Id));
    }

    // ===================== Служебное =====================

    private FileJob? Find(SteamId peer, uint id, bool outgoing) =>
        _jobs.TryGetValue((peer.Value, id, outgoing), out var j) ? j : null;

    private void Fail(FileJob job, string error, bool notify)
    {
        job.State = FileState.Failed;
        job.Error = error;
        if (notify) _net?.Send(job.Peer, new PacketWriter(Proto.FileCancel).U32(job.Id).U8((byte)(job.Outgoing ? 1 : 0)));
        Cleanup(job, deletePartial: !job.Outgoing);
        JobChanged?.Invoke(job);
    }

    private static void Cleanup(FileJob job, bool deletePartial)
    {
        try { job.Stream?.Dispose(); } catch { }
        job.Stream = null;
        try { job.Window?.Release(); } catch { }
        if (deletePartial && job.LocalPath != null && job.State != FileState.Done)
            try { File.Delete(job.LocalPath); } catch { }
    }

    /// <summary>Убрать из имени файла пути и запрещённые символы.</summary>
    private static string SafeName(string name)
    {
        name = Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimStart('.');
        return string.IsNullOrEmpty(name) ? "file" : name.Length > 200 ? name[..200] : name;
    }

    /// <summary>Проверка состояния воркеров (из UI-таймера): сообщить об ошибках отправки.</summary>
    public void Tick()
    {
        foreach (var job in _jobs.Values)
        {
            if (job.Outgoing && job.State == FileState.Failed && job.Worker != null)
            {
                job.Worker = null;
                _net?.Send(job.Peer, new PacketWriter(Proto.FileCancel).U32(job.Id).U8(1));
                JobChanged?.Invoke(job);
            }
        }
    }

    public void CancelAll()
    {
        foreach (var j in _jobs.Values.Where(j => !j.Finished)) Cancel(j);
    }
}
