using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Options;
using QuasarBridge.Options;

namespace QuasarBridge.Services;

/// <summary>
/// Прозрачный WebSocket-прокси станция ⇄ upstream (MITM для wss://uniproxy.alice.yandex.net/uni.ws).
///
/// Каждое направление — независимый конвейер из методов:
///   ReceiveAsync  — принять кадр (собрать из фрагментов) и поставить ему номер;
///   Inspect…      — распознать кадр (AAPI / Ogg-audio / текст) и залогировать его в момент приёма;
///   Route…        — решить: forward / hold (гейт) / drop / silent (mute, локальное правило);
///   Send…         — отправить на вторую сторону.
/// Каждая входящая строка лога имеет тег [cN направление #номер], поэтому порядок строк
/// в логе совпадает с порядком кадров на проводе (раньше payload печатался только при отправке
/// и удержанные гейтом ответы всплывали с задержкой ~3 c — порядок «прыгал»).
/// </summary>
public class UniProxyService
{
    private const int RecvBufferSize = 64 * 1024;
    private const int TextPreviewChars = 1800;
    private const int HexPreviewBytes = 64;

    private readonly ProxyState _state;
    private readonly IOptionsMonitor<QuasarBridgeOptions> _options;
    private readonly UpstreamDnsResolver _dns;
    private readonly MessageRouter _router;
    private readonly LocalCommandHandler _local;
    private readonly TurnPipeline _turns;
    private readonly RuntimeBridgeConfig _runtime;
    private readonly ITelegramNotifier _notify;
    private readonly ILogger<UniProxyService> _logger;
    private int _connIdSeq;

    public UniProxyService(
        ProxyState state,
        IOptionsMonitor<QuasarBridgeOptions> options,
        UpstreamDnsResolver dns,
        MessageRouter router,
        LocalCommandHandler local,
        TurnPipeline turns,
        RuntimeBridgeConfig runtime,
        ITelegramNotifier notify,
        ILogger<UniProxyService> logger)
    {
        _state = state;
        _options = options;
        _dns = dns;
        _router = router;
        _local = local;
        _turns = turns;
        _runtime = runtime;
        _notify = notify;
        _logger = logger;
    }

    // ===== Соединение =====

    public async Task HandleAsync(HttpContext ctx)
    {
        var opts = _options.CurrentValue;
        var remote = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";

        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            _logger.LogWarning("[?] non-websocket request from {remote} path={path}", remote, ctx.Request.Path);
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsync("Expected WebSocket at /uni.ws");
            return;
        }

        var id = Interlocked.Increment(ref _connIdSeq);
        if (opts.AllowedClientIps.Length > 0 &&
            !opts.AllowedClientIps.Contains(remote) &&
            !opts.AllowedClientIps.Contains(ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? ""))
        {
            _logger.LogWarning("[c{id}] station REJECTED from {remote} (not in AllowedClientIps)", id, remote);
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsync("forbidden");
            return;
        }

        using var stationWs = await ctx.WebSockets.AcceptWebSocketAsync();
        _state.OnConnected();
        var mode = _runtime.Mode;
        _logger.LogInformation("[c{id}] " + Ansi.BrightGreen + "STATION CONNECTED" + Ansi.Reset + " remote={remote} authority={host} mode={mode} subProtocol={sub}",
            id, remote, ctx.Request.Host.Host, mode, stationWs.SubProtocol ?? "-");
        _notify.Enqueue($"🟢 <b>Станция подключилась</b> [c{id}]<br>{remote} · mode={mode}");

