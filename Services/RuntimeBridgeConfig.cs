namespace QuasarBridge.Services;

/// <summary>Режим моста и прочие флаги, меняемые в рантайме (Telegram / API).</summary>
public sealed class RuntimeBridgeConfig
{
    private volatile string _mode = "hybrid";

    public string Mode
    {
        get => _mode;
        set => _mode = string.IsNullOrWhiteSpace(value) ? _mode : value.Trim().ToLowerInvariant();
    }
}