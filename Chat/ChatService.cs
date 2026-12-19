using System.Text.Json;
using Steamworks;
using SteamCall.Net;

namespace SteamCall.Chat;

internal enum MsgKind { Text, File, System }
internal enum MsgState { Sending, Delivered, Failed, Received }

internal sealed class ChatMessage
{
    public uint Id { get; init; }
    public bool Outgoing { get; init; }
    public MsgKind Kind { get; init; }
    public string Text { get; init; } = "";
    public DateTime Time { get; init; } = DateTime.Now;
    public MsgState State { get; set; }
    public FileJob? File { get; init; }
}

/// <summary>
/// Переписка с друзьями через Steam P2P. Сообщение подтверждается получателем (✓),
/// без подтверждения за 20 с — «не доставлено». История: %AppData%\SteamCall\chats\{SteamID}.jsonl
/// </summary>
internal sealed class ChatService
{
    public const int MaxLength = 4000;
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(20);

    private readonly Transport? _net;
    private readonly Dictionary<ulong, List<ChatMessage>> _conv = new();
    private readonly Dictionary<ulong, int> _unread = new();
    private readonly Dictionary<(ulong, uint), DateTime> _pending = new();

    /// <summary>Друг, чей чат сейчас открыт (его сообщения не считаются непрочитанными).</summary>
    public ulong OpenPeer { get; set; }

    public event Action<ulong, ChatMessage>? MessageAdded;
    public event Action<ulong>? Changed;

    public ChatService(Transport? net)
    {
        _net = net;
        if (_net != null) _net.ControlReceived += OnControl;
    }

    public IReadOnlyList<ChatMessage> Messages(ulong peer)
    {
        if (!_conv.TryGetValue(peer, out var list))
        {
            list = LoadHistory(peer);
            _conv[peer] = list;
        }
        return list;
    }

    public int Unread(ulong peer) => _unread.GetValueOrDefault(peer);

    public void MarkRead(ulong peer)
    {
        if (_unread.Remove(peer)) Changed?.Invoke(peer);
    }

    public void SendText(SteamId peer, string text)
    {
        text = text.Trim();
        if (text.Length == 0 || _net == null) return;
        if (text.Length > MaxLength) text = text[..MaxLength];

        var msg = new ChatMessage { Id = (uint)Random.Shared.Next(), Outgoing = true, Kind = MsgKind.Text, Text = text, State = MsgState.Sending };
        _pending[(peer.Value, msg.Id)] = DateTime.Now;
        _net.Send(peer, new PacketWriter(Proto.Chat).U32(msg.Id).Utf8(text));
        Add(peer.Value, msg, save: true);
    }

    public void AddSystem(ulong peer, string text) =>
        Add(peer, new ChatMessage { Kind = MsgKind.System, Text = text, State = MsgState.Received }, save: true);

    public void AddFile(ulong peer, FileJob job) =>
        Add(peer, new ChatMessage { Kind = MsgKind.File, Outgoing = job.Outgoing, File = job, Text = job.Name, State = MsgState.Received }, save: false);

    /// <summary>Демо-данные для режима --demo.</summary>
    public void AddDemo(ulong peer, ChatMessage msg) => Add(peer, msg, save: false);

    private void Add(ulong peer, ChatMessage msg, bool save)
    {
        ((List<ChatMessage>)Messages(peer)).Add(msg);
        if (!msg.Outgoing && msg.Kind != MsgKind.System && peer != OpenPeer)
            _unread[peer] = _unread.GetValueOrDefault(peer) + 1;
        if (save) AppendHistory(peer, msg);
        MessageAdded?.Invoke(peer, msg);
    }

    private void OnControl(SteamId from, PacketReader r)
    {
        switch (r.Type)
        {
            case Proto.Chat:
            {
                var id = r.U32();
                var text = r.Utf8Rest();
                _net!.Send(from, new PacketWriter(Proto.ChatAck).U32(id));
                // повтор того же сообщения (переотправка) не дублируем
                if (Messages(from.Value).Any(m => !m.Outgoing && m.Id == id && m.Kind == MsgKind.Text)) return;
                if (text.Length > MaxLength) text = text[..MaxLength];
                Add(from.Value, new ChatMessage { Id = id, Outgoing = false, Kind = MsgKind.Text, Text = text, State = MsgState.Received }, save: true);
                break;
            }
            case Proto.ChatAck:
            {
                var id = r.U32();
                _pending.Remove((from.Value, id));
                var m = Messages(from.Value).LastOrDefault(x => x.Outgoing && x.Id == id);
                if (m != null && m.State != MsgState.Delivered)
                {
                    m.State = MsgState.Delivered;
                    Changed?.Invoke(from.Value);
                }
                break;
            }
        }
    }

    /// <summary>Отметить недоставленные (из UI-таймера).</summary>
    public void Tick()
    {
        if (_pending.Count == 0) return;
        var now = DateTime.Now;
        foreach (var ((peer, id), sent) in _pending.ToList())
        {
            if (now - sent < DeliveryTimeout) continue;
            _pending.Remove((peer, id));
            var m = Messages(peer).LastOrDefault(x => x.Outgoing && x.Id == id);
            if (m != null && m.State == MsgState.Sending)
            {
                m.State = MsgState.Failed;
                Changed?.Invoke(peer);
            }
        }
    }

    /// <summary>Повторить недоставленное сообщение.</summary>
    public void Resend(SteamId peer, ChatMessage m)
    {
        if (_net == null || !m.Outgoing || m.Kind != MsgKind.Text) return;
        m.State = MsgState.Sending;
        _pending[(peer.Value, m.Id)] = DateTime.Now;
        _net.Send(peer, new PacketWriter(Proto.Chat).U32(m.Id).Utf8(m.Text));
        Changed?.Invoke(peer.Value);
    }

    // ---------- История ----------

    private sealed record HistoryLine(DateTime t, bool o, int k, string x);

    private static string HistoryPath(ulong peer) => Path.Combine(Settings.DataDir, "chats", $"{peer}.jsonl");

    private static List<ChatMessage> LoadHistory(ulong peer)
    {
        var list = new List<ChatMessage>();
        try
        {
            var path = HistoryPath(peer);
            if (!File.Exists(path)) return list;
            foreach (var line in File.ReadLines(path).TakeLast(500))
            {
                var h = JsonSerializer.Deserialize<HistoryLine>(line);
                if (h == null) continue;
                list.Add(new ChatMessage
                {
                    Time = h.t, Outgoing = h.o, Kind = (MsgKind)h.k, Text = h.x,
                    State = h.o ? MsgState.Delivered : MsgState.Received
                });
            }
        }
        catch { }
        return list;
    }

    private static void AppendHistory(ulong peer, ChatMessage m)
    {
        try
        {
            var path = HistoryPath(peer);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, JsonSerializer.Serialize(new HistoryLine(m.Time, m.Outgoing, (int)m.Kind, m.Text)) + "\n");
        }
        catch { }
    }
}
