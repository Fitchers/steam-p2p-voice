using Steamworks;

namespace SteamCall.Net;

/// <summary>
/// «Есть ли у друга запущенный SteamCall» — напрямую по P2P, независимо от статуса Steam.
/// Работает и когда друг в невидимке: Steam показывает «не в сети», а SteamCall отвечает на Hello.
/// Опрашиваем только избранных и открытый чат, раз в 8 секунд.
/// </summary>
internal sealed class Presence
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(25);

    private readonly Transport _net;
    private DateTime _lastProbe = DateTime.MinValue;

    public Presence(Transport net)
    {
        _net = net;
        _net.ControlReceived += (from, r) =>
        {
            if (r.Type == Proto.Hello) _net.Send(from, new PacketWriter(Proto.HelloAck).U8(Proto.Version));
        };
    }

    /// <summary>Друг сейчас с запущенным SteamCall (по ответам на P2P).</summary>
    public bool IsAppOnline(SteamId id) => _net.SeenWithin(id, OnlineWindow);

    /// <summary>Разослать Hello тем, за кем следим (вызывать из UI-таймера).</summary>
    public void Tick(IEnumerable<ulong> watch)
    {
        if (DateTime.Now - _lastProbe < Interval) return;
        _lastProbe = DateTime.Now;
        foreach (var id in watch.Distinct())
            _net.Send(id, new PacketWriter(Proto.Hello).U8(Proto.Version), P2PSend.Reliable);
    }
}
