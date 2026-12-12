namespace TelegramConsole.Core;

public sealed class AppSettings
{
    public string Language { get; set; } = "";
    public int ApiId { get; set; }
    public string ApiHash { get; set; } = "";
    public string PhoneNumber { get; set; } = "";
    public string ChatViewMode { get; set; } = "Console";
    public bool MonitorEnabled { get; set; } = true;
    public List<ScheduledMessage> Schedules { get; set; } = [];
    public EmailSettings Email { get; set; } = new();
    public ProxySettings Proxy { get; set; } = new();
    public ExceptionAlertSettings ExceptionAlerts { get; set; } = new();
    /// <summary>Retention policy for the local message search index.</summary>
    public MessageIndexRetentionSettings MessageIndexRetention { get; set; } = new();
    /// <summary>Shared AI connection used by every Telegram account.</summary>
    public AiAssistantSettings AiAssistant { get; set; } = new();
    public Dictionary<long, AccountProfile> Accounts { get; set; } = [];
}

public sealed class AccountProfile
{
    public long UserId { get; set; }
    public string LocalName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PhoneNumber { get; set; } = "";
    public bool AutoStart { get; set; } = true;
    /// <summary>Whether this account may use the shared AI connection.</summary>
    public bool AiEnabled { get; set; }
    public int SortOrder { get; set; }
    public List<ScheduledMessage> Schedules { get; set; } = [];
    public ExceptionAlertSettings ExceptionAlerts { get; set; } = new();
    public MentionAlertSettings MentionAlerts { get; set; } = new();
    /// <summary>Legacy per-account value retained only for one-time migration to the shared configuration.</summary>
    public AiAssistantSettings AiAssistant { get; set; } = new();
    public List<AutomationRule> AutomationRules { get; set; } = [];
    public List<IntervalChatRule> IntervalChatRules { get; set; } = [];
    /// <summary>Per-account group AI reply rules. They only use the shared AI connection.</summary>
    public List<AiAutoReplyRule> AiAutoReplyRules { get; set; } = [];
    /// <summary>Opt-in conversations whose messages are persisted for later search.</summary>
    public List<ConversationArchiveRule> ConversationArchiveRules { get; set; } = [];
    /// <summary>Independent forwarded-sender filters applied before messages are displayed.</summary>
    public List<ForwardedSenderFilterRule> ForwardedSenderFilters { get; set; } = [];
}

/// <summary>A user selected from known contacts/chats, or typed manually as a name or numeric ID.</summary>
public sealed class ForwardedSenderEntry
{
    public long UserId { get; set; }
    public string Text { get; set; } = "";
}

public sealed class ForwardedSenderList
{
    public bool Enabled { get; set; }
    public List<ForwardedSenderEntry> Senders { get; set; } = [];
}

/// <summary>
/// Filters forwarded messages in one dialog. When both lists are enabled, a message is kept only
/// when its source is in the allow list and not in the exclude list.
/// </summary>
public sealed class ForwardedSenderFilterRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "转发过滤";
    public long? ChatId { get; set; }
    public string ChatTitle { get; set; } = "";
    public ForwardedSenderList AllowList { get; set; } = new();
    public ForwardedSenderList ExcludeList { get; set; } = new();
}

public sealed record TelegramUserOption(long Id, string DisplayName, string Username, bool IsBot)
{
    public string PickerLabel => string.IsNullOrWhiteSpace(Username)
        ? $"@{DisplayName} ({Id})"
        : $"@{Username} · {DisplayName} ({Id})";
}

public sealed class AiAssistantSettings
{
    /// <summary>AI functions are opt-in and shared by all Telegram accounts.</summary>
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "OpenAICompatible";
    /// <summary>
    /// Uses the locally installed Codex CLI and its ChatGPT/Codex OAuth session.
    /// No OAuth token is copied into this application's settings store.
    /// </summary>
    public bool UseCodexCliOAuth { get; set; }
    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public int ContextMessageLimit { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 60;
}

public sealed record AiTextResult(string Text, string Model, string Provider);

/// <summary>
/// An opt-in rule for replying as the current account to selected members in one group.
/// A blank target list deliberately matches nobody: automatic replies are never broad by default.
/// </summary>
public sealed class AiAutoReplyRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    /// <summary>Must be explicitly enabled before the AI may send a Telegram message.</summary>
    public bool AutoSend { get; set; }
    public bool FilterBots { get; set; } = true;
    public long ChatId { get; set; }
    public string ChatKind { get; set; } = "Channel";
    public string ChatTitle { get; set; } = "";
    public List<AiAutoReplyTarget> Targets { get; set; } = [];
    public string Instruction { get; set; } = "用简洁、友好的语气回答对方的问题；不确定时坦诚说明。";
    public int CooldownSeconds { get; set; } = 120;
    public int DailyLimit { get; set; } = 20;
    public DateOnly? UsageDate { get; set; }
    public int UsageCount { get; set; }
    public DateTimeOffset? LastSentAt { get; set; }
    public string LastStatus { get; set; } = "等待匹配消息";
}

public sealed class AiAutoReplyTarget
{
    public long UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public bool IsBot { get; set; }
}

public sealed class IntervalChatRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "聊天简报";
    public long SourceChatId { get; set; }
    public string SourceChatKind { get; set; } = "Channel";
    public string SourceChatTitle { get; set; } = "";
    public long TargetChatId { get; set; }
    public string TargetChatKind { get; set; } = "Channel";
    public string TargetChatTitle { get; set; } = "";
    public List<TelegramDeliveryTarget> Targets { get; set; } = [];
    public int IntervalMinutes { get; set; } = 3;
    public int MinimumMessageCount { get; set; } = 5;
    public int SummaryLineCount { get; set; } = 8;
    public DateTimeOffset? WindowStartedAt { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastSentAt { get; set; }
    public int LastObservedMessageCount { get; set; }
    public string LastStatus { get; set; } = "等待首次检查";
}

