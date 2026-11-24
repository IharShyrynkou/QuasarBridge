using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using QuasarBridge.Data;

namespace QuasarBridge.Services;

/// <summary>
/// Пайплайн хода: подсказка пользователя + полный облачный ответ → LLM (JSON) → passthrough / локальное действие.
/// </summary>
public sealed class TurnPipeline
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly LLMService _llm;
    private readonly IOptions<LLMOptions> _opts;
    private readonly ILogger<TurnPipeline> _logger;

    public TurnPipeline(LLMService llm, IOptions<LLMOptions> opts, ILogger<TurnPipeline> logger)
    {
        _llm = llm;
        _opts = opts;
        _logger = logger;
    }

    public TurnSnapshot BuildSnapshot(long connId, IReadOnlyList<string> userHints, IReadOnlyList<BufferedFrame> cloudFrames)
    {
        var cloud = ExtractCloudText(cloudFrames);
        var user = userHints.Count == 0 ? "(голос, без текста на проводе)" : string.Join(" · ", userHints.Distinct());
        var bytes = cloudFrames.Sum(f => f.Data.Length);
        return new TurnSnapshot(connId, user, cloud, cloudFrames.Count, bytes);
    }

    public async Task<TurnPipelineResult> EvaluateAsync(TurnSnapshot snap, CancellationToken ct)
    {
        if (!_opts.Value.VoiceRouterEnabled)
            return new TurnPipelineResult(TurnDisposition.Passthrough, null, null);

        _logger.LogInformation("TURN [c{conn}] USER hint={user}", snap.ConnId, Truncate(snap.UserHint, 200));
        _logger.LogInformation("TURN [c{conn}] CLOUD ({frames} frames, {bytes}B): {text}",
            snap.ConnId, snap.CloudFrameCount, snap.CloudBytes, Truncate(snap.CloudText, 1200));

        // Быстрый путь: те же маркеры, что и в seed-правиле сериалов.
        if (MatchesSeriesMarkers(snap.CloudText))
        {
            var fast = new LlmTurnDecision
            {
                Action = "open_app",
                Rule = DbInitializer.SampleRuleName,
                Args = DbInitializer.PotPlayerPath,
                Reason = "series marker"
            };
            _logger.LogInformation("TURN [c{conn}] LLM skipped (marker hit) → {action}", snap.ConnId, fast.Action);
            return new TurnPipelineResult(TurnDisposition.ExecuteLocal, ToRouteDecision(fast), fast);
        }

        string json;
        try
        {
            json = await _llm.AskRouterAsync(snap.UserHint, snap.CloudText, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TURN [c{conn}] LLM router failed → passthrough", snap.ConnId);
            return new TurnPipelineResult(TurnDisposition.Passthrough, null, null);
        }

        _logger.LogInformation("TURN [c{conn}] LLM raw: {json}", snap.ConnId, Truncate(json, 800));

        var decision = ParseDecision(json);
        if (decision is null)
        {
            _logger.LogWarning("TURN [c{conn}] LLM JSON parse failed → passthrough", snap.ConnId);
            return new TurnPipelineResult(TurnDisposition.Passthrough, null, null);
        }

        _logger.LogInformation("TURN [c{conn}] DECISION action={action} rule={rule} args={args} reason={reason}",
            snap.ConnId, decision.Action, decision.Rule, decision.Args, decision.Reason);

        return decision.Action.ToLowerInvariant() switch
        {
            "open_app" => new TurnPipelineResult(TurnDisposition.ExecuteLocal, ToRouteDecision(decision), decision),
            "silence" => new TurnPipelineResult(TurnDisposition.SilenceCloud, ToRouteDecision(decision), decision),
            _ => new TurnPipelineResult(TurnDisposition.Passthrough, null, decision)
        };
    }

    private static bool MatchesSeriesMarkers(string cloud)
    {
        if (string.IsNullOrWhiteSpace(cloud)) return false;
        foreach (var m in DbInitializer.SeriesCloudMarkers)
        {
            if (cloud.Contains(m, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return cloud.Contains("tv_open_series", StringComparison.OrdinalIgnoreCase)
               || cloud.Contains("video_play", StringComparison.OrdinalIgnoreCase);
    }

    private static RouteDecision ToRouteDecision(LlmTurnDecision d) => new()
    {
        Route = MessageRoute.Local,
        Rule = d.Rule ?? "llm_router",
        Action = d.Action,
        ActionPayload = string.IsNullOrWhiteSpace(d.Args) ? DbInitializer.PotPlayerPath : d.Args,
        Preview = d.Reason
    };

    private static LlmTurnDecision? ParseDecision(string raw)
    {
        var trimmed = raw.Trim();
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            return JsonSerializer.Deserialize<LlmTurnDecision>(trimmed[start..(end + 1)], JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractCloudText(IReadOnlyList<BufferedFrame> frames)
    {
        var sb = new StringBuilder();
        foreach (var f in frames)
        {
            if (CloudReplyGate.IsOgg(f.Data)) continue;
            var dto = FrameDto.Parse(0, "U→S", 0, f.Data, f.Type, TryDecode(f.Data));
            foreach (var sp in dto.Speech)
                sb.Append('«').Append(sp).Append("» ");
            if (dto.Preview is not null)
                sb.Append(dto.Preview).Append(' ');
        }
        return sb.ToString().Trim();
    }

    private static string? TryDecode(byte[] data)
    {
        try
        {
            var s = Encoding.UTF8.GetString(data);
            return s.Any(c => c is >= '\u0400' and <= '\u04FF' or >= ' ' and <= '~') ? s : null;
        }
        catch { return null; }
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}