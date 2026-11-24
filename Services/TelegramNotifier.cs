using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using QuasarBridge.Options;

namespace QuasarBridge.Services;

/// <summary>Фоновая очередь push в Telegram (перехваты, connect/disconnect).</summary>
public sealed class TelegramNotifier : BackgroundService, ITelegramNotifier
{
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly IHttpClientFactory _httpFactory;
    private readonly IOptions<TelegramOptions> _tg;
    private readonly IOptions<QuasarBridgeOptions> _bridge;
    private readonly ILogger<TelegramNotifier> _logger;

    public TelegramNotifier(
        IHttpClientFactory httpFactory,
        IOptions<TelegramOptions> tg,
        IOptions<QuasarBridgeOptions> bridge,
        ILogger<TelegramNotifier> logger)
    {
        _httpFactory = httpFactory;
        _tg = tg;
        _bridge = bridge;
        _logger = logger;
    }

    public void Enqueue(string html)
    {
        if (!_bridge.Value.TelegramNotifyEnabled) return;
        if (!_tg.Value.NotifyOnEvents) return;
        if (string.IsNullOrWhiteSpace(_tg.Value.BotToken)) return;
        _queue.Writer.TryWrite(html);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var html in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try { await BroadcastAsync(html, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "TELEGRAM NOTIFY failed");
            }
        }
    }

    private async Task BroadcastAsync(string html, CancellationToken ct)
    {
        var token = _tg.Value.BotToken;
        var users = _tg.Value.AllowedUserIds;
        if (users.Length == 0) return;

        var http = _httpFactory.CreateClient("telegram");
        foreach (var uid in users)
        {
            using var resp = await http.PostAsJsonAsync(
                $"https://api.telegram.org/bot{token}/sendMessage",
                new
                {
                    chat_id = uid,
                    text = html,
                    parse_mode = "HTML",
                    disable_web_page_preview = true
                }, ct);
            if (!resp.IsSuccessStatusCode)
                _logger.LogDebug("TELEGRAM NOTIFY chat={uid} HTTP {code}", uid, (int)resp.StatusCode);
        }
    }
}

public interface ITelegramNotifier
{
    void Enqueue(string html);
}