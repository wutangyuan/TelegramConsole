# TelegramConsole

[中文](README.md) | [English](README.en.md)

基于 WTelegramClient、WPF、Quartz.NET 和 log4net 的 Telegram 桌面控制台助手。

![TelegramConsole NAS / Docker 产品简介页](docs/screenshots/00-docker-nas-overview.png)

> NAS / Docker 长期运行版：多账户 Telegram 工作区、实时消息监控和自动化任务集中在同一套 Web 控制台中。

界面图与各页签说明见 [界面图集](docs/SCREENSHOTS.md)。所有公开图片均不包含真实账号、会话、密钥或网络信息。

## 解决方案结构

- `TelegramConsole.Core`：业务模型与服务接口。
- `TelegramConsole.Infrastructure`：Telegram、Quartz、SQLite、日志、加密存储、代理和邮件实现。
- `TelegramConsole.Runtime`：跨界面复用的多账户长期运行管理器。
- `TelegramConsole.AI`：独立 AI 能力库；统一封装 Microsoft Agent Framework (MAF)、OpenAI 兼容模型与本机 Codex CLI 登录适配。
- `TelegramConsole.Web`：面向 NAS/Docker 的 Web 管理站和 API。
- `TelegramConsoleApp`：WPF 桌面界面。

## 主要功能

- Telegram 一键登录，支持验证码和两步验证密码。
- WPF 使用唯一管理中心统一维护多账户、设备资源、全局异常和运行日志；各账号工作区只承载聊天、监控及账号自动化业务，后台自动启动账号不会弹出或闪烁工作区窗口。
- 登录成功后锁定登录入口，仅显示当前账号和在线/连接异常状态，避免误点重复登录。
- 私聊、群聊和独立 TUI 风格聊天控制台。
- 聊天终端支持“控制台 / 可视化 / 分屏”三种显示模式；可视化模式参考 Unigram 的消息气泡结构，复用同一条历史与实时消息流，不改变登录、监控、发送和定时任务流程。
- 可视化消息支持引用关系、自己/他人/@我的样式、撤回缓存标识，以及图片、视频、动图、语音、音频、文件、贴纸、投票、位置、联系人和网页等媒体卡片；可下载媒体可直接打开。
- 可视化模式按需加载账号隔离的媒体缩略图，并显示日期分隔、转发来源、作者签名、编辑/置顶状态、浏览数、转发数和表情回应；正文链接可直接打开，引用块可跳转原消息。
- 可视化消息右键支持引用、编辑、撤回、转发、复制正文、复制链接和快速表情回应，全部复用 WTelegramClient 服务接口。
- 控制台可区分图片、视频、语音、贴纸和文件等媒体类型；可下载的媒体标签可点击并按账号缓存后打开。
- 群消息监控。
- “@我的消息”按账号保存提及记录，并可通知到指定机器人或私聊。
- 每日或每周定时签到，支持勾选、多选、编辑、立即执行，以及 Telegram/邮件完成通知。
- 间隔聊天分析：按配置周期读取来源会话，达到最低消息数后生成聊天简报并发送到指定会话；消息不足时跨间隔继续累计。
- 可靠加密发件箱记录发送状态并阻止重复发送；结果未知的消息只允许人工确认后重试。
- Telegram 服务器一次性定时消息，程序关闭后仍由 Telegram 按时发送。
- 全局/会话消息搜索（Telegram 远端搜索 + 账号隔离的本地 SQLite FTS 索引），支持 Forum Topic 筛选。
- 搜索结果可直接回复、引用回复、转发、编辑、删除并复制频道消息链接。
- 可配置关键词、正则、@、会话或发送人自动化规则，执行 Telegram、邮件或日志动作。
- Telegram 云草稿和会话文件夹管理。
- 转发过滤：按账号配置“显示名单 / 过滤名单”，在新消息显示前按转发来源匹配并自动删除命中消息；支持 Web 与 WPF 配置。
- 消息索引保留策略：本地搜索索引按时间和每账户条数自动清理，历史加载和远端搜索回填不会重复重写 FTS 索引。
- log4net 运行日志和 SQLite 异常中心；只有真实异常日志入库，界面业务校验仅弹窗提示。
- 支持代理配置，SOCKS5 默认 `127.0.0.1:7890`，并对代理长连接启用 TCP keep-alive。
- 支持中文/英文界面；未设置语言偏好时跟随系统语言。
- 全局 AI 配置和按账号启用控制：支持 OpenAI、DeepSeek、本地 Ollama 等 OpenAI 兼容服务；模型调用统一经由 Microsoft Agent Framework (MAF) 的 Agent 管道执行，可用于会话摘要、回复草稿、间隔分析和指定群成员的自动回复。
- Telegram session 按手机号隔离，任务和异常数据按 Telegram 用户 ID 隔离。
- 本地配置使用 Windows DPAPI 加密保存。
- 主窗口关闭时默认隐藏到系统托盘，定时任务和监控继续运行；托盘右键显示当前账号，并可恢复窗口或彻底退出。
- NAS Web 控制台提供同一套进程资源统计，并支持最近 300 条消息的稳定增量刷新、引用回复、编辑、撤回和可用表情回应。

