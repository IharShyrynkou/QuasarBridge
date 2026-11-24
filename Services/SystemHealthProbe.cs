using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using QuasarBridge.Options;

namespace QuasarBridge.Services;

public sealed class SystemHealthProbe(
    IOptions<QuasarBridgeOptions> bridge,
    IOptions<TelegramOptions> telegram,
    IOptions<LLMOptions> llm,
    IHttpClientFactory httpFactory,
    IStreamSwitcher switcher,
    MessageRouter router,
    ProxyState state,
    RuntimeBridgeConfig runtime)
{
    public async Task<object> SnapshotAsync(CancellationToken ct = default)
    {
        var o = bridge.Value;
        var tls = ProbeTls(o);
        var llmOk = await ProbeLlmAsync(ct);
        var adb = ProbeAdb(o.AdbDeviceAddress);
        return new
        {
            status = "ok",
            mode = runtime.Mode,
            routingRevision = router.Revision,
            routingRules = router.RuleCount,
            proxy = state.Snapshot(o.ListenUrl, o.UpstreamUrl, "/uni.ws"),
            configuredMode = o.Mode,
            upstream = o.UpstreamUrl,
            doh = o.ResolveUpstreamViaDoh,
            telegram = new
            {
                enabled = !string.IsNullOrWhiteSpace(telegram.Value.BotToken),
                notify = telegram.Value.NotifyOnEvents,
                allowedUsers = telegram.Value.AllowedUserIds.Length
            },
            llm = new { ok = llmOk.Ok, url = llm.Value.AssistantBaseUrl, model = llm.Value.AssistantModel, voiceRouter = llm.Value.VoiceRouterEnabled, error = llmOk.Error },
            adb,
            tls,
            stream = switcher.CurrentMode,
            proxyHeldFrames = state.TotalHeldFrames,
            activeConnections = state.ActiveConnections
        };
    }

    private static object ProbeTls(QuasarBridgeOptions o)
    {
        try
        {
            if (!o.EnableTls || string.IsNullOrWhiteSpace(o.TlsCertPath)) return new { enabled = false };
            var path = Path.IsPathRooted(o.TlsCertPath) ? o.TlsCertPath : Path.Combine(AppContext.BaseDirectory, o.TlsCertPath);
            if (!File.Exists(path)) return new { enabled = true, error = "cert file missing", path };
            var cert = X509Certificate2.CreateFromPemFile(path);
            return new { enabled = true, subject = cert.Subject, notAfter = cert.NotAfter.ToUniversalTime(), daysLeft = (int)(cert.NotAfter - DateTime.UtcNow).TotalDays };
        }
        catch (Exception ex)
        {
            return new { enabled = o.EnableTls, error = ex.Message };
        }
    }

    private async Task<(bool Ok, string? Error)> ProbeLlmAsync(CancellationToken ct)
    {
        var url = $"{llm.Value.AssistantBaseUrl.TrimEnd('/')}/models";
        try
        {
            var http = httpFactory.CreateClient("llm-router");
            using var resp = await http.GetAsync(url, ct);
            return (resp.IsSuccessStatusCode, resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static object ProbeAdb(string device)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(device) ? "192.168.0.195:5555" : device;
            var psi = new ProcessStartInfo("adb", $"-s {target} get-state")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit(3000);
            var stdout = proc.StandardOutput.ReadToEnd().Trim();
            return new { device = target, ok = proc.ExitCode == 0, state = stdout };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }
}