        using var upstreamWs = new ClientWebSocket();
        upstreamWs.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        foreach (var header in ctx.Request.Headers)
        {
            if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                try { upstreamWs.Options.SetRequestHeader(header.Key, header.Value.ToString()); } catch { }
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var session = new Session
        {
            Id = id,
            StationWs = stationWs,
            UpstreamWs = upstreamWs,
            Cts = cts,
            Gate = new CloudReplyGate(),
            Mute = new SessionMuteGate(),
            OpenedAt = Stopwatch.GetTimestamp()
        };

        var upstreamUrl = opts.UpstreamUrl;
        string? error = null;
        try
        {
            var connectSw = Stopwatch.StartNew();
            await ConnectUpstreamAsync(session, upstreamWs, upstreamUrl, opts, cts.Token);
            _logger.LogInformation("[c{id}] " + Ansi.BrightGreen + "UPSTREAM CONNECTED" + Ansi.Reset + " target={upstream} elapsed={ms}ms",
                id, upstreamUrl, connectSw.ElapsedMilliseconds);

            // Два конвейера: станция→upstream и upstream→станция.
            var toUpstream = StationToUpstreamPipelineAsync(session);
            var toStation = UpstreamToStationPipelineAsync(session);
            var done = await Task.WhenAny(toUpstream, toStation);
            try { cts.Cancel(); } catch { }
            await Task.WhenAll(Safe(toUpstream), Safe(toStation));
            if (done.IsFaulted && done.Exception is not null)
                error = done.Exception.GetBaseException().Message;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogWarning(ex, "[c{id}] proxy error", id);
            try
            {
                if (stationWs.State == WebSocketState.Open)
                    await stationWs.CloseAsync(WebSocketCloseStatus.InternalServerError, "proxy error", CancellationToken.None);
            }
            catch { }
        }
        finally
        {
            _state.OnDisconnected(error);
            var secs = Stopwatch.GetElapsedTime(session.OpenedAt).TotalSeconds;
            _logger.LogInformation(
                "[c{id}] " + Ansi.BrightRed + "STATION DISCONNECTED" + Ansi.Reset + " after {sec:F1}s{error} | S→U: recv={sRecv} ({sBytes}B) sent={sSent} drop={sDrop} audio={sAudio} | U→S: recv={uRecv} ({uBytes}B) sent={uSent} drop={uDrop} held={held} audio={uAudio} muted={muted} ({mutedBytes}B)",
                id, secs, error is null ? "" : $" error={error}",
                session.S2URecv, session.S2UBytes, session.S2USent, session.S2UDrop, session.S2UAudio,
                session.U2SRecv, session.U2SBytes, session.U2SSent, session.U2SDrop, session.U2SHeld,
                session.U2SAudio, session.U2SMuteDrops, session.U2SMuteDropBytes);
            var err = string.IsNullOrWhiteSpace(error) ? "" : $" · {error}";
            _notify.Enqueue($"🔴 <b>Станция отключилась</b> [c{id}] после {secs:F0}s{err}<br>held={session.U2SHeld}");
        }
    }

    private async Task ConnectUpstreamAsync(Session s, ClientWebSocket ws, string upstreamUrl, QuasarBridgeOptions opts, CancellationToken ct)
    {
        var uri = new Uri(upstreamUrl);
        if (!opts.ResolveUpstreamViaDoh || !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            await ws.ConnectAsync(uri, ct);
            return;
        }

        var dnsSw = Stopwatch.StartNew();
        var ips = await _dns.ResolveAsync(uri.Host, ct);
        var ip = ips[0];
        _logger.LogInformation("[c{id}] upstream DNS via DoH: {host} → {ip} ({ms}ms)", s.Id, uri.Host, ip, dnsSw.ElapsedMilliseconds);

        using var invoker = CreateSocketsHttpHandlerInvoker(ip);
        await ws.ConnectAsync(uri, invoker, ct);
    }