## 转发过滤

“效率工具 → 转发过滤”用于只保留指定来源的转发消息，或删除指定来源的转发消息。配置按账号保存，可限定某个会话，也可不限会话。

- “显示名单”和“过滤名单”各自独立启用；两者同时启用时，仅保留在显示名单内且不在过滤名单内的转发。
- 名单来源支持从账号已知用户中多选，也支持手动输入显示名或数字 ID；匹配优先使用 Telegram User ID，没有来源 ID 时回退到显示名（包括 `2020` 这类纯数字显示名）。
- 新消息在显示、缓存和索引之前执行过滤；删除成功则消息不进入聊天视图，删除失败会保留消息并写入告警日志。
- Web 入口：`效率工具 → 转发过滤`；WPF 入口：`效率工具 → 转发过滤`。
- 群组中删除他人消息需要当前账号具备管理员权限；私聊机器人会话通常可以直接删除。

## 消息索引保留

本地消息搜索索引保存在数据目录的 `messages.db`（`message_index` 表及 `message_index_fts` 全文索引）。它是**可重建的派生索引**，不是聊天记录主存储，也不包含媒体、登录配置或运行日志。为避免长期运行后无限增长，系统提供保留策略：

- Web 入口：`系统设置 → 消息索引保留`。页面显示当前索引行数、最早/最晚消息时间和数据库文件大小，并提供“立即清理”按钮；
- 可配置项：启用自动清理（默认开启）、保留天数（默认 90 天，范围 1~3650）、每账户最多条数（默认 5 万，0 表示不按条数限制）、清理间隔（默认 24 小时）、每批删除条数（默认 2000）；
- 后台按间隔执行小批量清理：先按消息发生时间删除超过保留期的行，再按每账户条数上限删除最旧的行；FTS 由触发器同步清理，无需单独处理；
- 写入分流：实时新消息和真正编辑会更新索引；重复加载会话历史或远端搜索回填使用 `INSERT OR IGNORE`，不会重写未变化的 FTS 行（原先每次打开会话都可能重写 500 条 FTS，是膨胀的主要放大器）；
- FTS5 使用 `detail=none` 减小索引体积，适用于关键词 `MATCH` 搜索；
- 清理只删除本地搜索索引，**不会删除 Telegram 服务端消息**；超出保留期的消息之后仍可通过 Telegram 远端搜索找到，只是本地索引不再永久保留；
- 历史库已经很大时，建议停服备份后一次性批量清理并 `VACUUM` 收缩数据库文件——只 `DELETE` 不 `VACUUM` 磁盘文件不会变小。

相关接口：`GET/PUT /api/settings/message-index`、`POST /api/settings/message-index/cleanup`。

## 重点界面

以下为脱敏演示图，不包含真实账号、会话、消息、密钥或网络信息。完整的 20 个页签图与操作说明见 [界面图集](docs/SCREENSHOTS.md)。

### 聊天终端：控制台、可视化与分屏

![聊天终端](docs/screenshots/01-chat-terminal.svg)

### 定时任务：每日、每周、立即执行与完成通知

![定时签到](docs/screenshots/03-schedules.svg)

### AI 助手：全局服务配置、按账号启用和自动化规则

![AI 助手](docs/screenshots/08-ai-assistant.svg)

### 多账户管理：独立账号工作区与统一运行状态

![账户管理](docs/screenshots/17-management-accounts.svg)

### 设备资源：集中查看内存、磁盘 I/O 与 Telegram 流量

![设备资源](docs/screenshots/18-management-resources.svg)

## 构建

详细使用方法见 [效率工具使用说明](docs/EFFICIENCY_TOOLS.md)。

```powershell
dotnet build .\TelegramConsole.sln
```

## NAS / Docker

NAS 版本与 WPF 使用独立数据目录，可以作为长期后台服务运行：

```powershell
Copy-Item .env.example .env
docker compose up -d --build
```

默认访问地址为 `http://localhost:5080`。详细配置、代理和备份说明见 [NAS Docker 部署](docs/NAS_DOCKER.md)。

发布文件统一输出到 `output` 目录，该目录不会提交到版本库。

## License

本项目使用 [GNU General Public License v3.0](LICENSE)。从本版本开始，衍生发布物也须遵守 GPL-3.0 的开源与分发要求。
