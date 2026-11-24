# QuasarBridge (C#)

MITM / transparent proxy для `wss://uniproxy.alice.yandex.net/uni.ws` на этом ПК.

## Настройка с нуля

Нужны уже рабочие **root + SSH** на станции. Дальше — DNS, сертификат, firewall, запуск и чеклист:

→ **[`docs/setup-from-scratch.md`](docs/setup-from-scratch.md)**

## Схема

1. AdGuard / OpenWrt DNS rewrite: `uniproxy*.alice.yandex.net → 192.168.0.176`
2. QuasarBridge слушает `https://192.168.0.176:443` с SAN на этот хост
3. Станция думает, что ходит в Яндекс; bridge проксирует в настоящий upstream (DoH)
4. В `hybrid` правила из SQLite могут локально перехватить ответ (пример: сериал → PotPlayer, TTS режется)
5. После полного ответа облака **TurnPipeline** может спросить локальную LLM (Ollama) и выполнить JSON-команду

## Запуск

```powershell
cd C:\Cursor AI\Projects\QuasarBridge
copy appsettings.Secrets.example.json appsettings.Secrets.json   # токен Telegram
.\scripts\start.ps1
```

```powershell
Invoke-RestMethod http://127.0.0.1:8443/healthz
curl.exe -sk --resolve uniproxy.alice.yandex.net:443:192.168.0.176 https://uniproxy.alice.yandex.net/healthz
```

Превью PNG-карточки без поднятия порта:

```powershell
dotnet run -- card-preview status.png
```

## API

`/healthz`, `/api/status`, `/api/rules`, `/api/events`, `/swagger`

`GET /healthz` — TLS, LLM (Ollama), ADB, Telegram, held-кадры, режим `observe|hybrid`.

## Telegram-бот

Токен в `appsettings.Secrets.json` (см. пример). Команды:

| Команда | Действие |
|---------|----------|
| `/status`, `/card` | состояние и PNG |
| `/rules` | вкл/выкл правил |
| `/switch` | Bridge ↔ Яндекс (ADB) |
| `/mode hybrid` | routing hybrid / observe |
| `/reload` | перечитать SQLite rules |
| `/podskazhi …` | LLM (Ollama) |
| `/log [N]` | хвост лога |

Push при connect/disconnect и перехватах (`Telegram:NotifyOnEvents`).

## LLM

`appsettings.json` → секция `LLM` (Ollama `http://127.0.0.1:11434/v1`). Промпты: `prompts/podskazhi.txt`, `slysh.txt`, `router.txt` (голосовой маршрутизатор).

## Конфиг (важное)

| Ключ | Назначение |
|------|------------|
| `QuasarBridge:AllowedClientIps` | только IP станции (по умолчанию `192.168.0.195`) |
| `QuasarBridge:AdbDeviceAddress` | ADB для `/switch` |
| `QuasarBridge:LogMaxBytes` | ротация `logs/quasar-bridge.log` |
| `LLM:VoiceRouterEnabled` | LLM после облачного ответа |

## Сертификаты

Каталог `certs/` (fullchain + key / pfx). Thumbprint в `appsettings.json`.

## DNS

Кратко: `scripts/adguard-dns-rewrite.md`. Полный порядок — в `docs/setup-from-scratch.md`.

## Ориентиры

- [qprots/station-max](https://github.com/qprots/station-max)
- [yniyniyni/librestation](https://github.com/yniyniyni/librestation)