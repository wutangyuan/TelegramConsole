# TelegramConsole

[中文](README.md) | [English](README.en.md)

A Telegram desktop and NAS console assistant built with WTelegramClient, WPF, Quartz.NET, log4net, and Microsoft Agent Framework (MAF).

![TelegramConsole NAS / Docker product overview](docs/screenshots/00-docker-nas-overview.png)

> NAS / Docker edition: multi-account Telegram workspaces, real-time message monitoring, and automation tasks in one long-running web console.

See the [UI Gallery](docs/SCREENSHOTS.md) for a description of every tab. Published images contain no real accounts, chats, keys, or network details.

## Solution layout

- `TelegramConsole.Core`: business models and service contracts.
- `TelegramConsole.Infrastructure`: Telegram, Quartz, SQLite, logging, encrypted storage, proxy, and mail implementations.
- `TelegramConsole.Runtime`: reusable long-running multi-account runtime shared by desktop and web.
- `TelegramConsole.AI`: standalone AI library that centralizes Microsoft Agent Framework (MAF), OpenAI-compatible providers, and local Codex CLI sign-in integration.
- `TelegramConsole.Web`: NAS/Docker-oriented web management site and API.
- `TelegramConsoleApp`: WPF desktop client.

## Highlights

- One-click Telegram login with verification code and two-step password support.
- A single management center for accounts, device resources, exceptions, and runtime logs; account workspaces focus on chat, monitoring, and account automation.
- Private chats, groups, and an independent terminal-style chat console.
- Console, visual, and split chat views. The visual view uses the same history and live message stream as the console.
- Rich visual messages: replies, edits, recalls, media, reactions, forwarded source, signatures, links, and downloadable media.
- Group monitoring, per-account mention records, Telegram/private-message notifications, and configurable daily/weekly sign-in tasks.
- Interval conversation analysis: waits until a configurable message minimum is reached, generates a digest, and sends it to a target chat.
- Reliable encrypted outbox with duplicate-send prevention and manual confirmation for unknown results.
- Message search, reply/quote/forward/edit/delete actions, server scheduled messages, cloud drafts, and chat folders.
- Forwarded-sender filtering: configure per-account allow/exclude lists and automatically delete matching forwarded messages before they are displayed; available in both Web and WPF.
- Message index retention: the local search index is pruned by age and per-account row count; history loads and remote search backfills no longer rewrite unchanged FTS rows.
- Configurable keyword, regular-expression, mention, chat, sender, and automation rules.
- log4net runtime logs and a SQLite exception center. Only real exceptions are stored.
- SOCKS5 proxy support (default `127.0.0.1:7890`) with TCP keep-alive for proxy connections.
- Chinese and English UI. If no language preference is set, the system language is used.
- Session, task, exception, and media data are isolated per Telegram account. Local settings are protected with Windows DPAPI.
- AI is configured globally and enabled per account. OpenAI, DeepSeek, Ollama, and other OpenAI-compatible services are executed through the Microsoft Agent Framework (MAF) agent pipeline for summaries, reply drafts, interval analysis, and configurable group-member auto replies.
- The NAS web console provides the same resource metrics and supports stable incremental refresh of the latest 300 messages, quote replies, edits, recalls, and reactions.

## Forwarded-sender filtering

`Tools → Forwarded filter` keeps only forwarded messages from configured sources, or deletes forwarded messages from configured sources. Rules are saved per account and can be scoped to one conversation or applied to all conversations.

- The allow list and exclude list have independent switches. When both are enabled, only forwards that are in the allow list and not in the exclude list are kept.
- Entries can be picked from known users or typed manually as a display name or numeric Telegram ID. Matching prefers Telegram User ID and falls back to display name when no source ID is available, including numeric names such as `2020`.
- Filtering runs before a new message is displayed, cached, or indexed. A successful deletion suppresses the message; a failed deletion keeps the message and writes a warning to the log.
- Web: `Tools → Forwarded filter`. WPF: `Productivity → Forwarded filter`.
- Deleting other people's messages in a group requires admin rights for the current account. Private chats with bots usually allow deletion directly.

## Message index retention

The local message search index lives in `messages.db` in the data directory (`message_index` plus the `message_index_fts` full-text index). It is a **rebuildable derived index**, not the primary chat history, and contains no media, login settings, or runtime logs. To keep it from growing without bound:

- Web entry: `Settings → Message index retention`. The page shows the current row count, first/last message time, and database file size, plus a "Clean up now" button.
- Configurable: automatic cleanup (on by default), retention days (default 90, range 1–3650), max rows per account (default 50,000; 0 disables the cap), cleanup interval (default 24 hours), and rows deleted per batch (default 2,000).
- A background job runs small batched cleanups: rows older than the retention window (by message time) are removed first, then the oldest rows above the per-account cap. FTS rows are removed by triggers, so no separate cleanup is needed.
- Writes are split: live new messages and real edits update the index, while repeated history loads and remote-search backfills use `INSERT OR IGNORE` and no longer rewrite unchanged FTS rows. Previously, reopening a chat could rewrite 500 FTS rows each time — a major amplifier of growth.
- FTS5 uses `detail=none` to reduce index size; keyword `MATCH` searches remain supported.
- Cleanup only removes the local search index. **It does not delete messages on Telegram.** Messages outside the retention window can still be found through Telegram's server-side search; they are simply no longer kept in the local index.
- For an already oversized database, stop the service, back up the volume, run a one-time batched cleanup, then `VACUUM`. A `DELETE` alone does not shrink the file.

Related endpoints: `GET/PUT /api/settings/message-index`, `POST /api/settings/message-index/cleanup`.

## Key screens

The following are sanitized demo images. They contain no real account, chat, message, key, or network data. See the [UI Gallery](docs/SCREENSHOTS.md) for all 20 tabs and their descriptions.

### Chat terminal: terminal, visual, and split views

![Chat terminal](docs/screenshots/01-chat-terminal.svg)

### Scheduled tasks: daily, weekly, manual execution, and completion notification

![Scheduled tasks](docs/screenshots/03-schedules.svg)

### AI assistant: global provider setup, per-account enablement, and automation rules

![AI assistant](docs/screenshots/08-ai-assistant.svg)

### Multi-account management: isolated account workspaces and unified runtime status

![Account management](docs/screenshots/17-management-accounts.svg)

### Device resources: centralized memory, disk I/O, and Telegram traffic

![Device resources](docs/screenshots/18-management-resources.svg)

## Build

For the Chinese efficiency-tools guide, see [docs/EFFICIENCY_TOOLS.md](docs/EFFICIENCY_TOOLS.md).

```powershell
dotnet build .\TelegramConsole.sln
```

## NAS / Docker

The NAS edition uses an independent data directory and can run as a long-lived background service:

```powershell
Copy-Item .env.example .env
docker compose up -d --build
```

The default URL is `http://localhost:5080`. See the Chinese [NAS Docker deployment guide](docs/NAS_DOCKER.md) for proxy and backup configuration.

Build artifacts are placed under `output`, which is excluded from version control.

## License

This project is licensed under the [GNU General Public License v3.0](LICENSE). Derivative distributions must comply with GPL-3.0 open-source and distribution requirements.
