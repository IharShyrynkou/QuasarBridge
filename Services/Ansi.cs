using System.Text.RegularExpressions;

namespace QuasarBridge.Services;

/// <summary>
/// ANSI-константы для подсветки консоли. const-строки, поэтому склеиваются
/// с шаблонами логгера на этапе компиляции ([c{id}] + Ansi.Green + "CONNECTED" …).
/// В файл лога и в Telegram эти последовательности вырезаются Ansi.Strip'ом.
/// </summary>
public static class Ansi
{
    private static readonly Regex Rx = new("\x1b\\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    /// <summary>Убирает ANSI-escape-последовательности (для файла лога и Telegram).</summary>
    public static string Strip(string s) => Rx.Replace(s, "");

    public const string Reset = "\x1b[0m";
    public const string Bold = "\x1b[1m";
    public const string Dim = "\x1b[90m";        // серый (служебное: тайминги, превью, hex)
    public const string Red = "\x1b[31m";
    public const string Green = "\x1b[32m";
    public const string Yellow = "\x1b[33m";
    public const string Blue = "\x1b[34m";
    public const string Magenta = "\x1b[35m";
    public const string Cyan = "\x1b[36m";
    public const string BrightRed = "\x1b[91m";
    public const string BrightGreen = "\x1b[92m";
    public const string BrightYellow = "\x1b[93m";
    public const string BrightBlue = "\x1b[94m";
    public const string BrightMagenta = "\x1b[95m";
    public const string BrightCyan = "\x1b[96m";
}
