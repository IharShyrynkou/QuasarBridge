using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace QuasarBridge.Services;

public sealed record StatusCardData(
    bool Online, int Active, long Total, string Mode, string Uptime,
    long MsgS2U, long BytesS2U, long MsgU2S, long BytesU2S,
    string Rules, DateTime Now, string? LastError,
    string? StreamMode = null, string? TlsInfo = null, string? LlmInfo = null, long HeldTotal = 0);

/// <summary>
/// PNG-карточка состояния для Telegram (GDI+, Windows).
/// Тёмная «приборная» панель: статус станции, трафик, аптайм, правила.
/// </summary>
public static class StatusCardRenderer
{
    private const int W = 720, H = 440;

    public static byte[] Render(StatusCardData d)
    {
        using var bmp = new Bitmap(W, H);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using var bg = new LinearGradientBrush(new Rectangle(0, 0, W, H),
            Color.FromArgb(23, 34, 63), Color.FromArgb(8, 12, 22), 45f);
        g.FillRectangle(bg, 0, 0, W, H);
        using (var accent = new SolidBrush(Color.FromArgb(0, 168, 255)))
            g.FillRectangle(accent, 0, 0, W, 5);

        using var fTitle = new Font("Segoe UI", 21f, FontStyle.Bold);
        using var fLabel = new Font("Segoe UI", 12f);
        using var fValue = new Font("Segoe UI", 12f, FontStyle.Bold);
        using var fSmall = new Font("Segoe UI", 9.5f);
        using var bText = new SolidBrush(Color.FromArgb(233, 241, 252));
        using var bDim = new SolidBrush(Color.FromArgb(138, 156, 183));
        using var bFormat = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Near };

        var cOk = Color.FromArgb(64, 220, 132);
        var cBad = Color.FromArgb(255, 96, 96);
        var sc = d.Online ? cOk : cBad;
        using var bStatus = new SolidBrush(sc);

        g.DrawString("QuasarBridge", fTitle, Brushes.White, 34, 26);
        g.FillEllipse(bStatus, 36, 84, 14, 14);
        g.DrawString(d.Online ? "Станция на связи" : "Нет активной сессии", fValue, bStatus, 58, 80);
        g.DrawString($"сессии: {d.Active} активна · {d.Total} всего", fLabel, bDim, 420, 82);

        var y = 132;
        void Row(string label, string value, Color? vc = null)
        {
            using var vb = new SolidBrush(vc ?? Color.FromArgb(233, 241, 252));
            g.DrawLine(Pens.DimGray, 34, y + 26, W - 34, y + 26);
            g.DrawString(label, fLabel, bDim, 34, y + 6);
            g.DrawString(value, fValue, vb, W - 34, y + 6, bFormat);
            y += 44;
        }

        Row("Режим / аптайм", $"{d.Mode} · {d.Uptime}");
        Row("Станция → облако", $"{d.MsgS2U} сообщ. · {Size(d.BytesS2U)}");
        Row("Облако → станция", $"{d.MsgU2S} сообщ. · {Size(d.BytesU2S)}");
        Row("Правила", d.Rules);
        if (!string.IsNullOrWhiteSpace(d.StreamMode))
            Row("Поток / TLS", $"{d.StreamMode} · {d.TlsInfo ?? "-"}");
        if (!string.IsNullOrWhiteSpace(d.LlmInfo))
            Row("LLM", d.LlmInfo);
        if (d.HeldTotal > 0)
            Row("Held кадры", d.HeldTotal.ToString());
        if (!string.IsNullOrWhiteSpace(d.LastError))
            Row("Последняя ошибка", Trim(d.LastError!, 46), cBad);

        g.DrawString($"снимок {d.Now:HH:mm:ss} · QuasarBridge MITM proxy", fSmall, bDim, 34, H - 34);

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static string Trim(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string Size(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1048576 => $"{b / 1024.0:0.#} KiB",
        _ => $"{b / 1048576.0:0.##} MiB"
    };
}
