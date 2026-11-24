using System.Text;

namespace QuasarBridge.Services;

public sealed class SimpleFileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly LogLevel _minLevel;
    private readonly long _maxBytes;
    private StreamWriter _writer;

    public SimpleFileLoggerProvider(string path, LogLevel minLevel = LogLevel.Information, long maxBytes = 5_000_000)
    {
        _minLevel = minLevel;
        _path = path;
        _maxBytes = Math.Max(512_000, maxBytes);
        _writer = OpenWriter(append: true);
    }

    public ILogger CreateLogger(string categoryName) => new SimpleFileLogger(this, _lock, categoryName, _minLevel);

    internal void WriteLine_NoLock(string line) => _writer.WriteLine(line);

    internal void MaybeRotate_NoLock()
    {
        try
        {
            var fi = new FileInfo(_path);
            if (fi.Exists && fi.Length < _maxBytes) return;
            _writer.Dispose();
            if (fi.Exists)
            {
                var bak = _path + ".1";
                if (File.Exists(bak)) File.Delete(bak);
                File.Move(_path, bak, overwrite: true);
            }
            _writer = OpenWriter(append: false);
        }
        catch
        {
            _writer = OpenWriter(append: true);
        }
    }

    private StreamWriter OpenWriter(bool append)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var stream = new FileStream(_path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        return new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Dispose()
    {
        lock (_lock) { _writer.Dispose(); }
    }

    private sealed class SimpleFileLogger : ILogger
    {
        private readonly SimpleFileLoggerProvider _provider;
        private readonly object _lock;
        private readonly string _category;
        private readonly LogLevel _minLevel;

        public SimpleFileLogger(SimpleFileLoggerProvider provider, object l, string category, LogLevel minLevel)
        {
            _provider = provider; _lock = l; _category = category; _minLevel = minLevel;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= _minLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            // В файл пишем без ANSI-подсветки — только текст.
            var msg = Ansi.Strip(formatter(state, exception));
            var line = $"{DateTime.Now:HH:mm:ss.fff} {Short(logLevel)}: {_category}[{eventId.Id}] {msg}";
            if (exception != null) line += Environment.NewLine + exception;
            lock (_lock)
            {
                _provider.MaybeRotate_NoLock();
                _provider.WriteLine_NoLock(line);
            }
        }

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
    }
}