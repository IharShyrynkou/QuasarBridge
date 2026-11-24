using System.Net.Http.Json;
using System.Text;
using System.Net.Http;
using Microsoft.Extensions.Options;
using QuasarBridge.Options;

namespace QuasarBridge.Services;

/// <summary>Режим LLM-ассистента (подскажи / слышь).</summary>
public enum LlMode
{
    /// <summary>Ассистент — развёрнутые ответы.</summary>
    Assistant,
    /// <summary>Роаст-персона — короткие хлесткие реплики.</summary>
    Roast
}

/// <summary>Конфигурация LLM-модуля (хранится в appsettings.json).</summary>
public class LLMOptions
{
    public const string SectionName = "LLM";

    /// <summary>Базовый URL OpenAI-совместимого API для ассистента.</summary>
    public string AssistantBaseUrl { get; set; } = "https://api.openai.com/v1";
    /// <summary>Модель для ассистента (gpt-4o, gpt-4o-mini и др.).</summary>
    public string AssistantModel { get; set; } = "gpt-4o";
    /// <summary>API ключ для ассистента.</summary>
    public string AssistantApiKey { get; set; } = "";

    /// <summary>Базовый URL LLM (роаст).</summary>
    public string LlmBaseUrl { get; set; } = "https://api.x.ai/v1";
    /// <summary>Модель для роаст-персоны.</summary>
    public string LlmModel { get; set; } = "grok-4.5";
    /// <summary>API ключ для роаст.</summary>
    public string LlmApiKey { get; set; } = "";

    /// <summary>Путь к директории с горячими промтами (относительно ContentRoot).</summary>
    public string PromptsDir { get; set; } = "prompts";

    /// <summary>Голосовой пайплайн: после полного ответа облака спрашивать LLM-маршрутизатор.</summary>
    public bool VoiceRouterEnabled { get; set; } = true;
}

/// <summary>
/// LLM-ассистент: «Алиса, подскажи...» и «Алиса, слышь...».
/// Поддерживает OpenAI-совместимые API (GPT-4o, Grok, Ollama, vLLM).
/// Горячая смена промтов — текстовые файлы в директории.
/// </summary>
public class LLMService
{
    private readonly IOptions<LLMOptions> _llmOptions;
    private readonly ILogger<LLMService> _logger;
    private readonly IHttpClientFactory _httpFactory;

    /// <summary>Кэш промтов: key=filename, value=prompt text.</summary>
    private Dictionary<string, string> _promptsCache = new();
    private DateTimeOffset _promptsLastLoad = DateTimeOffset.MinValue;

    public LLMService(IOptions<LLMOptions> llmOptions, IHttpClientFactory httpFactory, ILogger<LLMService> logger)
    {
        _llmOptions = llmOptions;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    /// <summary>Запрос к LLM и получение ответа.</summary>
    public async Task<string> AskAsync(string message, LlMode mode = LlMode.Assistant, CancellationToken ct = default)
    {
        _logger.LogInformation("LLM ASK mode={mode} msg=\"{msg}\"", mode, message);

        var promptText = GetPrompt(mode);
        var systemPrompt = $"Ты — голосовой ассистент. Отвечай кратко и по делу (как будто говоришь человеку). Отвечай на языке пользователя.\n\nПравило ответа:\n{promptText}";

        object response;
        var baseUrl = mode == LlMode.Assistant ? _llmOptions.Value.AssistantBaseUrl : _llmOptions.Value.LlmBaseUrl;
        var model = mode == LlMode.Assistant ? _llmOptions.Value.AssistantModel : _llmOptions.Value.LlmModel;
        var apiKey = mode == LlMode.Assistant ? _llmOptions.Value.AssistantApiKey : _llmOptions.Value.LlmApiKey;
        response = await CallOpenAIAsync("llm-chat", systemPrompt, message, baseUrl, model, apiKey, mode, ct);

        return ExtractText(response);
    }

    /// <summary>Маршрутизатор голосового хода — ответ только JSON.</summary>
    public async Task<string> AskRouterAsync(string userHint, string cloudText, CancellationToken ct = default)
    {
        var routerPrompt = GetPromptByName("router");
        var systemPrompt =
            $"{routerPrompt}\n\nВсегда отвечай одним JSON-объектом, без пояснений.";

        var userMessage = $"Запрос пользователя (подсказка):\n{userHint}\n\nОтвет облака Яндекса:\n{cloudText}";
        var opts = _llmOptions.Value;
        var response = await CallOpenAIAsync(
            "llm-router", systemPrompt, userMessage,
            opts.AssistantBaseUrl, opts.AssistantModel, opts.AssistantApiKey,
            LlMode.Assistant, ct);
        return ExtractText(response);
    }

    /// <summary>Перезагрузить горячие промты (перечитать с диска).</summary>
    public void ReloadPrompts()
    {
        var opts = _llmOptions.Value;
        // При запуске через dotnet run BaseDirectory = bin/Debug, поэтому поднимаемся на уровень выше.
        var candidate = Path.Combine(AppContext.BaseDirectory, opts.PromptsDir);
        if (!Directory.Exists(candidate))
        {
            // Пробуем выйти из bin/ в корень проекта.
            candidate = Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory) ?? AppContext.BaseDirectory, opts.PromptsDir);
        }
        