    private static HttpMessageInvoker CreateSocketsHttpHandlerInvoker(IPAddress ip)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        return new HttpMessageInvoker(handler);
    }

    // ===== Конвейер «станция → upstream» =====

    private async Task StationToUpstreamPipelineAsync(Session s)
    {
        try
        {
            while (!s.Cts.IsCancellationRequested && s.StationWs.State == WebSocketState.Open)
            {
                var frame = await ReceiveFrameAsync(s, s.StationWs, "S→U");
                if (frame is null) break;

                InspectStationFrame(s, frame);

                if (!await RouteStationFrameAsync(s, frame)) continue;

                await SendToUpstreamAsync(s, frame);
            }
        }
        catch (Exception ex)
        {
            ReportPumpFailure(s, "S→U", ex);
        }
    }

    /// <summary>Приём-кадр со стороны станции: что пришло и держим ли облачный ответ.</summary>
    private void InspectStationFrame(Session s, Frame f)
    {
        s.S2URecv++;
        s.S2UBytes += f.Data.Length;

        if (CloudReplyGate.IsOgg(f.Data))
        {
            s.S2UAudio++;
            var wasBuffering = s.Gate.IsBuffering;
            s.Gate.OnUserAudio();
            if (!wasBuffering)
            {
                s.TurnUserHints.Clear();
                _logger.LogInformation("[c{id}] S→U #{seq} " + Ansi.BrightCyan + "USER SPEECH" + Ansi.Reset + " (ogg audio) → hold cloud reply 3.2s",
                    s.Id, f.Seq);
            }
            else
            {
                _logger.LogDebug("[c{id}] S→U #{seq} " + Ansi.Green + "OGG" + Ansi.Reset + " {len}B (speech continues, hold extended)", s.Id, f.Seq, f.Data.Length);
            }
            return;
        }

        if (s.Gate.IsBuffering)
            CaptureTurnHint(s, f);

        LogInboundFrame(s, "S→U", f);
    }

    private static void CaptureTurnHint(Session s, Frame f)
    {
        var dto = FrameDto.Parse(s.Id, "S→U", f.Seq, f.Data, f.Type, f.Text);
        foreach (var sp in dto.Speech)
            if (!s.TurnUserHints.Contains(sp, StringComparer.OrdinalIgnoreCase))
                s.TurnUserHints.Add(sp);
    }

    /// <summary>Маршрутизация кадра станция→upstream. true — отправлять дальше.</summary>
    private async Task<bool> RouteStationFrameAsync(Session s, Frame f)
    {
        if (!string.Equals(_runtime.Mode, "hybrid", StringComparison.OrdinalIgnoreCase))
            return true;

        var decision = _router.Decide("station->upstream", f.Data, f.Type == WebSocketMessageType.Text);

        if (decision.Route == MessageRoute.Drop)
        {
            s.S2UDrop++;
            _state.OnMessage("station->upstream:drop", f.Data.Length);
            _logger.LogInformation("[c{id}] S→U #{seq} " + Ansi.Yellow + "DROP" + Ansi.Reset + " by rule={rule}", s.Id, f.Seq, decision.Rule);
            return false;
        }

        if (decision.Route == MessageRoute.Local)
        {
            var local = await _local.HandleAsync(decision, f.Data, s.Cts.Token);
            if (local.Action == LocalAction.ForwardSilenced && local.ReplacementPayload is not null)
            {
                f.Data = local.ReplacementPayload;
                s.Mute.Mute(TimeSpan.FromSeconds(12));
                s.S2USilenced++;
                _logger.LogInformation("[c{id}] S→U #{seq} " + Ansi.BrightGreen + "LOCAL" + Ansi.Reset + " rule={rule} action={action} → silenced, cloud TTS mute 12s ({len}B)",
                    s.Id, f.Seq, decision.Rule, decision.Action, f.Data.Length);
                return true;
            }
            if (local.Action == LocalAction.Drop)
            {
                s.Mute.Mute(TimeSpan.FromSeconds(12));
                s.S2UDrop++;
                _logger.LogInformation("[c{id}] S→U #{seq} LOCAL rule={rule} → DROP + cloud TTS mute 12s", s.Id, f.Seq, decision.Rule);
                return false;
            }
        }

        return true;
    }

    // ===== Конвейер «upstream → станция» =====

    private async Task UpstreamToStationPipelineAsync(Session s)
    {
        try
        {
            while (!s.Cts.IsCancellationRequested && s.UpstreamWs!.State == WebSocketState.Open)
            {
                // Просроченное удержание облачного ответа отдаём первыми.
                var expired = s.Gate.TakeIfExpired();
                if (expired is { Count: > 0 })
                    await FlushCloudFramesAsync(s, expired, "hold expired");

                var frame = await ReceiveFrameAsync(s, s.UpstreamWs!, "U→S");
                if (frame is null) break;

                InspectUpstreamFrame(s, frame);

                if (!await RouteUpstreamFrameAsync(s, frame)) continue;

                await SendToStationAsync(s, frame.Data, frame.Type, "upstream->station");
            }
        }
        catch (Exception ex)
        {
            ReportPumpFailure(s, "U→S", ex);
        }
    }

    /// <summary>Приём-кадр со стороны upstream: что Алиса прислала (текст/AAPI/аудио).</summary>
    private void InspectUpstreamFrame(Session s, Frame f)
    {
        s.U2SRecv++;
        s.U2SBytes += f.Data.Length;

        if (MediaFrame.IsCloudAudio(f.Data))
        {
            s.U2SAudio++;
            if (MediaFrame.ContainsOpusHead(f.Data))
                _logger.LogInformation("[c{id}] U→S #{seq} " + Ansi.Green + "CLOUD TTS AUDIO" + Ansi.Reset + " stream started (OpusHead, {len}B)", s.Id, f.Seq, f.Data.Length);
            else
                _logger.LogDebug("[c{id}] U→S #{seq} " + Ansi.Green + "OGG" + Ansi.Reset + " {len}B", s.Id, f.Seq, f.Data.Length);
            return;
        }

        LogInboundFrame(s, "U→S", f);
    }

    /// <summary>
    /// Маршрутизация кадра upstream→станция в исходном порядке: mute-окно → гейт облачного
    /// ответа → локальные правила. true — отправлять станции как есть (или заменённым).
    /// </summary>
    private async Task<bool> RouteUpstreamFrameAsync(Session s, Frame f)
    {
        // 1. Окно мьюта после локальной команды: гасим облачное аудио и крупные не-AAPI кадры.
        if (s.Mute.IsMuted)
        {
            if (MediaFrame.IsCloudAudio(f.Data) || (!MediaFrame.IsAapi(f.Data) && f.Data.Length > 128))
            {
                s.U2SMuteDrops++;
                s.U2SMuteDropBytes += f.Data.Length;
                _state.OnMessage("upstream->station:mute-audio", f.Data.Length);
                if (!s.MuteDropLogged)
                {
                    s.MuteDropLogged = true;
                    _logger.LogInformation("[c{id}] U→S #{seq} " + Ansi.Magenta + "MUTED" + Ansi.Reset + ": cloud audio/non-AAPI dropped (12s local-turn window)", s.Id, f.Seq);
                }
                else
                {
                    _logger.LogDebug("[c{id}] U→S #{seq} " + Ansi.Magenta + "MUTED" + Ansi.Reset + ": dropped {len}B", s.Id, f.Seq, f.Data.Length);
                }
                return false;
            }

            if (ContainsSpeakDirective(f.Data))
            {
                f.Data = PayloadSilencer.SilenceAliceReply(f.Data);
                _logger.LogInformation("[c{id}] U→S #{seq} " + Ansi.Magenta + "MUTED" + Ansi.Reset + ": speak directive blanked ({len}B)", s.Id, f.Seq, f.Data.Length);
            }
        }
        else if (s.MuteDropLogged)
        {
            s.MuteDropLogged = false;
            _logger.LogInformation("[c{id}] " + Ansi.Magenta + "mute window closed" + Ansi.Reset + ": dropped {n} frames ({b}B) of cloud audio",
                s.Id, s.U2SMuteDrops, s.U2SMuteDropBytes);
        }

        // 2. Гейт облачного ответа: держим кадры, пока неясно, локальный ли это ответ.
        if (s.Gate.IsBuffering)
        {
            var forceFlush = !CloudReplyGate.IsOgg(f.Data) && LooksLikeAliceSpeechFrame(f.Data);
            if (s.Gate.TryHold(f.Data, f.Type, forceFlush, out var flush))
            {
                s.U2SHeld++;
                _state.OnHeldFrame();
                _logger.LogDebug("[c{id}] U→S #{seq} HELD by cloud-reply gate (held={held})", s.Id, f.Seq, s.U2SHeld);
                if (flush is { Count: > 0 })
                    await FlushCloudFramesAsync(s, flush, forceFlush ? "alice speech frame" : "gate closed");
                return false;
            }
        }

        // 3. Локальные правила.
        if (!string.Equals(_runtime.Mode, "hybrid", StringComparison.OrdinalIgnoreCase))
            return true;

        var decision = _router.Decide("upstream->station", f.Data, f.Type == WebSocketMessageType.Text);

        if (decision.Route == MessageRoute.Drop)
        {
            s.U2SDrop++;
            _state.OnMessage("upstream->station:drop", f.Data.Length);
            _logger.LogInformation("[c{id}] U→S #{seq} " + Ansi.Yellow + "DROP" + Ansi.Reset + " by rule={rule} preview={preview}",
                s.Id, f.Seq, decision.Rule, Truncate(decision.Preview, 120));
            return false;
        }

        if (decision.Route == MessageRoute.Local)
        {
            var local = await _local.HandleAsync(decision, f.Data, s.Cts.Token);
            if (local.Action == LocalAction.ForwardSilenced && local.ReplacementPayload is not null)
            {
                f.Data = local.ReplacementPayload;
                s.Mute.Mute(TimeSpan.FromSeconds(12));
                s.U2SSilenced++;
                _logger.LogInformation("[c{id}] U→S #{seq} " + Ansi.BrightGreen + "LOCAL" + Ansi.Reset + " rule={rule} action={action} → silenced reply sent, cloud TTS mute 12s ({len}B)",
                    s.Id, f.Seq, decision.Rule, decision.Action, f.Data.Length);
                return true;
            }
            if (local.Action == LocalAction.Drop)
            {
                s.Mute.Mute(TimeSpan.FromSeconds(12));
                s.U2SDrop++;
                _logger.LogInformation("[c{id}] U→S #{seq} LOCAL rule={rule} → DROP + cloud TTS mute 12s", s.Id, f.Seq, decision.Rule);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Отдать удержанные гейтом облачные кадры: либо как есть, либо «заглушить» под локальную команду.
    /// </summary>
    private async Task FlushCloudFramesAsync(Session s, List<BufferedFrame> frames, string reason)
    {
        RouteDecision? localHit = null;
        byte[]? matchPayload = null;
        var hybrid = string.Equals(_runtime.Mode, "hybrid", StringComparison.OrdinalIgnoreCase);

        if (hybrid)
        {
            foreach (var frame in frames)
            {
                if (CloudReplyGate.IsOgg(frame.Data)) continue;
                var decision = _router.Decide("upstream->station", frame.Data, frame.Type == WebSocketMessageType.Text);
                if (decision.Route == MessageRoute.Local)
                {
                    localHit = decision;
                    matchPayload = frame.Data;
                    break;
                }
            }
        }

        var bytes = 0;
        foreach (var f in frames) bytes += f.Data.Length;

        if (localHit is null && hybrid)
        {
            var snap = _turns.BuildSnapshot(s.Id, s.TurnUserHints, frames);
            var turn = await _turns.EvaluateAsync(snap, s.Cts.Token);
            if (turn.Disposition == TurnDisposition.ExecuteLocal && turn.LocalDecision is not null)
            {
                localHit = turn.LocalDecision;
                matchPayload = frames.FirstOrDefault(f => !CloudReplyGate.IsOgg(f.Data)).Data ?? frames[0].Data;
            }
            else if (turn.Disposition == TurnDisposition.SilenceCloud)
            {
                localHit = new RouteDecision
                {
                    Route = MessageRoute.Local,
                    Rule = turn.LocalDecision?.Rule ?? "llm_silence",
                    Action = "none",
                    Preview = turn.LocalDecision?.Preview
                };
                matchPayload = frames.First(f => !CloudReplyGate.IsOgg(f.Data)).Data;
            }
        }

        s.TurnUserHints.Clear();

        if (localHit is null)
        {
            _logger.LogInformation("[c{id}] " + Ansi.BrightCyan + "FLUSH" + Ansi.Reset + " cloud reply ({reason}): passthrough frames={count} bytes={bytes}",
                s.Id, reason, frames.Count, bytes);
            foreach (var frame in frames)
                await SendToStationAsync(s, frame.Data, frame.Type, "upstream->station");
            return;
        }

        _logger.LogInformation("[c{id}] " + Ansi.BrightGreen + "FLUSH" + Ansi.Reset + " cloud reply ({reason}): LOCAL rule={rule} frames={count} bytes={bytes} → silenced, cloud TTS dropped",
            s.Id, reason, localHit.Rule, frames.Count, bytes);

        // Побочный эффект (PotPlayer и т.п.) — один раз на матченном payload.
        await _local.HandleAsync(localHit, matchPayload!, s.Cts.Token);
        s.Mute.Mute(TimeSpan.FromSeconds(8));

        var droppedAudio = 0;
        var droppedAudioBytes = 0;
        foreach (var frame in frames)
        {
            if (MediaFrame.IsCloudAudio(frame.Data))
            {
                s.U2SDrop++;
                droppedAudio++;
                droppedAudioBytes += frame.Data.Length;
                _state.OnMessage("upstream->station:drop-ogg", frame.Data.Length);
                continue; // молча: облачное TTS этого хода не играем
            }

            var silenced = PayloadSilencer.BlankReadableSpeech(frame.Data);
            await SendToStationAsync(s, silenced, frame.Type, "upstream->station:silenced");
        }

        if (droppedAudio > 0)
        {
            _logger.LogInformation("[c{id}] " + Ansi.Magenta + "FLUSH" + Ansi.Reset + ": dropped {n} cloud TTS audio frames ({b}B)", s.Id, droppedAudio, droppedAudioBytes);
        }
    }

    // ===== Общий приём/отправка кадров =====

    /// <summary>
    /// Принять один целый кадр (склеить фрагменты). null = сторона закрыла соединение
    /// (закрыли и вторую сторону, отменили токены).
    /// </summary>
    private async Task<Frame?> ReceiveFrameAsync(Session s, WebSocket src, string dir)
    {
        var buf = s.Buffer;
        using var ms = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await src.ReceiveAsync(buf.AsMemory(), s.Cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                var dst = ReferenceEquals(src, s.StationWs) ? s.UpstreamWs : s.StationWs;
                try
                {
                    if (dst is { State: WebSocketState.Open or WebSocketState.CloseReceived })
                        await dst.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                catch { }
                try { s.Cts.Cancel(); } catch { }
                _logger.LogInformation("[c{id}] {dir} " + Ansi.Yellow + "CLOSED" + Ansi.Reset + " status={status} desc={desc}",
                    s.Id, dir, src.CloseStatus?.ToString() ?? "-", src.CloseStatusDescription ?? "-");
                return null;
            }
            if (result.Count > 0) ms.Write(buf, 0, result.Count);
        }
        while (!result.EndOfMessage);

        var seq = dir == "S→U" ? Interlocked.Increment(ref s.S2USeq) : Interlocked.Increment(ref s.U2SSeq);
        return new Frame(ms.ToArray(), result.MessageType, seq);
    }

    /// <summary>
    /// Единственная точка логирования payload — в момент приёма, до любых решений.
    /// INFO: цветная DTO-строка (тип, размер, UUID, директивы, русские фразы, превью).
    /// DEBUG: полный сырой payload (текст до 1800 символов или hex-превью).
    /// </summary>
    private void LogInboundFrame(Session s, string dir, Frame f)
    {
        var dto = FrameDto.Parse(s.Id, dir, f.Seq, f.Data, f.Type, f.Text);
        _logger.LogInformation("{frame}", dto.Format());

        var raw = f.Text is not null
            ? Truncate(CollapseNewlines(f.Text), TextPreviewChars)
            : ToHexPreview(f.Data, HexPreviewBytes);
        _logger.LogDebug("[c{id}] {dir} #{seq} RAW {kind} {len}B: {payload}",
            s.Id, dir, f.Seq, dto.Kind, f.Data.Length, raw);
    }

    private async Task SendToUpstreamAsync(Session s, Frame f)
    {
        if (s.UpstreamWs!.State != WebSocketState.Open)
        {
            _logger.LogDebug("[c{id}] S→U #{seq} skipped, upstream not open", s.Id, f.Seq);
            return;
        }
        await s.UpstreamWs.SendAsync(f.Data, f.Type, true, s.Cts.Token);
        s.S2USent++;
        _state.OnMessage("station->upstream", f.Data.Length);
        _logger.LogDebug("[c{id}] S→U #{seq} OUT {len}B", s.Id, f.Seq, f.Data.Length);
    }

    private async Task SendToStationAsync(Session s, byte[] data, WebSocketMessageType type, string counter)
    {
        if (s.StationWs.State != WebSocketState.Open)
        {
            _logger.LogDebug("[c{id}] U→S skipped ({len}B), station not open", s.Id, data.Length);
            return;
        }
        await s.StationWs.SendAsync(data, type, true, s.Cts.Token);
        s.U2SSent++;
        _state.OnMessage(counter, data.Length);
        _logger.LogDebug("[c{id}] U→S OUT {len}B ({counter})", s.Id, data.Length, counter);
    }

    // ===== Эвристики «это речь Алисы?» =====

    private static bool LooksLikeAliceSpeechFrame(byte[] data)
    {
        if (CloudReplyGate.IsOgg(data) || data.Length < 64) return false;
        try
        {
            var s = Encoding.UTF8.GetString(data);
            if (ContainsSpeakDirective(data)) return true;
            if (s.Contains("simple_text", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Contains("сериал", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Contains("экран", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.Contains("интернет", StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var ch in s)
                if (ch is >= '\u0400' and <= '\u04FF') return true;
        }
        catch { }
        return false;
    }

    private static bool ContainsSpeakDirective(byte[] data)
    {
        var needle = "tts_play_placeholder"u8;
        if (data.Length < needle.Length) return false;
        return data.AsSpan().IndexOf(needle) >= 0;
    }

    // ===== Утилиты =====

    private void ReportPumpFailure(Session s, string dir, Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException:
                break;
            case WebSocketException wex:
                _logger.LogInformation("[c{id}] {dir} " + Ansi.Yellow + "websocket ended" + Ansi.Reset + ": {msg}", s.Id, dir, wex.Message);
                try { s.Cts.Cancel(); } catch { }
                break;
            default:
                _logger.LogWarning(ex, "[c{id}] {dir} pump error", s.Id, dir);
                try { s.Cts.Cancel(); } catch { }
                break;
        }
    }

    private static string CollapseNewlines(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n");

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + $"...(+{s.Length - max} chars)");

    private static string ToHexPreview(byte[] data, int maxBytes)
    {
        var n = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(n * 2);
        for (int i = 0; i < n; i++) sb.Append(data[i].ToString("x2"));
        if (data.Length > n) sb.Append("...");
        return sb.ToString();
    }

    private static async Task Safe(Task t) { try { await t; } catch { } }

    // ===== Типы сессии =====

    private sealed class Session
    {
        public required long Id { get; init; }
        public required WebSocket StationWs { get; init; }
        public WebSocket? UpstreamWs { get; set; }
        public required CancellationTokenSource Cts { get; init; }
        public required CloudReplyGate Gate { get; init; }
        public required SessionMuteGate Mute { get; init; }
        public long OpenedAt;

        public readonly byte[] Buffer = new byte[RecvBufferSize];

        public long S2USeq, U2SSeq;
        public long S2URecv, S2UBytes, S2USent, S2UDrop, S2UAudio, S2USilenced;
        public long U2SRecv, U2SBytes, U2SSent, U2SDrop, U2SHeld, U2SAudio, U2SSilenced;
        public long U2SMuteDrops, U2SMuteDropBytes;
        public bool MuteDropLogged;
        public readonly List<string> TurnUserHints = new();
    }

    private sealed class Frame(byte[] data, WebSocketMessageType type, long seq)
    {
        public byte[] Data { get; set; } = data;
        public WebSocketMessageType Type { get; } = type;
        public long Seq { get; } = seq;

        private string? _text;
        private bool _textChecked;
        public string? Text
        {
            get
            {
                if (!_textChecked)
                {
                    _text = TryDecodeText(Data);
                    _textChecked = true;
                }
                return _text;
            }
        }

        private static string? TryDecodeText(byte[] data)
        {
            if (MediaFrame.IsCloudAudio(data)) return null;
            try
            {
                var s = Encoding.UTF8.GetString(data);
                int printable = 0, total = 0;
                foreach (var ch in s)
                {
                    total++;
                    if (!char.IsControl(ch) || ch is '\n' or '\r' or '\t') printable++;
                }
                if (total == 0) return s;
                return (printable * 100 / total) >= 85 ? s : null;
            }
            catch { return null; }
        }
    }
}
