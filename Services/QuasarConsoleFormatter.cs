using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace QuasarBridge.Services;

/// <summary>
/// Консольный форматтер: «HH:mm:ss.fff уровень: Категория сообщение», где
/// время/категория — серые, уровень подсвечен по значению, а ANSI из сообщения
/// (цветной FrameDto и размеченные события) выводится как есть.
/// В файл лога ANSI не попадает — его вырезает SimpleFileLoggerProvider.
/// </summary>
public sealed class QuasarConsoleFormatter : ConsoleFormatter
{
    public const string FormatterName = "quasar";

    public QuasarConsoleFormatter() : base(FormatterName) { }

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null) return;

        var now = DateTime.Now;
        textWriter.Write(Ansi.Dim);
        textWriter.Write(now.ToString("HH:mm:ss.fff"));
        textWriter.Write(Ansi.Reset);
        textWriter.Write(' ');
        textWriter.Write(LevelColor(logEntry.LogLevel));
        textWriter.Write(Short(logEntry.LogLevel));
        textWriter.Write(":");
        textWriter.Write(Ansi.Reset);
        textWriter.Write(' ');
        textWriter.Write(Ansi.Dim);
        textWriter.Write(ShortCategory(logEntry.Category));
        textWriter.Write(Ansi.Reset);
        textWriter.Write(' ');
        if (message is not null) textWriter.Write(message);
        if (logEntry.Exception is not null)
        {
            textWriter.WriteLine();
            textWriter.Write(Ansi.Red);
            textWriter.Write(logEntry.Exception);
            textWriter.Write(Ansi.Reset);
        }
        textWriter.WriteLine();
    }

    private static string LevelColor(LogLevel l) => l switch
    {
        LogLevel.Trace or LogLevel.Debug => Ansi.Dim,
        LogLevel.Information => Ansi.BrightGreen,
        LogLevel.Warning => Ansi.BrightYellow,
        LogLevel.Error => Ansi.BrightRed,
        LogLevel.Critical => Ansi.BrightRed,
        _ => Ansi.Reset,
    };

    private static string Short(LogLevel l) => l switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => "info"
    };

    /// <summary>QuasarBridge.Services.UniProxyService → UniProxyService</summary>
    private static string ShortCategory(string category)
    {
        var i = category.LastIndexOf('.');
        return i >= 0 && i < category.Length - 1 ? category[(i + 1)..] : category;
    }
}