        if (!Directory.Exists(candidate))
        {
            _logger.LogWarning("LLM prompts directory not found: {dir}", candidate);
            return;
        }

        var newPrompts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        
        foreach (var file in Directory.GetFiles(candidate, "*.txt"))
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var content = File.ReadAllText(file);
                newPrompts[name] = content;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read prompt file: {file}", file);
            }
        }

        lock (_promptsCache)
        {
            _promptsCache = newPrompts;
            _promptsLastLoad = DateTimeOffset.UtcNow;
        }

        _logger.LogInformation("LLM loaded {count} prompts from {dir}, last reload={time}", 
            newPrompts.Count, candidate, _promptsLastLoad);
    }

    /// <summary>Получить текст промта для режима.</summary>
    private string GetPrompt(LlMode mode)
    {
        lock (_promptsCache)
        {
            // Если кэш пуст или старше 5 минут — перегрузить.
            if (_promptsLastLoad == DateTimeOffset.MinValue || 
                DateTimeOffset.UtcNow - _promptsLastLoad > TimeSpan.FromMinutes(5))
            {
                ReloadPrompts();
            }
        }

        return GetPromptByName(mode == LlMode.Assistant ? "podskazhi" : "slysh", mode);
    }

    private string GetPromptByName(string key, LlMode? mode = null)
    {
        lock (_promptsCache)
        {
            if (_promptsLastLoad == DateTimeOffset.MinValue ||
                DateTimeOffset.UtcNow - _promptsLastLoad > TimeSpan.FromMinutes(5))
                ReloadPrompts();
        }

        lock (_promptsCache)
        {
            if (_promptsCache.TryGetValue(key, out var prompt))
                return prompt;

            if (mode is null) return "Отвечай кратко и по делу.";
            
            // Фолбэк: если файл не найден в кэше — использовать дефолтный.
            return mode == LlMode.Assistant
                ? "Ты — умный помощник. Отвечаешь точно и структурированно."
                : "Ты — роаст-персона. Отвечаешь коротко, с сарказмом.";
        }
    }

    /// <summary>Вызов OpenAI-совместимого API (chat completions).</summary>
    private async Task<object> CallOpenAIAsync(
        string clientName,
        string systemPrompt,
        string userMessage,
        string baseUrl,
        string model,
        string apiKey,
        LlMode mode,
        CancellationToken ct)
    {
        var client = _httpFactory.CreateClient(clientName);
        var url = $"{baseUrl.TrimEnd('/')}/chat/completions";

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        var llMode = mode; // явная локальная копия чтобы не теньилась.
        var requestBody = new
        {
            model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage }
            },
            temperature = llMode == LlMode.Assistant ? 0.7 : 1.2,
            max_tokens = llMode == LlMode.Assistant ? 4096 : 400
        };

        req.Content = JsonContent.Create(requestBody);
        using var response = await client.SendAsync(req, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<object>() ?? new { };
    }

    /// <summary>Извлечь текст из ответа OpenAI.</summary>
    private static string ExtractText(object response)
    {
        if (response is System.Text.Json.Nodes.JsonNode node)
        {
            // Проверяем путь до choice[0].message.content.
            var choices = node["choices"] as System.Text.Json.Nodes.JsonArray;
            if (choices != null && choices.Count > 0)
            {
                var message = choices[0]["message"];
                if (message != null)
                {
                    return message["content"]?.GetValue<string>() ?? "[пусто]";
                }
            }
            
            // Фолбэк: serailize весь response.
            return node.ToString() ?? "[пусто]";
        }
        
        return response?.ToString() ?? "[пусто]";
    }

}
