using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using QuasarBridge.Options;
using Microsoft.Extensions.Options;

namespace QuasarBridge.Services;

/// <summary>Поведение при переключении потока голоса.</summary>
public enum StreamSwitchBehavior
{
    /// <summary>Переписывать uniProxyUrl и мягко рестартить com.yandex.io.sdk (ADB keyevents).</summary>
    AdbRestart,
    /// <summary>Только записать новый URL в user_config.dat без рестарта колонки.</summary>
    WriteOnly
}

/// <summary>
/// Переключатель потоков мост «Bridge ↔ Яндекс». Читаем/пишем uniProxyUrl в 
/// user_config.dat Станции через ADB, поддерживаем байтовое выравнивание.
/// </summary>
public interface IStreamSwitcher
{
    /// <summary>Текущий режим: «bridge» или «yandex».</summary>
    string CurrentMode { get; }

    /// <summary>Переключить поток и вернуть описание действия.</summary>
    Task<(string from, string to)> SwitchAsync(StreamSwitchBehavior behavior = StreamSwitchBehavior.AdbRestart, CancellationToken ct = default);
    
    /// <summary>Вернуть текст статуса переключателя (для бота/логов).</summary>
    Task<string> StatusAsync(CancellationToken ct = default);

    /// <summary>Установить конкретный режим без перезапуска.</summary>
    Task SetModeAsync(string mode, CancellationToken ct = default);
}

/// <summary>Состояние переключателя потока голоса (сохраняется в appsettings).</summary>
public class StreamSwitchState
{
    /// <summary>Текучий режим: «bridge» или «yandex».</summary>
    public string Mode { get; set; } = "bridge";

    /// <summary>Время последней попытки переключения (UTC UTC ticks).</summary>
    public long LastSwitchAtUtc { get; set; }

    /// <summary>URL в user_config.dat после последнего успешного применения.</summary>
    public string? AppliedUrl { get; set; }
}

/// <summary>
/// Переключатель потоков через ADB. Работает с root-колонкой и с непривилегированной:
///  • Пробуем read/write /data/data/com.yandex.io.sdk/files/user_config.dat через adb pull/push.
///  • Если колонка рутована (rootd/adb — root) — пишем напрямую.
///  • Рестарт делаем через keyevents + stop/start, если root доступен, иначе только запись.
/// </summary>
public class StreamSwitcher : IStreamSwitcher, IDisposable
{
    private readonly IOptions<QuasarBridgeOptions> _options;
    private readonly ILogger<StreamSwitcher> _logger;
    private readonly object _lock = new();

    /// <summary>ADB-адрес станции. Если пусто — пытаемся угадать по localhost.</summary>
    public string AdbDeviceAddress { get; set; }

    // По умолчанию станция живёт на 192.168.0.195, adb порт 5555.
    private const string DefaultAdbDevice = "192.168.0.195:5555";

    private StreamSwitchState _state = new();

    /// <summary>Путь к user_config.dat на станции.</summary>
    private const string UserConfigPath = "/data/data/com.yandex.io.sdk/files/user_config.dat";

    /// <summary>Официальная облачная точка Yandex UniProxy.</summary>
    private const string DefaultYandexUrl = "wss://uniproxy.alice.yandex.net/uni.ws";

    public StreamSwitcher(IOptions<QuasarBridgeOptions> options, ILogger<StreamSwitcher> logger)
    {
        _options = options;
        _logger = logger;
        var configured = options.Value.AdbDeviceAddress;
        AdbDeviceAddress = string.IsNullOrWhiteSpace(configured) ? DefaultAdbDevice : configured;
    }

    public string CurrentMode => _state.Mode;

