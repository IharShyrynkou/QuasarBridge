namespace QuasarBridge.Options;

public class TelegramOptions
{
    public const string SectionName = "Telegram";

    /// <summary>Токен от @BotFather. Пусто — бот не запускается.</summary>
    public string BotToken { get; set; } = "";

    /// <summary>Telegram user id, которым разрешено общаться с ботом. Пусто — разрешено всем.</summary>
    public long[] AllowedUserIds { get; set; } = Array.Empty<long>();

    public bool NotifyOnEvents { get; set; } = true;
}
