using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuasarBridge.Data;
using QuasarBridge.Options;

namespace QuasarBridge.Services;

/// <summary>
/// Telegram-бот управления мостом: long-polling getUpdates, без вебхуков.
/// /status — состояние прокси; /events — последние перехваты; /rules — список
/// правил с кнопками вкл/выкл; /log — хвост файла лога; /id, /ping, /help.
/// </summary>
public sealed class TelegramBotService(
    IHttpClientFactory httpFactory,
    IServiceScopeFactory scopeFactory,
    IOptions<QuasarBridgeOptions> bridgeOptions,
    IOptions<TelegramOptions> options,
    ProxyState state,
    MessageRouter router,
    IStreamSwitcher switcher,
    RuntimeBridgeConfig runtime,
    ILogger<TelegramBotService> logger,
    LLMService llm) : BackgroundService
{
    private readonly HttpClient _http = httpFactory.CreateClient("telegram");
    private long _offset;
    private bool _warnedOpenAccess;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var token = options.Value.BotToken;
        if (string.IsNullOrWhiteSpace(token))
        {
            logger.LogInformation("TELEGRAM BOT" + Ansi.Dim + " disabled (no Telegram:BotToken)" + Ansi.Reset);
            return;
        }

        var backoff = TimeSpan.FromSeconds(1);
        try
        {
            // Прошлые накопившиеся апдейты не играем — стартуем с "хвоста".
            var tail = await GetJsonAsync(token, "getUpdates?offset=-1&timeout=0", ct);
            foreach (var u in tail?.AsArray() ?? new JsonArray())
                _offset = Math.Max(_offset, (long?)u?["update_id"] ?? 0) + 1;

            var me = await GetJsonAsync(token, "getMe", ct);
            logger.LogInformation("TELEGRAM BOT" + Ansi.BrightGreen + " connected" + Ansi.Reset + " as @{user}",
                (string?)me?["username"] ?? "?");

            // Меню "/" в поле ввода Telegram.
            await PostJsonAsync(token, "setMyCommands", new JsonObject
            {
                ["commands"] = new JsonArray
                {
                    Cmd("status", "Состояние моста"),
                    Cmd("card", "PNG-карточка статуса"),
                    Cmd("events", "Последние перехваты"),
                    Cmd("rules", "Правила: вкл/выкл"),
                    Cmd("log", "Хвост лога"),
                    Cmd("switch", "Поток: мост/яндекс"),
                    Cmd("podskazhi", "Подскажи (LLM ассистент)"),
                    Cmd("slysh", "Слышь (роаст-персона)"),
                    Cmd("mode", "Режим observe|hybrid"),
                    Cmd("reload", "Перезагрузить правила"),
                    Cmd("id", "Мой Telegram ID"),
                    Cmd("help", "Справка")
                }
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("TELEGRAM BOT" + Ansi.Yellow + " handshake failed" + Ansi.Reset + ": {error}", ex.Message);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await GetJsonAsync(token, $"getUpdates?timeout=25&offset={_offset}", ct);
                backoff = TimeSpan.FromSeconds(1);
                if (updates is null) continue;

                foreach (var update in updates.AsArray())
                {
                    _offset = Math.Max(_offset, (long?)update?["update_id"] ?? 0) + 1;
                    try { await HandleUpdateAsync(token, update!, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "[telegram] failed to handle update {id}", (long?)update?["update_id"]);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("TELEGRAM BOT" + Ansi.Yellow + " poll error" + Ansi.Reset +
                                  ", retry in {delay:c}: {error}", backoff, ex.Message);
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }

        logger.LogInformation("TELEGRAM BOT" + Ansi.Yellow + " stopped" + Ansi.Reset);
    }

    // ---------- dispatch ----------

    private async Task HandleUpdateAsync(string token, JsonNode update, CancellationToken ct)
    {
        if (update["message"] is JsonNode msg)
        {
            var chatId = (long?)msg["chat"]?["id"] ?? 0;
            var userId = (long?)msg["from"]?["id"] ?? 0;
            var text = (string?)msg["text"] ?? "";
            if (!Allowed(token, userId, chatId, ct)) return;

            var (reply, markup, photo) = await DispatchAsync(userId, text, ct);
            if (photo) await SendPhotoAsync(token, chatId, ct);
            else await SendMessageAsync(token, chatId, reply, markup ?? MainKeyboard(), ct);
        }
        else if (update["callback_query"] is JsonNode cb)
        {
            var cbId = (string?)cb["id"];
            var userId = (long?)cb["from"]?["id"] ?? 0;
            var chatId = (long?)cb["message"]?["chat"]?["id"] ?? 0;
            var messageId = (long?)cb["message"]?["message_id"] ?? 0;
            var data = (string?)cb["data"] ?? "";
            if (!Allowed(token, userId, chatId, ct))
            {
                await PostJsonAsync(token, "answerCallbackQuery",
                    new JsonObject { ["callback_query_id"] = cbId }, ct);
                return;
            }

            if (data.StartsWith("r:"))
            {
                var handle = (string?)cb["from"]?["username"];
                var who = string.IsNullOrEmpty(handle) ? userId.ToString() : "@" + handle;
                var note = await ToggleRuleAsync(int.Parse(data[2..]), who, ct);
                await EditAsync(token, cbId, chatId, messageId, note,
                    await BuildRulesPageAsync(note, ct), await BuildRulesKeyboardAsync(ct), ct);
                return;
            }

            if (data == "v:card")
            {
                await SendPhotoAsync(token, chatId, ct);
                await PostJsonAsync(token, "answerCallbackQuery",
                    new JsonObject { ["callback_query_id"] = cbId, ["text"] = "📸 готово" }, ct);
                return;
            }

            if (data == "v:switch")
            {
                var info = await switcher.StatusAsync(ct);
                await PostJsonAsync(token, "editMessageText", new JsonObject
                {
                    ["chat_id"] = chatId,
                    ["message_id"] = messageId,
                    ["text"] = $"<b>Переключатель потоков</b>\n\n{Esc(info)}\n\nТап по кнопке — переключить режим.",
                    ["parse_mode"] = "HTML",
                    ["reply_markup"] = Inline(Row(("🔄 Переключить", "v:switch-toggle")), Row(("🔄 Обновить", "v:switch")))
                }, ct);
                await PostJsonAsync(token, "answerCallbackQuery",
                    new JsonObject { ["callback_query_id"] = cbId, ["text"] = "🔄" }, ct);
                return;
            }

            if (data == "v:switch-toggle")
            {
                var (from, to) = await switcher.SwitchAsync(ct: ct);
                var info = await switcher.StatusAsync(ct);
                await PostJsonAsync(token, "editMessageText", new JsonObject
                {
                    ["chat_id"] = chatId,
                    ["message_id"] = messageId,
                    ["text"] = $"<b>Поток переключён</b>\n\n{Esc(from)} → {to}\n\n{Esc(info)}\n\nТап по кнопке — снова.",
                    ["parse_mode"] = "HTML",
                    ["reply_markup"] = Inline(Row(("🔄 Переключить", "v:switch-toggle")), Row(("🔄 Обновить", "v:switch")))
                }, ct);
                await PostJsonAsync(token, "answerCallbackQuery",
                    new JsonObject { ["callback_query_id"] = cbId, ["text"] = $"{from} → {to}" }, ct);
                return;
            }

            var (text, markup) = data switch
            {
                "v:status" => (BuildStatus(), StatusMarkup()),
                "v:events" => (await BuildEventsAsync(10, ct), Inline(Row(("🔄 Обновить", "v:events")))),
                "v:log" => (BuildLogTail(15), Inline(Row(("🔄 Обновить", "v:log")))),
                "v:rules" => (await BuildRulesPageAsync(null, ct), await BuildRulesKeyboardAsync(ct)),
                _ => ("", (JsonObject?)null)
            };
            if (markup is null)
            {
                await PostJsonAsync(token, "answerCallbackQuery",
                    new JsonObject { ["callback_query_id"] = cbId, ["text"] = "неизвестная кнопка" }, ct);
                return;
            }
            await EditAsync(token, cbId, chatId, messageId, "обновлено", text, markup, ct);
        }
    }

    private async Task EditAsync(string token, string? cbId, long chatId, long messageId,
        string note, string text, JsonObject markup, CancellationToken ct)
    {
        await PostJsonAsync(token, "answerCallbackQuery",
            new JsonObject { ["callback_query_id"] = cbId, ["text"] = note }, ct);
        await PostJsonAsync(token, "editMessageText", new JsonObject
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["text"] = text,
            ["parse_mode"] = "HTML",
            ["reply_markup"] = markup
        }, ct);
    }

    // ---------- dispatch ----------

    private async Task<(string Text, JsonObject? Markup, bool Photo)> DispatchAsync(
        long userId, string raw, CancellationToken ct)
    {
        var parts = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts.Length > 0 ? parts[0].Split('@')[0].ToLowerInvariant() : "";

        // Кнопки reply-клавиатуры присылают текст без "/" — маппим по ключевому слову.
        if (cmd.Length > 0 && cmd[0] != '/')
        {
            var low = raw.ToLowerInvariant();
            cmd =
                low.Contains("статус") ? "/status" :
                low.Contains("карточк") ? "/card" :
                low.Contains("событи") ? "/events" :
                low.Contains("правил") ? "/rules" :
                low.Contains("поток") ? "/switch" :
                low.Contains("подскажи") ? "/podskazhi" :
                low.Contains("слышь") || low.Contains("роаст") ? "/slysh" :
                low.Contains("лог") ? "/log" :
                low.Contains("помощ") ? "/help" : cmd;
        }
        var arg = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "";
        var firstArg = parts.Length > 1 ? parts[1] : "";

        return cmd switch
        {
            "/start" or "/help" => (HelpText(), null, false),
            "/id" => ($"Ваш Telegram ID: <code>{userId}</code>", null, false),
            "/ping" => ($"🟢 pong, активных сессий: {state.ActiveConnections}", null, false),
            "/status" => (BuildStatus(), StatusMarkup(), false),
            "/card" => ("", null, true),
            "/events" => (await BuildEventsAsync(ParseInt(firstArg, 10), ct), Inline(Row(("🔄 Обновить", "v:events"))), false),
            "/rules" => (await BuildRulesPageAsync(null, ct), await BuildRulesKeyboardAsync(ct), false),
            "/switch" => (Esc(await switcher.StatusAsync()), Inline(Row(("🔄 Переключить", "v:switch-toggle")), Row(("🔄 Обновить", "v:switch"))), false),
            "/mode" => (SetMode(firstArg), null, false),
            "/reload" => (await ReloadRulesAsync(ct), null, false),
            "/podskazhi" => (await AskLLMAsync(LlMode.Assistant, arg, ct), null, false),
            "/slysh" => (await AskLLMAsync(LlMode.Roast, arg, ct), null, false),
            "/log" => (BuildLogTail(ParseInt(firstArg, 15)), Inline(Row(("🔄 Обновить", "v:log"))), false),
            "" => ("…", null, false),
            _ => ($"Не знаю «{Esc(raw.Trim())}». Нажми кнопку меню или /help.", null, false)
        };
    }

    private static string HelpText() =>
        "<b>QuasarBridge</b> — кнопки внизу, команды тоже работают:\n" +
        "📊 Статус — состояние моста, 📸 Карточка — PNG-снимок\n" +
        "⚙️ Правила — вкл/выкл тапом, 🔄 Потоки — Bridge ↔ Яндекс\n" +
        "🧠 Подскажи — LLM помощник, 💬 Слышь — роаст-персона\n" +
        "📜 Лог — хвост лога, ❓ Помощь\n\n" +
        "Команды: /status /card /events [N] /rules /log [N] /mode observe|hybrid /reload\n" +
        "/podskazhi вопрос… · /slysh реплика…";

    // ---------- keyboards ----------

    private static JsonObject MainKeyboard() => new()
    {
        ["keyboard"] = new JsonArray
        {
            new JsonArray { "📊 Статус", "📸 Карточка" },
            new JsonArray { "⚙️ Правила", "🔄 Потоки" },
            new JsonArray { "🧠 Подскажи", "💬 Слышь" },
            new JsonArray { "📜 Лог", "❓ Помощь" }
        },
        ["resize_keyboard"] = true,
        ["is_persistent"] = true,
        ["input_field_placeholder"] = "Команда или кнопка…"
    };

    private static JsonObject StatusMarkup() => Inline(
        Row(("📸 Карточка", "v:card")),
        Row(("🔄 Обновить", "v:status")));

    private static JsonArray Row(params (string Text, string Data)[] buttons)
    {
        var row = new JsonArray();
        foreach (var (text, data) in buttons)
            row.Add(new JsonObject { ["text"] = text, ["callback_data"] = data });
        return row;
    }

    private static JsonObject Inline(params JsonArray[] rows)
    {
        var kbd = new JsonArray();
        foreach (var r in rows) kbd.Add(r);
        return new JsonObject { ["inline_keyboard"] = kbd };
    }

    private static JsonObject Cmd(string command, string description) =>
        new() { ["command"] = command, ["description"] = description };

    // ---------- commands ----------

    private string BuildStatus()
    {
        var o = bridgeOptions.Value;
        var up = DateTimeOffset.Now - state.StartedAt;
        var online = state.ActiveConnections > 0;
        var sb = new System.Text.StringBuilder();
        sb.Append(online ? "🟢" : "🔴").Append(" <b>QuasarBridge</b>  (аптайм ")
          .Append($"{(int)up.TotalDays:00}.{up.Hours:00}:{up.Minutes:00}:{up.Seconds:00}").Append(")\n");
        sb.Append(online ? $"Станция: активна ({state.ActiveConnections})" : "Станция: нет активной сессии").Append('\n');
        sb.Append($"сессий всего: {state.TotalConnections}, режим: <b>{Esc(runtime.Mode)}</b> (cfg {Esc(o.Mode)})\n");
        sb.Append($"held всего: {state.TotalHeldFrames}, ADB: {Esc(o.AdbDeviceAddress)}\n");
        sb.Append($"S→U: {state.MessagesStationToUpstream} / {Size(state.BytesStationToUpstream)}, ")
          .Append($"U→S: {state.MessagesUpstreamToStation} / {Size(state.BytesUpstreamToStation)}\n");
        sb.Append($"правила: rev {router.Revision} (вкл. {router.RuleCount})\n");
        if (state.LastConnectedAt is { } c) sb.Append("подключена: ").Append(c.ToString("HH:mm:ss")).Append('\n');
        if (state.LastDisconnectedAt is { } d) sb.Append("отключена: ").Append(d.ToString("HH:mm:ss")).Append('\n');
        if (!string.IsNullOrWhiteSpace(state.LastError)) sb.Append("последняя ошибка: ").Append(Esc(state.LastError));
        return sb.ToString().TrimEnd();
    }

    private async Task<string> BuildEventsAsync(int take, CancellationToken ct)
    {
        take = Math.Clamp(take, 1, 50);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<QuasarBridgeDbContext>();
        var rows = await db.InterceptEvents.AsNoTracking()
            .OrderByDescending(e => e.Id).Take(take).ToListAsync(ct);
        if (rows.Count == 0) return "Перехватов пока нет.";

        var sb = new System.Text.StringBuilder($"<b>Последние {rows.Count} перехватов:</b>\n");
        foreach (var e in rows)
        {
            var preview = e.Preview ?? "";
            if (preview.Length > 60) preview = preview[..60] + "…";
            sb.Append("· ").Append(e.At.ToLocalTime().ToString("HH:mm:ss")).Append(' ')
              .Append(e.Direction == "station->cloud" ? "🎙" : "🔊").Append(' ')
              .Append(Esc(preview)).Append(" → ")
              .Append(Esc(e.RuleName ?? e.Route ?? "?")).Append("/").Append(Esc(e.ActionResult ?? e.Action ?? "?"))
              .Append(" · ").Append(Size(e.PayloadBytes)).Append('\n');
        }
        return Trim(sb.ToString().TrimEnd());
    }

    private async Task<string> BuildRulesPageAsync(string? note, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        if (note is not null) sb.Append(Esc(note)).Append("\n\n");
        sb.Append($"<b>Правила</b> (rev {router.Revision}). Тап по кнопке — вкл/выкл.\n");

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<QuasarBridgeDbContext>();
        var rows = await db.RoutingRules.AsNoTracking().OrderBy(r => r.Priority).ThenBy(r => r.Id).ToListAsync(ct);
        if (rows.Count == 0) { sb.Append("(пусто)"); return sb.ToString(); }

        foreach (var r in rows)
            sb.Append(r.Enabled ? "✅ " : "⬜ ").Append(Esc(r.Name))
              .Append(" — ").Append(Esc(r.Route)).Append(", prio ").Append(r.Priority).Append('\n');
        return Trim(sb.ToString().TrimEnd());
    }

    private async Task<JsonObject> BuildRulesKeyboardAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<QuasarBridgeDbContext>();
        var rows = await db.RoutingRules.AsNoTracking().OrderBy(r => r.Priority).ThenBy(r => r.Id).ToListAsync(ct);

        var keyboard = new JsonArray();
        JsonArray? row = null;
        foreach (var r in rows)
        {
            if (row is null || row.Count == 2) { row = new JsonArray(); keyboard.Add(row); }
            row.Add(new JsonObject
            {
                ["text"] = (r.Enabled ? "⏻ " : "⭘ ") + r.Name,
                ["callback_data"] = $"r:{r.Id}"
            });
        }
        keyboard.Add(Row(("🔄 Обновить", "v:rules")));
        return new JsonObject { ["inline_keyboard"] = keyboard };
    }

    private async Task<string> ToggleRuleAsync(int id, string who, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<QuasarBridgeDbContext>();
        var rule = await db.RoutingRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null) return "правило не найдено";

        rule.Enabled = !rule.Enabled;
        rule.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await router.ReloadAsync(ct);
        logger.LogInformation("TELEGRAM BOT" + Ansi.BrightCyan + " RULE {state}" + Ansi.Reset +
                              " {name} by tg user {uid}", rule.Enabled ? "ON" : "OFF", rule.Name, who);
        return $"{rule.Name}: {(rule.Enabled ? "включено" : "выключено")}";
    }

    private string BuildLogTail(int lines)
    {
        lines = Math.Clamp(lines, 1, 40);
        var path = bridgeOptions.Value.LogFilePath;
        if (!Path.IsPathRooted(path))
            path = Path.Combine(AppContext.BaseDirectory, path);
        if (!File.Exists(path)) return $"Лог не найден: {path}";

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var tail = new Queue<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                tail.Enqueue(line);
                if (tail.Count > lines) tail.Dequeue();
            }
            return Trim("<pre>" + Esc(string.Join('\n', tail)) + "</pre>");
        }
        catch (Exception ex)
        {
            return $"Не удалось прочитать лог: {Esc(ex.Message)}";
        }
    }

    // ---------- telegram plumbing ----------

    private bool Allowed(string token, long userId, long chatId, CancellationToken ct)
    {
        var allowed = options.Value.AllowedUserIds;
        if (allowed.Length == 0)
        {
            if (!_warnedOpenAccess)
            {
                _warnedOpenAccess = true;
                logger.LogWarning("TELEGRAM BOT" + Ansi.Yellow + " OPEN ACCESS" + Ansi.Reset +
                                  " — Telegram:AllowedUserIds пуст, отвечает всем");
            }
            return true;
        }
        if (allowed.Contains(userId)) return true;

        logger.LogInformation("TELEGRAM BOT" + Ansi.Yellow + " DENIED" + Ansi.Reset + " user={uid}", userId);
        _ = SendMessageAsync(token, chatId,
            $"Доступа нет. Ваш ID: <code>{userId}</code> — добавьте его в Telegram:AllowedUserIds.", null, ct);
        return false;
    }

    private async Task<JsonNode?> GetJsonAsync(string token, string methodAndQuery, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"https://api.telegram.org/bot{token}/{methodAndQuery}", ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        var json = ParseCheck(resp, body, methodAndQuery.Split('?')[0]);
        return json?["result"];
    }

    private async Task PostJsonAsync(string token, string method, JsonObject payload, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync($"https://api.telegram.org/bot{token}/{method}", payload, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        ParseCheck(resp, body, method);
    }

    private Task SendMessageAsync(string token, long chatId, string html, JsonObject? markup, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["chat_id"] = chatId,
            ["text"] = html,
            ["parse_mode"] = "HTML",
            ["disable_web_page_preview"] = true
        };
        if (markup is not null) payload["reply_markup"] = markup;
        return PostJsonAsync(token, "sendMessage", payload, ct);
    }

    /// <summary>PNG-карточка состояния через sendPhoto (multipart upload).</summary>
    private async Task SendPhotoAsync(string token, long chatId, CancellationToken ct)
    {
        var o = bridgeOptions.Value;
        var up = DateTimeOffset.Now - state.StartedAt;
        var png = StatusCardRenderer.Render(new StatusCardData(
            state.ActiveConnections > 0, state.ActiveConnections, state.TotalConnections,
            runtime.Mode, $"{(int)up.TotalDays:00}.{up.Hours:00}:{up.Minutes:00}:{up.Seconds:00}",
            state.MessagesStationToUpstream, state.BytesStationToUpstream,
            state.MessagesUpstreamToStation, state.BytesUpstreamToStation,
            $"rev {router.Revision} · вкл. {router.RuleCount}", DateTime.Now, state.LastError,
            switcher.CurrentMode, DescribeTls(o), "Ollama (см. /healthz)", state.TotalHeldFrames));

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString()), "chat_id");
        form.Add(new StringContent("HTML"), "parse_mode");
        form.Add(new StringContent($"<b>QuasarBridge</b> — снимок {DateTime.Now:HH:mm:ss}"), "caption");
        var img = new ByteArrayContent(png);
        img.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        form.Add(img, "photo", "status-card.png");

        using var resp = await _http.PostAsync($"https://api.telegram.org/bot{token}/sendPhoto", form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        ParseCheck(resp, body, "sendPhoto");
        logger.LogInformation("TELEGRAM BOT" + Ansi.BrightCyan + " CARD" + Ansi.Reset +
                              " sent ({kb:0.#} KiB)", png.Length / 1024.0);
    }

    private JsonNode? ParseCheck(HttpResponseMessage resp, string body, string method)
    {
        JsonNode? json = null;
        try { json = JsonNode.Parse(body); } catch { /* non-json error body */ }
        if (!resp.IsSuccessStatusCode || json?["ok"]?.GetValue<bool>() != true)
        {
            var desc = (string?)json?["description"] ?? body;
            throw new InvalidOperationException($"{method}: HTTP {(int)resp.StatusCode} {desc}");
        }
        return json;
    }

    // ---------- helpers ----------

    private async Task<string> AskLLMAsync(LlMode mode, string? question, CancellationToken ct)
    {
        var prompt = string.IsNullOrWhiteSpace(question)
            ? "Кратко: что сейчас важно про QuasarBridge?"
            : question;
        var result = await llm.AskAsync(prompt, mode, ct);
        return $"<b>LLM ({(mode == LlMode.Assistant ? "Подскажи" : "Слышь")})</b>\n{Esc(result)}";
    }

    private string SetMode(string? arg)
    {
        var m = (arg ?? "").Trim().ToLowerInvariant();
        if (m is not ("observe" or "hybrid"))
            return "Использование: /mode observe или /mode hybrid";
        runtime.Mode = m;
        logger.LogInformation("TELEGRAM BOT MODE → {mode}", m);
        return $"Режим маршрутизации: <b>{Esc(m)}</b>";
    }

    private async Task<string> ReloadRulesAsync(CancellationToken ct)
    {
        await router.ReloadAsync(ct);
        return $"Правила перезагружены. revision=<code>{router.Revision}</code>, count={router.RuleCount}";
    }

    private static string DescribeTls(QuasarBridgeOptions o)
    {
        if (!o.EnableTls) return "TLS off";
        try
        {
            var path = Path.IsPathRooted(o.TlsCertPath) ? o.TlsCertPath : Path.Combine(AppContext.BaseDirectory, o.TlsCertPath);
            var cert = X509Certificate2.CreateFromPemFile(path);
            return $"до {cert.NotAfter:yyyy-MM-dd}";
        }
        catch
        {
            return "cert ?";
        }
    }

    private static int ParseInt(string? s, int def) =>
        int.TryParse(s, out var v) ? v : def;

    private static string Size(long bytes) => bytes switch
    {
        >= 1_048_576 => $"{bytes / 1_048_576.0:F1} MB",
        >= 1_024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B"
    };

    private const int MaxLen = 3900; // из 4096 с запасом

    private static string Trim(string s) =>
        s.Length <= MaxLen ? s : "…" + s[^MaxLen..];

    private static string Esc(string? s) => WebUtility.HtmlEncode(s ?? "");
}