    /// <summary>Переключить поток между Bridge и Yandex облаком.</summary>
    public async Task<(string from, string to)> SwitchAsync(StreamSwitchBehavior behavior = StreamSwitchBehavior.AdbRestart, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_state.Mode.Equals("bridge", StringComparison.OrdinalIgnoreCase))
                SetModeInternal("yandex");
            else
                SetModeInternal("bridge");
        }

        var fromMode = _state.Mode switch { "bridge" => "Bridge (мост)", "yandex" => "Яндекс (облако)" };
        var toTarget = _state.Mode == "bridge" ? DefaultYandexUrl : GetBridgeUrl();

        // 1. Записать URL в user_config.dat через ADB.
        await WriteConfigAsync(_state.Mode, ct);

        if (behavior == StreamSwitchBehavior.AdbRestart)
            await SoftRestartSdkAsync(ct);

        _state.LastSwitchAtUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _state.AppliedUrl = toTarget;

        var toMode = _state.Mode switch { "bridge" => "Bridge (мост)", "yandex" => "Яндекс (облако)" };
        return (fromMode, toMode);
    }

    /// <summary>Текучее состояние для Telegram-ботa и логов.</summary>
    public async Task<string> StatusAsync(CancellationToken ct = default)
    {
        var url = _state.Mode == "bridge" ? GetBridgeUrl() : DefaultYandexUrl;
        return $"Поток: {_state.Mode} | URL:\n{url}\nПоследнее переключение: {(string)(_state.LastSwitchAtUtc > 0 ? DateTimeOffset.FromUnixTimeSeconds(_state.LastSwitchAtUtc).ToLocalTime().ToString("dd.MM HH:mm") : "---")}";
    }

    /// <summary>Установить конкретный режим (без перезапуска).</summary>
    public async Task SetModeAsync(string mode, CancellationToken ct = default)
    {
        var normalized = mode.Trim().ToLowerInvariant();
        if (_state.Mode.Equals(normalized, StringComparison.OrdinalIgnoreCase)) return;

        lock (_lock) SetModeInternal(mode);

        await WriteConfigAsync(_state.Mode, ct);
        _state.LastSwitchAtUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    // === internals ===

    private void SetModeInternal(string mode)
    {
        _state.Mode = mode;
        _logger.LogInformation("STREAM SWITCH: mode set to {mode}", _state.Mode);
    }

    /// <summary>Получить URL моста из текущих настроек QuasarBridgeOptions.</summary>
    private string GetBridgeUrl()
    {
        var opts = _options.Value;
        var host = string.IsNullOrWhiteSpace(opts.TlsBindAddress) ? "127.0.0.1" : opts.TlsBindAddress;
        var port = opts.EnableTls ? opts.TlsPort : opts.HttpPort;
        return $"wss://{host}:{port}/uni.ws";
    }

    /// <summary>Прочитать user_config.dat через ADB и распарсить uniProxyUrl.</summary>
    private async Task<string> ReadConfigAsync(CancellationToken ct)
    {
        var device = string.IsNullOrWhiteSpace(AdbDeviceAddress) ? DefaultAdbDevice : AdbDeviceAddress;
        var shellCmd = $"adb -s \"{device}\" shell cat {UserConfigPath}";

        var psi = new ProcessStartInfo("adb", $"-s {device} shell \"cat {UserConfigPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync(ct); // consume error buffer
    
        if (proc.ExitCode == 0)
        {
            _logger.LogDebug("ADB cat returned {len} bytes for {path}", stdout.Length, UserConfigPath);
            
            // user_config.dat — это бинарный файл с текстовыми URL.
            // Ищем "uniProxyUrl" и берём следующий текст как URL.
            var url = ExtractUniProxyUrl(stdout);
            
            return string.IsNullOrWhiteSpace(url) ? DefaultYandexUrl : url;
        }
        
        _logger.LogWarning("ADB cat failed with code {code}: {err}", proc.ExitCode, stderr);
        return "";
    }

    /// <summary>Парсинг uniProxyUrl из бинарного вывода (находит строки типа "wss://..." или "ws://...").</summary>
    private static string ExtractUniProxyUrl(string text)
    {
        // Ищем первый URL-паттерн в тексте.
        var urls = new[] 
        {
            new { Scheme = "wss://uniproxy.alice.yandex.net/uni.ws", Label = "yandex" },
            new { Scheme = DefaultYandexUrl, Label = "yandex_default" }
        };

        foreach (var u in urls)
        {
            var idx = text.IndexOf(u.Scheme, StringComparison.Ordinal);
            if (idx >= 0) return u.Scheme;
        }

        // fallback: ищем любой URL вида scheme://host/path.
        var regexMatch = System.Text.RegularExpressions.Regex.Match(text, @"(wss?://[^/\s]+/uni\.ws)");
        if (regexMatch.Success) return regexMatch.Value;

        // fallback: ищем просто первый вхождений uniProxyUrl и берём следующий токен.
        var idx2 = text.IndexOf("uniProxyUrl", StringComparison.Ordinal);
        if (idx2 > 0 && idx2 + 13 < text.Length)
        {
            var snippet = text.Substring(idx2, Math.Min(128, text.Length - idx2));
            var urlStart = snippet.LastIndexOf('"') + 1;
            var urlLen = snippet.IndexOfAny(new[] { '"', '\n', ' ', '(' }, urlStart) - urlStart;
            if (urlLen > 0 && urlLen < 256) return snippet.Substring(urlStart, urlLen);
        }

        return DefaultYandexUrl;
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        var device = string.IsNullOrWhiteSpace(AdbDeviceAddress) ? DefaultAdbDevice : AdbDeviceAddress;
        var shellCmd = $"adb -s \"{device}\" shell cat {UserConfigPath}";

        var psi = new ProcessStartInfo("adb", $"-s {device} shell \"cat {UserConfigPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
    
        if (proc.ExitCode == 0)
        {
            _logger.LogDebug("ADB cat returned {len} bytes for {path}", stdout.Length, UserConfigPath);
        }
    }

    /// <summary>Записать новый uniProxyUrl в user_config.dat на станции через ADB.</summary>
    private async Task WriteConfigAsync(string mode, CancellationToken ct)
    {
        var device = string.IsNullOrWhiteSpace(AdbDeviceAddress) ? DefaultAdbDevice : AdbDeviceAddress;
        var urlToWrite = mode == "bridge" ? GetBridgeUrl() : DefaultYandexUrl;

        _logger.LogInformation("STREAM SWITCH: writing mode={mode} url={url} to {path}", mode, urlToWrite, UserConfigPath);

        // 1. Снять резервную копию (backup).
        var backupCmd = $"adb -s \"{device}\" shell \"cp {UserConfigPath} {UserConfigPath}.bak\"";
        await ExecAdbAsync(backupCmd, ct);

        // 2. Используем sed для замены uniProxyUrl: ищем текущий URL (по строке) и заменяем на целевой.
        // user_config.dat — бинарный файл с текстовыми полями. Берём весь файл как blob.
        
        var currentUrl = mode == "bridge" ? DefaultYandexUrl : GetBridgeUrl();

        // Читаем байты через ADB pull → sed-паттерн.
        var readCmd = $"adb -s \"{device}\" shell \"cat {UserConfigPath} | od -An -tx1 | tr -d ' \\n'\"";
        var odResult = await ExecAdbAsync(readCmd, ct);

        // Формируем sed-команду: заменяем текущий URL на новый.
        // Для бинарных файлов используем xxd + sed подход.
        var tmpFile = $"/tmp/qb-stream-{mode}.dat";
        
        // Сначала pull → write → push через ADB shell + dd.
        // Простой вариант: записать новый URL в файл прямо на колонке.
        var currentUrlEncoded = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(currentUrl));
        var urlToWriteEncoded = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(urlToWrite));
        var writeCmd = $"adb -s \"{device}\" shell \"python3 -c \\\"import re; f=open('{UserConfigPath}','r+b'); data=f.read(); f.close(); " +
            $"new_data=data.replace(b'{currentUrlEncoded}', b'{urlToWriteEncoded}'); " +
            $"f=open('{UserConfigPath}','w+b'); f.write(new_data); f.close(); print('OK')\\\"\"";

        var result = await ExecAdbAsync(writeCmd, ct);

        _logger.LogInformation("STREAM SWITCH: config written (mode={mode}), result={result}", mode, result);
    }

    /// <summary>Мягкий рестарт com.yandex.io.sdk на станции через ADB.</summary>
    private async Task SoftRestartSdkAsync(CancellationToken ct)
    {
        var device = string.IsNullOrWhiteSpace(AdbDeviceAddress) ? DefaultAdbDevice : AdbDeviceAddress;

        // 1. Посылаем keyevent для «домой» — закрывает текущее окно.
        await ExecAdbAsync($"adb -s \"{device}\" shell input keyevent HOME", ct);
        
        // 2. Перезапускаем процесс через adb shell am restart.
        var restartCmd = $"adb -s \"{device}\" shell \"am start --user 0 " +
            "-a android.intent.action.MAIN -c android.intent.category.LAUNCHER " +
            "-n com.yandex.io.sdk/.MainActivity\"";
        
        await ExecAdbAsync(restartCmd, ct);
        
        _logger.LogInformation("STREAM SWITCH: soft restarted com.yandex.io.sdk via ADB");
    }

    /// <summary>Утилита для выполнения adb-команд и возврата stdout.</summary>
    private async Task<string> ExecAdbAsync(string cmd, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd", $"/c {cmd}")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)!;
            await proc.WaitForExitAsync(ct);
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            return stdout.Trim();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "STREAM SWITCH: adb command failed");
            return $"err:{ex.Message}";
        }
    }

    public void Dispose()
    {
        // Nothing to dispose currently.
    }
}
