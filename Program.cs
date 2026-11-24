using System.Diagnostics;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using QuasarBridge.Data;
using QuasarBridge.Options;
using QuasarBridge.Services;

// Утилита предпросмотра PNG-карточки: dotnet run --no-build -- card-preview [out.png].
// Порт не занимаем, хост не поднимаем — просто рендер и выход.
if (args.Length > 0 && args[0] == "card-preview")
{
    var png = StatusCardRenderer.Render(new StatusCardData(
        true, 1, 7, "hybrid", "00.01:23:45", 1234, 5_242_880, 987, 15_728_640,
        "rev F1E9DC9D · вкл. 1", DateTime.Now, "SSL handshake failed"));
    var outPath = Path.GetFullPath(args.Length > 1 ? args[1] : "card-preview.png");
    File.WriteAllBytes(outPath, png);
    Console.WriteLine($"card-preview -> {outPath} ({png.Length} bytes)");
    return;
}

var builder = WebApplication.CreateBuilder(args);
// Секреты (Telegram-токен и т.п.) — рядом с appsettings.json, в .gitignore.
builder.Configuration.AddJsonFile("appsettings.Secrets.json", optional: true, reloadOnChange: false);

builder.Services.Configure<QuasarBridgeOptions>(builder.Configuration.GetSection(QuasarBridgeOptions.SectionName));
builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection(TelegramOptions.SectionName));
builder.Services.AddSingleton<ProxyState>();
builder.Services.AddSingleton<RuntimeBridgeConfig>();
builder.Services.AddSingleton<UpstreamDnsResolver>();
builder.Services.AddSingleton<MessageRouter>();
builder.Services.AddSingleton<LocalCommandHandler>();
builder.Services.AddSingleton<TurnPipeline>();
builder.Services.AddSingleton<UniProxyService>();
builder.Services.AddSingleton<SystemHealthProbe>();
builder.Services.AddSingleton<TelegramNotifier>();
builder.Services.AddSingleton<ITelegramNotifier>(sp => sp.GetRequiredService<TelegramNotifier>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelegramNotifier>());
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient("doh", c =>
{
    c.Timeout = TimeSpan.FromSeconds(5);
    c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "QuasarBridge/1.0");
});
// Telegram Bot API: long-polling getUpdates timeout=25s, поэтому запас ~70s.
builder.Services.AddHttpClient("telegram", c => c.Timeout = TimeSpan.FromSeconds(70));
builder.Services.AddHostedService<TelegramBotService>();
builder.Services.AddSingleton<IStreamSwitcher, StreamSwitcher>();
builder.Services.Configure<LLMOptions>(builder.Configuration.GetSection(LLMOptions.SectionName));
builder.Services.AddSingleton<LLMService>();
builder.Services.AddHttpClient("llm-chat", c => c.Timeout = TimeSpan.FromSeconds(65));
builder.Services.AddHttpClient("llm-router", c => c.Timeout = TimeSpan.FromSeconds(8));

var dbPathConfig = builder.Configuration["QuasarBridge:DatabasePath"] ?? "data/quasar-bridge.db";
var dbPath = Path.IsPathRooted(dbPathConfig)
    ? dbPathConfig
    : Path.Combine(builder.Environment.ContentRootPath, dbPathConfig);
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
builder.Services.AddDbContext<QuasarBridgeDbContext>(o =>
    o.UseSqlite($"Data Source={dbPath};Cache=Shared"));


builder.Logging.ClearProviders();
// Консоль с цветной разметкой (см. QuasarConsoleFormatter): ANSI из сообщений проходит как есть.
builder.Logging.AddConsole();
builder.Services.AddSingleton<ConsoleFormatter, QuasarConsoleFormatter>();
builder.Services.Configure<ConsoleLoggerOptions>(o => o.FormatterName = QuasarConsoleFormatter.FormatterName);
var earlyLogPath = builder.Configuration["QuasarBridge:LogFilePath"]
                   ?? Environment.GetEnvironmentVariable("QUASAR_LOG_FILE")
                   ?? "logs/quasar-bridge.log";
if (!Path.IsPathRooted(earlyLogPath))
    earlyLogPath = Path.Combine(builder.Environment.ContentRootPath, earlyLogPath);
var configSection = builder.Configuration.GetSection(QuasarBridgeOptions.SectionName);
var logMaxBytes = configSection.GetValue("LogMaxBytes", 5_000_000L);
builder.Logging.AddProvider(new SimpleFileLoggerProvider(earlyLogPath, LogLevel.Information, logMaxBytes));

builder.WebHost.UseUrls("");
var tlsEnabled = configSection.GetValue("EnableTls", true);
var tlsCertPath = configSection.GetValue<string>("TlsCertPath") ?? "";
var tlsKeyPath = configSection.GetValue<string>("TlsKeyPath");
var tlsCertPassword = configSection.GetValue<string>("TlsCertPassword");
var tlsStoreThumbprint = configSection.GetValue<string>("TlsStoreThumbprint");
var tlsPort = configSection.GetValue("TlsPort", 443);
var httpPort = configSection.GetValue("HttpPort", 8443);
var tlsBind = configSection.GetValue<string>("TlsBindAddress");

