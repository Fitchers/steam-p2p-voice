using System.Text;

namespace SteamCall.Net;

/// <summary>Протокол SteamCall поверх Steam P2P. Первый байт пакета — его тип.</summary>
internal static class Proto
{
    /// <summary>Версия протокола. 1 — голос Steam (v1.0.x), 2 — свой захват + Opus, 3 — сессия звонка с возвратом, 4 — камера и курсор на трансляции, 5 — удалённое управление.</summary>
    public const byte Version = 5;

    /// <summary>С какой версии протокола можно разговаривать (голос Opus появился в v2).</summary>
    public const byte MinCompatible = 2;

    // Каналы Steam P2P
    public const int ChMain = 0;   // сигнализация, голос, чат, присутствие
    public const int ChScreen = 1; // данные демонстрации экрана
    public const int ChFile = 2;   // данные файлов
    public const int ChCamera = 3; // кадры камеры

    // --- Звонок ---
    public const byte Call = 1;        // [ver][session u32]
    public const byte Accept = 2;      // [ver][session u32]
    public const byte Decline = 3;
    public const byte Hangup = 4;
    public const byte LegacyVoice = 5; // голос Steam из v1.0.x — игнорируем
    public const byte Ping = 6;
    public const byte Voice = 7;       // [seq u16][opus]

    // --- Сессия звонка «как в Discord» (v3) ---
    public const byte Leave = 12;        // [session u32] — вышел, но звонок живёт ещё 2 минуты
    public const byte Rejoin = 13;       // [ver][session u32] — вернуться в звонок без повторного вызова
    public const byte RejoinAccept = 14; // [ver][session u32]
    public const byte RejoinDeny = 15;   // [session u32] — звонок уже завершён

    // --- Присутствие («есть ли у друга запущенный SteamCall», работает и в невидимке) ---
    public const byte Hello = 10;      // [ver]
    public const byte HelloAck = 11;   // [ver]

    // --- Чат ---
    public const byte Chat = 20;       // [id u32][utf8]
    public const byte ChatAck = 21;    // [id u32]

    // --- Экран ---
    public const byte ScreenStart = 30; // [w u16][h u16]
    public const byte ScreenStop = 31;
    public const byte ScreenChunk = 32; // [frame u32][chunk u16][last u8][tiles…]
    public const byte ScreenAck = 33;   // [frame u32][chunk u16]
    public const byte ScreenAudio = 34; // [seq u16][opus stereo 48k] — звук трансляции

    // --- Курсор зрителя на рабочем столе показывающего (v4) ---
    public const byte PointerMove = 35; // [x u16][y u16] — доли экрана 0…65535, ненадёжно ~30 Гц
    public const byte PointerHide = 36;
    public const byte PointerPing = 37; // [x u16][y u16] — щелчок: «смотри сюда»

    // --- Камера (v4) ---
    public const byte CameraFrame = 50; // [frame u32][jpeg] — канал ChCamera
    public const byte CameraAck = 51;   // [frame u32] — канал ChCamera
    public const byte CameraStop = 52;  // основной канал

    // --- Удалённое управление (v5): только с разрешения показывающего экран ---
    public const byte ControlRequest = 60; // зритель просит управление
    public const byte ControlGrant = 61;   // показывающий разрешил
    public const byte ControlDeny = 62;    // отказал
    public const byte ControlRevoke = 63;  // любая сторона: управление закончено
    public const byte InputMouse = 64;     // [kind u8][x u16][y u16][data i16] kind: 0 move,1 down,2 up,3 wheel,4 hwheel
    public const byte InputKey = 65;       // [vk u16][up u8]
    public const byte InputChar = 66;      // [utf16 u16] — печать символа (независимо от раскладки)
    public const byte ClipboardText = 67;  // [utf8] — общий текстовый буфер обмена

    // --- Файлы ---
    public const byte FileOffer = 40;    // [id u32][size i64][name utf8]
    public const byte FileAccept = 41;   // [id u32]
    public const byte FileDecline = 42;  // [id u32]
    public const byte FileCancel = 43;   // [id u32][fromSender u8]
    public const byte FileChunk = 44;    // [id u32][offset i64][data]
    public const byte FileChunkAck = 45; // [id u32]
    public const byte FileComplete = 46; // [id u32]
}

/// <summary>Сборка пакета: тип + поля (little-endian).</summary>
internal sealed class PacketWriter
{
    private readonly MemoryStream _ms = new();
    private readonly BinaryWriter _w;

    public PacketWriter(byte type)
    {
        _w = new BinaryWriter(_ms, Encoding.UTF8, leaveOpen: true);
        _w.Write(type);
    }

    public PacketWriter U8(byte v) { _w.Write(v); return this; }
    public PacketWriter U16(ushort v) { _w.Write(v); return this; }
    public PacketWriter U32(uint v) { _w.Write(v); return this; }
    public PacketWriter I32(int v) { _w.Write(v); return this; }
    public PacketWriter I64(long v) { _w.Write(v); return this; }
    public PacketWriter Bytes(ReadOnlySpan<byte> v) { _w.Write(v); return this; }
    public PacketWriter Utf8(string s) { _w.Write(Encoding.UTF8.GetBytes(s)); return this; }

    public byte[] ToArray() { _w.Flush(); return _ms.ToArray(); }
}

/// <summary>Чтение полей пакета (после байта типа).</summary>
internal sealed class PacketReader
{
    private readonly byte[] _d;
    private int _p;

    public PacketReader(byte[] data) { _d = data; _p = 1; }

    public byte Type => _d[0];
    public int Remaining => _d.Length - _p;

    public byte U8() => _d[_p++];
    public ushort U16() { var v = BitConverter.ToUInt16(_d, _p); _p += 2; return v; }
    public uint U32() { var v = BitConverter.ToUInt32(_d, _p); _p += 4; return v; }
    public int I32() { var v = BitConverter.ToInt32(_d, _p); _p += 4; return v; }
    public long I64() { var v = BitConverter.ToInt64(_d, _p); _p += 8; return v; }
    public ReadOnlySpan<byte> Bytes(int n) { var s = new ReadOnlySpan<byte>(_d, _p, n); _p += n; return s; }
    public ReadOnlySpan<byte> Rest() => Bytes(Remaining);
    public string Utf8Rest() => Encoding.UTF8.GetString(Rest());
}