public sealed class MentionAlertSettings
{
    public bool NotificationsEnabled { get; set; }
    public long? TargetPeerId { get; set; }
    public string TargetPeerKind { get; set; } = "";
    public string TargetPeerTitle { get; set; } = "";
    public List<TelegramDeliveryTarget> Targets { get; set; } = [];
}

public sealed class ExceptionAlertSettings
{
    // Existing setting: controls Telegram exception alerts.
    public bool NotificationsEnabled { get; set; } = true;
    // Keep email exception alerts opt-in, independent of the Telegram channel.
    public bool EmailNotificationsEnabled { get; set; }
    /// <summary>Whether a disconnected account that needs a manual sign-in sends an email reminder.</summary>
    public bool ManualLoginEmailReminderEnabled { get; set; } = true;
    public AppLogLevel MinimumLevel { get; set; } = AppLogLevel.Error;
    public long? TelegramPeerId { get; set; }
    public string TelegramPeerKind { get; set; } = "";
    public string TelegramPeerTitle { get; set; } = "";
    public List<TelegramDeliveryTarget> TelegramTargets { get; set; } = [];
    public string EmailRecipient { get; set; } = "";
}

public sealed class ScheduledMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    /// <summary>Stable executor key. Existing tasks deserialize as a static Telegram message.</summary>
    public ScheduledTaskType TaskType { get; set; } = ScheduledTaskType.StaticMessage;
    public string Name { get; set; } = "";
    public long ChatId { get; set; }
    public string ChatKind { get; set; } = "Channel";
    public string ChatTitle { get; set; } = "";
    public List<TelegramDeliveryTarget> TelegramTargets { get; set; } = [];
    public TimeSpan Time { get; set; } = new(8, 0, 0);
    public SchedulePeriod Period { get; set; } = SchedulePeriod.Daily;
    public List<DayOfWeek> WeekDays { get; set; } = [];
    public string Message { get; set; } = "今日签到";
    /// <summary>Optional primary delivery channel for generated task content.</summary>
    public string DeliveryEmail { get; set; } = "";
    /// <summary>Number of leaders/laggards included by market-report executors.</summary>
    public int TopCount { get; set; } = 5;
    /// <summary>Number of brokerage-report watchlist entries included in the opening brief.</summary>
    public int ResearchWatchCount { get; set; } = 10;
    public DateOnly? LastSentDate { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public string LastRunStatus { get; set; } = "等待执行";
    public string LastRunDetail { get; set; } = "";
    public long? ConfirmationPeerId { get; set; }
    public string ConfirmationPeerKind { get; set; } = "";
    public string ConfirmationPeerTitle { get; set; } = "";
    public List<TelegramDeliveryTarget> ConfirmationTelegramTargets { get; set; } = [];
    public string ConfirmationEmail { get; set; } = "";
    public string ConfirmationText { get; set; } = "签到完成：{群聊}，时间 {时间}";
}

public sealed class TelegramDeliveryTarget
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
}

public static class TelegramDeliveryTargets
{
    public static List<TelegramDeliveryTarget> Normalize(
        IEnumerable<TelegramDeliveryTarget>? targets,
        long? legacyId = null,
        string? legacyKind = null,
        string? legacyTitle = null)
    {
        var source = targets?.Where(x => x is not null).ToList() ?? [];
        if (source.Count == 0 && legacyId is not null and not 0)
            source.Add(new TelegramDeliveryTarget
            {
                Id = legacyId.Value,
                Kind = legacyKind ?? "",
                Title = legacyTitle ?? ""
            });

        var normalized = source
            .Where(x => x.Id != 0 && !string.IsNullOrWhiteSpace(x.Kind))
            .Select(x => new TelegramDeliveryTarget
            {
                Id = x.Id,
                Kind = x.Kind.Trim(),
                Title = x.Title?.Trim() ?? ""
            })
            .GroupBy(x => (x.Id, x.Kind.ToUpperInvariant()))
            .Select(x => x.First())
            .ToList();
        if (normalized.Count > 50)
            throw new ArgumentException("单个配置最多支持 50 个 Telegram 目标", nameof(targets));
        return normalized;
    }
}

public enum ScheduledTaskType
{
    StaticMessage,
    AShareOpen,
    AShareClose
}

public enum SchedulePeriod
{
    Daily,
    Weekly
}

public sealed class MessageIndexRetentionSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Messages older than this many days are removed from the local search index.</summary>
    public int RetentionDays { get; set; } = 90;
    /// <summary>Maximum indexed rows kept per Telegram account. Zero disables the cap.</summary>
    public int MaxRowsPerAccount { get; set; } = 50000;
    /// <summary>Background cleanup interval in hours.</summary>
    public int CleanupIntervalHours { get; set; } = 24;
    /// <summary>Rows removed per SQLite batch so cleanup does not block message indexing.</summary>
    public int BatchSize { get; set; } = 2000;
}

public sealed class EmailSettings
{
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string FromAddress { get; set; } = "";
}

public sealed class ProxySettings
{
    public bool Enabled { get; set; } = true;
    public string Type { get; set; } = "Socks5";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7890;
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string MtProxyUrl { get; set; } = "";
}