X509Certificate2? tlsLeaf = null;
X509Certificate2Collection? tlsIntermediates = null;

if (tlsEnabled && !string.IsNullOrWhiteSpace(tlsCertPath))
{
    var contentRoot = builder.Environment.ContentRootPath;
    var fullCertPath = Path.IsPathRooted(tlsCertPath) ? tlsCertPath : Path.Combine(contentRoot, tlsCertPath);
    var fullKeyPath = string.IsNullOrWhiteSpace(tlsKeyPath)
        ? null
        : (Path.IsPathRooted(tlsKeyPath) ? tlsKeyPath : Path.Combine(contentRoot, tlsKeyPath));

    using var bootLog = LoggerFactory.Create(l =>
    {
        l.AddConsole();
        l.Services.AddSingleton<ConsoleFormatter, QuasarConsoleFormatter>();
        l.Services.Configure<ConsoleLoggerOptions>(o => o.FormatterName = QuasarConsoleFormatter.FormatterName);
    });
    var logger = bootLog.CreateLogger("QuasarBridge");
    logger.LogInformation("Loading TLS from cert={cert} key={key}", fullCertPath, fullKeyPath ?? "(pfx)");

    (tlsLeaf, tlsIntermediates) = TlsCertificateLoader.Load(fullCertPath, fullKeyPath, tlsCertPassword, tlsStoreThumbprint);
    logger.LogInformation(
        "TLS ready Subject={subject} NotAfter={notAfter:u} HasKey={hasKey} Intermediates={count}",
        tlsLeaf.Subject, tlsLeaf.NotAfter.ToUniversalTime(), tlsLeaf.HasPrivateKey, tlsIntermediates.Count);
}

builder.WebHost.ConfigureKestrel((_, options) =>
{
    if (tlsEnabled && tlsLeaf is not null)
    {
        var httpsOpts = new HttpsConnectionAdapterOptions
        {
            ServerCertificate = tlsLeaf,
            ServerCertificateChain = tlsIntermediates,
            SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CheckCertificateRevocation = false
        };

        Action<ListenOptions> configureHttps = listenOptions =>
        {
            listenOptions.UseHttps(httpsOpts);
            listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
        };

        IPAddress? bindIp = null;
        var hasBind = !string.IsNullOrWhiteSpace(tlsBind) && IPAddress.TryParse(tlsBind, out bindIp);

        if (hasBind)
            options.Listen(bindIp!, tlsPort, configureHttps);
        else
            options.ListenAnyIP(tlsPort, configureHttps);

        var altTlsPort = httpPort;
        if (altTlsPort != tlsPort)
        {
            if (hasBind)
                options.Listen(bindIp!, altTlsPort, configureHttps);
            else
                options.ListenAnyIP(altTlsPort, configureHttps);
        }

        options.Listen(IPAddress.Loopback, httpPort, listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1;
        });
    }
    else
    {
        options.ListenAnyIP(httpPort, listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1;
        });
    }
});

var app = builder.Build();
var opts = app.Services.GetRequiredService<IOptions<QuasarBridgeOptions>>().Value;

opts.ListenUrl = Environment.GetEnvironmentVariable("QUASAR_LISTEN") ?? opts.ListenUrl;
opts.UpstreamUrl = Environment.GetEnvironmentVariable("QUASAR_UPSTREAM") ?? opts.UpstreamUrl;
opts.Mode = Environment.GetEnvironmentVariable("QUASAR_MODE") ?? opts.Mode;
opts.DatabasePath = dbPath;
if (bool.TryParse(Environment.GetEnvironmentVariable("QUASAR_SWAGGER"), out var sw)) opts.SwaggerEnabled = sw;
if (bool.TryParse(Environment.GetEnvironmentVariable("QUASAR_OPEN_SWAGGER"), out var osw)) opts.OpenSwaggerOnStart = osw;

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<QuasarBridgeDbContext>();
    await DbInitializer.InitializeAsync(db, app.Logger);
}

var runtime = app.Services.GetRequiredService<RuntimeBridgeConfig>();
runtime.Mode = opts.Mode;

var router = app.Services.GetRequiredService<MessageRouter>();
await router.ReloadAsync();

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

if (opts.SwaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();

app.Lifetime.ApplicationStarted.Register(() =>
{
    app.Logger.LogInformation(
        "QuasarBridge mode={mode} http=:{http} https={https}:{tls} path=/uni.ws upstream={upstream} db={db} routing={rev}/{rules}",
        opts.Mode, httpPort, tlsBind ?? "0.0.0.0", tlsPort, opts.UpstreamUrl, dbPath, router.Revision, router.RuleCount);

    if (opts.SwaggerEnabled)
    {
        var swaggerUrl = $"http://127.0.0.1:{httpPort}/swagger";
        app.Logger.LogInformation("Swagger UI: {url}", swaggerUrl);
        if (opts.OpenSwaggerOnStart)
        {
            try { Process.Start(new ProcessStartInfo { FileName = swaggerUrl, UseShellExecute = true }); }
            catch (Exception ex) { app.Logger.LogWarning(ex, "Failed to open Swagger"); }
        }
    }
});

app.Run();
