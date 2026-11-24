using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;

namespace QuasarBridge.Services;

/// <summary>
/// DTO входящего кадра: вместо сырого дампа в лог попадает разобранное содержимое —
/// тип (AAPI/OGG/TEXT/BIN), размер, UUID сессии/сообщений, известные директивы
/// протокола, русские фразы Алисы/станции и короткое превью (или hex для бинарных).
/// <see cref="Format"/> собирает одну строку с ANSI-подсветкой; файловый логгер
/// вырезает escape-последовательности, поэтому в файле строка остаётся чистой.
/// </summary>
public sealed class FrameDto
{
    public const int PreviewChars = 160;

    public required long ConnId { get; init; }
    public required string Direction { get; init; }     // "S→U" | "U→S"
    public required long Seq { get; init; }
    public required string Kind { get; init; }          // AAPI | OGG | TEXT | BIN+utf8 | BIN
    public required int Length { get; init; }
    public string? SessionId { get; init; }             // первый UUID в payload
    public int ExtraIds { get; init; }                  // сколько ещё UUID
    public IReadOnlyList<string> Markers { get; init; } = [];
    public IReadOnlyList<string> Speech { get; init; } = [];
    public string? Preview { get; init; }               // печатаемое содержимое (обрезано)
    public string? Hex { get; init; }                   // hex-превью, если текст не распознан

    // Что считаем «значимыми словами» протокола (из наблюдений за трафиком uni.ws).
    private static readonly string[] MarkerWords =
    [
        "tts_play_placeholder", "simple_text", "open_app", "OpusHead",
        "DISCONNECT_CAUSE", "ErrorOk", "NetworkError", "notify", "speech", "speak",
    ];

    private const int MaxMarkers = 6;
    private const int MaxSpeech = 3;
    private const int MaxSpeechChars = 60;

    private static readonly Regex UuidRx = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled, matchTimeout: TimeSpan.FromMilliseconds(200));

    private static readonly Regex SpeechRx = new(
        "[\u0400-\u04FF][\u0400-\u04FF .,!?'’\\-]{2,}",
        RegexOptions.Compiled, matchTimeout: TimeSpan.FromMilliseconds(200));

    public static string ClassifyKind(ReadOnlySpan<byte> data, WebSocketMessageType type, string? text)
    {
        if (MediaFrame.IsCloudAudio(data)) return "OGG";
        if (MediaFrame.IsAapi(data)) return "AAPI";
        if (type == WebSocketMessageType.Text) return "TEXT";
        return text is not null ? "BIN+utf8" : "BIN";
    }

    public static FrameDto Parse(long connId, string dir, long seq, byte[] data, WebSocketMessageType type, string? text)
    {
        // Latin1 = посимвольное отображение байтов: безопасно искать ASCII-маркеры и UUID.
        var latin1 = Encoding.Latin1.GetString(data);

        string? sessionId = null;
        var extra = 0;
        foreach (Match m in UuidRx.Matches(latin1))
        {
            sessionId ??= m.Value;
            extra++;
        }
        if (sessionId is not null) extra--;

        List<string>? markers = null;
        foreach (var w in MarkerWords)
        {
            if (markers is { Count: >= MaxMarkers }) break;
            if (latin1.Contains(w, StringComparison.OrdinalIgnoreCase))
                (markers ??= []).Add(w);
        }

        // Русские фразы ищем в UTF-8-декодировании (несовместимые байты станут '?', не помеха).
        List<string>? speech = null;
        var utf8 = Encoding.UTF8.GetString(data);
        for (var m = SpeechRx.Match(utf8); m.Success && (speech?.Count ?? 0) < MaxSpeech; m = m.NextMatch())
        {
            var frag = m.Value.Trim();
            if (frag.Length < 3) continue;
            if (frag.Length > MaxSpeechChars) frag = frag[..MaxSpeechChars] + "…";
            speech ??= [];
            if (!speech.Contains(frag, StringComparer.OrdinalIgnoreCase))
                speech.Add(frag);
        }

        string? previewOut = null;
        string? hexOut = null;
        if (text is not null)
        {
            var p = Sanitize(text);
            if (p.Length > 0) previewOut = p;
        }
        if (previewOut is null) hexOut = ToHexPreview(data, 32);

        return new FrameDto
        {
            ConnId = connId, Direction = dir, Seq = seq,
            Kind = ClassifyKind(data, type, text), Length = data.Length,
            SessionId = sessionId, ExtraIds = Math.Max(0, extra),
            Markers = markers ?? [], Speech = speech ?? [],
            Preview = previewOut,
            Hex = hexOut,
        };
    }

    /// <summary>Одноцветная однострочная сводка кадра с ANSI-подсветкой.</summary>
    public string Format()
    {
        var sb = new StringBuilder(256);
        sb.Append(Ansi.Dim).Append("[c").Append(ConnId).Append(']').Append(Ansi.Reset).Append(' ');
        sb.Append(Direction == "S→U" ? Ansi.Cyan : Ansi.BrightMagenta).Append(Direction).Append(Ansi.Reset).Append(' ');
        sb.Append(Ansi.Dim).Append('#').Append(Seq).Append(Ansi.Reset).Append(' ');
        sb.Append(KindColor(Kind)).Append(Kind).Append(Ansi.Reset).Append(' ');
        sb.Append(Ansi.Dim).Append(Length).Append('B').Append(Ansi.Reset);

        if (SessionId is not null)
        {
            sb.Append(' ').Append(Ansi.BrightBlue).Append(SessionId).Append(Ansi.Reset);
            if (ExtraIds > 0)
                sb.Append(Ansi.Dim).Append(" (+" + ExtraIds + " id)").Append(Ansi.Reset);
        }

        foreach (var m in Markers)
            sb.Append(' ').Append(Ansi.Bold).Append(m).Append(Ansi.Reset);
        foreach (var sp in Speech)
            sb.Append(' ').Append(Ansi.BrightGreen).Append('«').Append(sp).Append('»').Append(Ansi.Reset);

        var tail = Preview ?? Hex;
        if (tail is not null)
            sb.Append(' ').Append(Ansi.Dim).Append(tail).Append(Ansi.Reset);

        return sb.ToString();
    }

    private static string KindColor(string kind) => kind switch
    {
        "AAPI" => Ansi.BrightYellow,
        "OGG" => Ansi.Green,
        "TEXT" => Ansi.BrightBlue,
        _ => Ansi.Dim,
    };

    /// <summary>Убирает non-printable и «кракозябры» U+FFFD, обрезает до PreviewChars.</summary>
    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, PreviewChars + 8));
        foreach (var ch in s)
        {
            if (sb.Length >= PreviewChars)
            {
                sb.Append('…');
                break;
            }
            if (ch is '\r' or '\n') sb.Append(' ');
            else if (ch == '\uFFFD' || char.IsControl(ch)) sb.Append('·');
            else sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static string ToHexPreview(byte[] data, int maxBytes)
    {
        var n = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(n * 2 + 3);
        for (int i = 0; i < n; i++) sb.Append(data[i].ToString("x2"));
        if (data.Length > n) sb.Append("…");
        return sb.ToString();
    }
}
