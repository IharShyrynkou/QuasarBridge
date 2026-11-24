using System.Text.Json.Serialization;

namespace QuasarBridge.Services;

/// <summary>Снимок одного голосового хода: подсказка с станции + текст облачного ответа.</summary>
public sealed record TurnSnapshot(long ConnId, string UserHint, string CloudText, int CloudFrameCount, int CloudBytes);

/// <summary>JSON-решение LLM-маршрутизатора.</summary>
public sealed class LlmTurnDecision
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = "passthrough";

    [JsonPropertyName("rule")]
    public string? Rule { get; set; }

    [JsonPropertyName("args")]
    public string? Args { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public enum TurnDisposition
{
    Passthrough,
    ExecuteLocal,
    SilenceCloud
}

public sealed record TurnPipelineResult(TurnDisposition Disposition, RouteDecision? LocalDecision, LlmTurnDecision? Llm);