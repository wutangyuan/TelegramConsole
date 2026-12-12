using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using TelegramConsole.Core;
using TelegramConsole.AI;
using TelegramConsole.Infrastructure;

namespace TelegramConsole.Runtime;

public sealed class AccountRuntimeManager : IAsyncDisposable
{
    private readonly IManagedAccountCatalog _catalog;
    private readonly ISettingsStore _settingsStore;
    private readonly MessageIndexStore? _messageIndexStore;
    private readonly string _dataDirectory;
    private readonly ConcurrentDictionary<Guid, AccountRuntime> _runtimes = new();
    private bool _disposed;

    public AccountRuntimeManager(
        IManagedAccountCatalog catalog,
        ISettingsStore settingsStore,
        MessageIndexStore? messageIndexStore = null)
    {
        _catalog = catalog;
        _settingsStore = settingsStore;
        _messageIndexStore = messageIndexStore;
        _dataDirectory = settingsStore.DataDirectory;
        foreach (var definition in catalog.Load())
            _runtimes.TryAdd(definition.Id,
                new AccountRuntime(definition, catalog, settingsStore, _dataDirectory, messageIndexStore));
    }

    public IReadOnlyList<AccountRuntimeSnapshot> GetSnapshots() =>
        _runtimes.Values.Select(x => x.Snapshot).OrderBy(x => x.LocalName).ToArray();

    public async Task StartAutoAccountsAsync(CancellationToken cancellationToken = default)
    {
        var startupTasks = _runtimes.Values
            .Where(x => x.Definition.AutoStart)
            .Select(runtime => StartAutoAccountAsync(runtime, cancellationToken));
        await Task.WhenAll(startupTasks);
    }

    private static async Task StartAutoAccountAsync(AccountRuntime runtime, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await runtime.StartAsync(cancellationToken, notifyOnFailure: attempt == maxAttempts);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 3), cancellationToken);
            }
            catch
            {
                // Runtime state, logs and the final-attempt alert preserve the startup failure.
            }
        }
    }

    public async Task<AccountRuntimeSnapshot> AddAsync(CreateManagedAccountRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (request.ApiId <= 0) throw new ArgumentException("API ID 必须大于 0");
        if (string.IsNullOrWhiteSpace(request.ApiHash)) throw new ArgumentException("API Hash 不能为空");
        if (string.IsNullOrWhiteSpace(request.PhoneNumber)) throw new ArgumentException("手机号不能为空");
        if (_runtimes.Values.Any(x => NormalizePhone(x.Definition.PhoneNumber) == NormalizePhone(request.PhoneNumber)))
            throw new InvalidOperationException("该手机号已经添加");

        var definition = new ManagedAccountDefinition
        {
            LocalName = string.IsNullOrWhiteSpace(request.LocalName) ? "新账户" : request.LocalName.Trim(),
            ApiId = request.ApiId,
            ApiHash = request.ApiHash.Trim(),
            PhoneNumber = request.PhoneNumber.Trim(),
            AutoStart = request.AutoStart,
            Proxy = request.Proxy ?? new ProxySettings()
        };
        _catalog.Save(definition);
        var runtime = new AccountRuntime(
            definition, _catalog, _settingsStore, _dataDirectory, _messageIndexStore);
        if (!_runtimes.TryAdd(definition.Id, runtime)) throw new InvalidOperationException("账户运行器创建失败");
        await runtime.StartAsync(cancellationToken);
        return runtime.Snapshot;
    }

    public Task<AccountRuntimeSnapshot> StartAsync(Guid id, CancellationToken cancellationToken = default) =>
        Get(id).StartAsync(cancellationToken);

    public Task<AccountRuntimeSnapshot> ContinueLoginAsync(Guid id, string value, CancellationToken cancellationToken = default) =>
        Get(id).ContinueLoginAsync(value, cancellationToken);

    public async Task StopAsync(Guid id) => await Get(id).StopAsync();

    public async Task RemoveAsync(Guid id)
    {
        if (!_runtimes.TryRemove(id, out var runtime)) throw new KeyNotFoundException("账户不存在");
        await runtime.DisposeAsync();
        _catalog.Remove(id);
    }

    public Task<IReadOnlyList<DialogItem>> LoadDialogsAsync(Guid id) => Get(id).LoadDialogsAsync();
    public Task<IReadOnlyList<DialogItem>> RefreshDialogsAsync(Guid id) => Get(id).RefreshDialogsAsync();
    public Task<IReadOnlyList<ChatLine>> LoadHistoryAsync(Guid id, DialogItem dialog, int limit = 300) =>
        Get(id).LoadHistoryAsync(dialog, limit);
    public IReadOnlyList<ChatLine> GetRecentMessages(Guid id, int limit = 300) => Get(id).GetRecentMessages(limit);
    public Task SendAsync(Guid id, SendChatMessageRequest request) => Get(id).SendAsync(request);
    public Task SendReplyAsync(Guid id, int messageId, SendChatMessageRequest request) =>
        Get(id).SendReplyAsync(messageId, request);
    public Task EditMessageAsync(Guid id, int messageId, SendChatMessageRequest request) =>
        Get(id).EditMessageAsync(messageId, request);
    public Task DeleteMessageAsync(Guid id, int messageId, DialogItem dialog) =>
        Get(id).DeleteMessageAsync(messageId, dialog);
    public Task<IReadOnlyList<string>> LoadAvailableReactionsAsync(Guid id, DialogItem dialog) =>
        Get(id).LoadAvailableReactionsAsync(dialog);
    public Task SendReactionAsync(Guid id, int messageId, DialogItem dialog, string emoji) =>
        Get(id).SendReactionAsync(messageId, dialog, emoji);
    public Task<string> DownloadMediaAsync(Guid id, DialogItem dialog, int messageId) =>
        Get(id).DownloadMediaAsync(dialog, messageId);
    public Task<string?> DownloadMediaThumbnailAsync(Guid id, DialogItem dialog, int messageId) =>
        Get(id).DownloadMediaThumbnailAsync(dialog, messageId);
    public Task<IReadOnlyList<MessageSearchResult>> SearchMessagesAsync(Guid id, string query, DialogItem? dialog = null, int limit = 100) =>
        Get(id).SearchMessagesAsync(query, dialog, limit);
    public Task<IReadOnlyList<ForumTopicItem>> LoadForumTopicsAsync(Guid id, DialogItem dialog) =>
        Get(id).LoadForumTopicsAsync(dialog);
    public Task<ServerScheduledMessage> ScheduleServerMessageAsync(Guid id, DialogItem dialog, string text, DateTime sendAt) =>
        Get(id).ScheduleServerMessageAsync(dialog, text, sendAt);
    public Task<IReadOnlyList<ServerScheduledMessage>> LoadServerScheduledMessagesAsync(Guid id, DialogItem dialog) =>
        Get(id).LoadServerScheduledMessagesAsync(dialog);
    public Task DeleteServerScheduledMessagesAsync(Guid id, DialogItem dialog, IReadOnlyCollection<int> messageIds) =>
        Get(id).DeleteServerScheduledMessagesAsync(dialog, messageIds);
    public Task ForwardMessagesAsync(Guid id, DialogItem source, IReadOnlyCollection<int> messageIds, DialogItem target) =>
        Get(id).ForwardMessagesAsync(source, messageIds, target);
    public string GetMessageLink(Guid id, DialogItem dialog, int messageId) => Get(id).GetMessageLink(dialog, messageId);
    public Task SaveCloudDraftAsync(Guid id, DialogItem dialog, string text) => Get(id).SaveCloudDraftAsync(dialog, text);
    public Task<string> LoadCloudDraftAsync(Guid id, DialogItem dialog) => Get(id).LoadCloudDraftAsync(dialog);
    public Task<IReadOnlyList<DialogFolderItem>> LoadDialogFoldersAsync(Guid id) => Get(id).LoadDialogFoldersAsync();
    public Task CreateDialogFolderAsync(Guid id, string title, IReadOnlyCollection<DialogItem> dialogs) =>
        Get(id).CreateDialogFolderAsync(title, dialogs);
    public IReadOnlyList<AutomationRule> GetAutomationRules(Guid id) => Get(id).GetAutomationRules();
    public void UpsertAutomationRule(Guid id, AutomationRule rule) => Get(id).UpsertAutomationRule(rule);
    public void DeleteAutomationRule(Guid id, Guid ruleId) => Get(id).DeleteAutomationRule(ruleId);
    public IReadOnlyList<TelegramUserOption> GetKnownUsers(Guid id) => Get(id).GetKnownUsers();
    public IReadOnlyList<ForwardedSenderFilterRule> GetForwardedSenderFilters(Guid id) =>
        Get(id).GetForwardedSenderFilters();
    public void UpsertForwardedSenderFilter(Guid id, ForwardedSenderFilterRule rule) =>
        Get(id).UpsertForwardedSenderFilter(rule);
    public void DeleteForwardedSenderFilter(Guid id, Guid ruleId) => Get(id).DeleteForwardedSenderFilter(ruleId);
    public IReadOnlyList<ConversationArchiveRule> GetConversationArchiveRules(Guid id) =>
        Get(id).GetConversationArchiveRules();
    public Task UpsertConversationArchiveRuleAsync(Guid id, ConversationArchiveRule rule, int backfillLimit = 0) =>
        Get(id).UpsertConversationArchiveRuleAsync(rule, backfillLimit);
    public void DeleteConversationArchiveRule(Guid id, Guid ruleId) =>
        Get(id).DeleteConversationArchiveRule(ruleId);
    public Task<IReadOnlyList<ConversationArchiveRecord>> QueryConversationArchiveAsync(
        Guid id, ConversationArchiveQuery query) => Get(id).QueryConversationArchiveAsync(query);
    public IReadOnlyList<AiAutoReplyRule> GetAiAutoReplyRules(Guid id) => Get(id).GetAiAutoReplyRules();
    public void UpsertAiAutoReplyRule(Guid id, AiAutoReplyRule rule) => Get(id).UpsertAiAutoReplyRule(rule);
    public void DeleteAiAutoReplyRule(Guid id, Guid ruleId) => Get(id).DeleteAiAutoReplyRule(ruleId);
    public IReadOnlyList<ScheduledMessage> GetSchedules(Guid id) => Get(id).GetSchedules();
    public Task UpsertScheduleAsync(Guid id, ScheduledMessage schedule) => Get(id).UpsertScheduleAsync(schedule);
    public Task DeleteScheduleAsync(Guid id, Guid scheduleId) => Get(id).DeleteScheduleAsync(scheduleId);
    public Task ExecuteScheduleAsync(Guid id, Guid scheduleId) => Get(id).ExecuteScheduleAsync(scheduleId);
    public IReadOnlyList<IntervalChatRule> GetIntervalChatRules(Guid id) => Get(id).GetIntervalChatRules();
    public Task UpsertIntervalChatRuleAsync(Guid id, IntervalChatRule rule) => Get(id).UpsertIntervalChatRuleAsync(rule);
    public Task DeleteIntervalChatRuleAsync(Guid id, Guid ruleId) => Get(id).DeleteIntervalChatRuleAsync(ruleId);
    public Task ExecuteIntervalChatRuleAsync(Guid id, Guid ruleId) => Get(id).ExecuteIntervalChatRuleAsync(ruleId);
    public IReadOnlyList<AppLogEntry> GetRuntimeLogs(Guid id, AppLogLevel? level = null, string keyword = "", int limit = 300) =>
        Get(id).GetRuntimeLogs(level, keyword, limit);
    public Task<IReadOnlyList<ExceptionRecord>> QueryExceptionsAsync(Guid id, ExceptionQuery query) =>
        Get(id).QueryExceptionsAsync(query);
    public Task RetryExceptionNotificationsAsync(Guid id, IEnumerable<long> recordIds) =>
        Get(id).RetryExceptionNotificationsAsync(recordIds);
    public ExceptionAlertSettings GetExceptionAlerts(Guid id) => Get(id).GetExceptionAlerts();
    public void SaveExceptionAlerts(Guid id, ExceptionAlertSettings settings) => Get(id).SaveExceptionAlerts(settings);
    public AiAssistantSettings GetAiAssistantSettings() => GetOrMigrateAiAssistantSettings();
    public void SaveAiAssistantSettings(AiAssistantSettings settings)
    {
        var global = _settingsStore.Load();
        global.AiAssistant = CloneAiAssistantSettings(settings);
        _settingsStore.SaveGlobalSettings(global);
    }
    public bool GetAccountAiEnabled(Guid id) => Get(id).GetAccountAiEnabled();
    public void SetAccountAiEnabled(Guid id, bool enabled) => Get(id).SetAccountAiEnabled(enabled);
    public Task<AiTextResult> SummarizeWithAiAsync(Guid id, DialogItem dialog, CancellationToken cancellationToken = default) =>
        Get(id).SummarizeWithAiAsync(dialog, cancellationToken);
    public Task<AiTextResult> DraftAiReplyAsync(Guid id, DialogItem dialog, int messageId, string instruction, CancellationToken cancellationToken = default) =>
        Get(id).DraftAiReplyAsync(dialog, messageId, instruction, cancellationToken);
    public Task<AiTextResult> AskAiAsync(Guid id, DialogItem dialog, string question, string previousConversation, CancellationToken cancellationToken = default) =>
        Get(id).AskAiAsync(dialog, question, previousConversation, cancellationToken);
    public Task<AiTextResult> TestAiAssistantAsync(AiAssistantSettings settings, CancellationToken cancellationToken = default) =>
        new OpenAiCompatibleAssistantService().TestAsync(settings, cancellationToken);
    public Task<IReadOnlyList<MentionRecord>> QueryMentionsAsync(Guid id, MentionQuery query) =>
        Get(id).QueryMentionsAsync(query);
    public MentionAlertSettings GetMentionAlerts(Guid id) => Get(id).GetMentionAlerts();
    public void SaveMentionAlerts(Guid id, MentionAlertSettings settings) => Get(id).SaveMentionAlerts(settings);
    public Task TestMentionAlertAsync(Guid id) => Get(id).TestMentionAlertAsync();
    public Task TestExceptionAlertAsync(Guid id) => Get(id).TestExceptionAlertAsync();
    public Task<IReadOnlyList<OutgoingMessageRecord>> QueryOutboxAsync(Guid id, int limit = 200) =>
        Get(id).QueryOutboxAsync(limit);
    public Task RetryOutboxAsync(Guid id, long recordId) => Get(id).RetryOutboxAsync(recordId);
    public EmailSettings GetEmailSettings()
    {
        var email = _settingsStore.Load().Email;
        return CloneEmail(email);
    }

    public void SaveEmailSettings(EmailSettings email)
    {
        var settings = _settingsStore.Load();
        settings.Email = CloneEmail(email);
        _settingsStore.SaveGlobalSettings(settings);
        foreach (var runtime in _runtimes.Values) runtime.UpdateEmailSettings(email);
    }

    private AiAssistantSettings GetOrMigrateAiAssistantSettings()
    {
        var settings = _settingsStore.Load();
        if (HasAiConfiguration(settings.AiAssistant)) return CloneAiAssistantSettings(settings.AiAssistant);
        var legacy = settings.Accounts.Values.Select(x => x.AiAssistant).FirstOrDefault(HasAiConfiguration);
        if (legacy is null) return CloneAiAssistantSettings(settings.AiAssistant);
        settings.AiAssistant = CloneAiAssistantSettings(legacy);
        _settingsStore.SaveGlobalSettings(settings);
        return CloneAiAssistantSettings(settings.AiAssistant);
    }

    private static bool HasAiConfiguration(AiAssistantSettings settings) =>
        settings.Enabled || !string.IsNullOrWhiteSpace(settings.Endpoint) ||
        !string.IsNullOrWhiteSpace(settings.Model) || !string.IsNullOrWhiteSpace(settings.ApiKey);

    private static AiAssistantSettings CloneAiAssistantSettings(AiAssistantSettings settings) => new()
    {
        Enabled = settings.Enabled,
        Provider = settings.Provider,
        UseCodexCliOAuth = settings.UseCodexCliOAuth,
        Endpoint = settings.Endpoint,
        Model = settings.Model,
        ApiKey = settings.ApiKey,
        ContextMessageLimit = Math.Clamp(settings.ContextMessageLimit, 5, 100),
        TimeoutSeconds = Math.Clamp(settings.TimeoutSeconds, 10, 300)
    };

    private static EmailSettings CloneEmail(EmailSettings email) => new()
    {
        SmtpHost = email.SmtpHost,
        SmtpPort = email.SmtpPort,
        EnableSsl = email.EnableSsl,
        UserName = email.UserName,
        Password = email.Password,
        FromAddress = email.FromAddress
    };

    private AccountRuntime Get(Guid id) =>
        _runtimes.TryGetValue(id, out var runtime) ? runtime : throw new KeyNotFoundException("账户不存在");

    private static string NormalizePhone(string value) => new(value.Where(char.IsDigit).ToArray());
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var runtime in _runtimes.Values) await runtime.DisposeAsync();
        _runtimes.Clear();
    }
}

internal sealed class AccountRuntime : IAsyncDisposable
{
    private static readonly TimeSpan ProlongedRecoveryAlertDelay = TimeSpan.FromMinutes(30);
    private readonly IManagedAccountCatalog _catalog;
    private readonly ISettingsStore _store;
    private readonly MessageIndexStore? _messageIndexStore;
    private readonly string _dataDirectory;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly List<ChatLine> _messages = [];
    private readonly object _messagesSync = new();
    private readonly Queue<AppLogEntry> _logs = new();
    private readonly object _logsSync = new();
    private readonly SemaphoreSlim _aiAutoReplyGate = new(1, 1);
    private readonly HashSet<string> _handledAiAutoReplyMessages = [];
    private readonly ConversationArchiveStore _conversationArchiveStore;
    private readonly object _connectionAlertSync = new();
    private TelegramService? _telegram;
    private SchedulerService? _scheduler;
    private ExceptionMonitorService? _exceptionMonitor;
    private MentionMonitorService? _mentionMonitor;
    private IntervalChatAutomationService? _intervalChatAutomation;
    private IAiAssistantService? _aiAssistant;
    private Log4NetAppLogger? _logger;
    private AccountProfile? _profile;
    private AppSettings? _runtimeSettings;
    private AccountRuntimeStatus _status = AccountRuntimeStatus.Stopped;
    private string _statusMessage = "已停止";
    private string _loginPrompt = "";
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _lastActivityAt;
    private bool _disposed;
    private bool _manualLoginEmailSent;
    private CancellationTokenSource? _prolongedRecoveryAlertCancellation;

    public ManagedAccountDefinition Definition { get; }
    public AccountRuntimeSnapshot Snapshot => new(
        Definition.Id, Definition.LocalName, MaskPhone(Definition.PhoneNumber), Definition.TelegramUserId,
        Definition.TelegramDisplayName, Definition.AutoStart, GetAccountAiEnabled(), _status, _statusMessage, _loginPrompt,
        _startedAt, _lastActivityAt);

    public AccountRuntime(
        ManagedAccountDefinition definition,
        IManagedAccountCatalog catalog,
        ISettingsStore store,
        string dataDirectory,
        MessageIndexStore? messageIndexStore = null)
    {
        Definition = definition;
        _catalog = catalog;
        _store = store;
        _messageIndexStore = messageIndexStore;
        _dataDirectory = dataDirectory;
        _conversationArchiveStore = new ConversationArchiveStore(store);
    }

    public ExceptionAlertSettings GetExceptionAlerts()
    {
        var profile = _profile ?? throw new InvalidOperationException("请先完成 Telegram 登录后再配置异常通知");
        return CloneExceptionAlerts(profile.ExceptionAlerts);
    }

    public void SaveExceptionAlerts(ExceptionAlertSettings settings)
    {
        var profile = _profile ?? throw new InvalidOperationException("请先完成 Telegram 登录后再配置异常通知");
        settings.TelegramTargets = TelegramDeliveryTargets.Normalize(
            settings.TelegramTargets, settings.TelegramPeerId, settings.TelegramPeerKind, settings.TelegramPeerTitle);
        SyncExceptionLegacyTarget(settings);
        settings.EmailRecipient = EmailNotificationService.NormalizeRecipients(settings.EmailRecipient ?? "");
        if (settings.NotificationsEnabled && settings.TelegramTargets.Count == 0)
            throw new ArgumentException("启用 Telegram 异常通知时必须至少选择一个接收目标");
        if (settings.EmailNotificationsEnabled && string.IsNullOrWhiteSpace(settings.EmailRecipient))
            throw new ArgumentException("启用异常邮件通知时必须至少填写一个收件邮箱");
        profile.ExceptionAlerts = CloneExceptionAlerts(settings);
        _store.SaveAccount(profile);
        _exceptionMonitor?.ActivateAccount(profile.UserId, profile.ExceptionAlerts);
    }

    public MentionAlertSettings GetMentionAlerts()
    {
        var profile = _profile ?? throw new InvalidOperationException("请先完成 Telegram 登录后再配置 @我的消息通知");
        return CloneMentionAlerts(profile.MentionAlerts);
    }

    public void SaveMentionAlerts(MentionAlertSettings settings)
    {
        var profile = _profile ?? throw new InvalidOperationException("请先完成 Telegram 登录后再配置 @我的消息通知");
        settings.Targets = TelegramDeliveryTargets.Normalize(
            settings.Targets, settings.TargetPeerId, settings.TargetPeerKind, settings.TargetPeerTitle);
        SyncMentionLegacyTarget(settings);
        if (settings.NotificationsEnabled && settings.Targets.Count == 0)
            throw new ArgumentException("启用通知时必须选择机器人或私聊目标");
        profile.MentionAlerts = CloneMentionAlerts(settings);
        _store.SaveAccount(profile);
        _mentionMonitor?.ActivateAccount(profile.UserId, profile.MentionAlerts);
    }

    public Task TestMentionAlertAsync()
    {
        EnsureOnline();
        return _mentionMonitor?.SendTestNotificationAsync() ??
               throw new InvalidOperationException("账户 @消息监控服务尚未启动");
    }

    public Task TestExceptionAlertAsync()
    {
        EnsureOnline();
        return _exceptionMonitor?.SendTestNotificationAsync() ??
               throw new InvalidOperationException("账户异常监控服务尚未启动");
    }

    public bool GetAccountAiEnabled()
    {
        if (_profile is not null) return _profile.AiEnabled;
        return Definition.TelegramUserId != 0 && _store.Load().Accounts.TryGetValue(Definition.TelegramUserId, out var profile) && profile.AiEnabled;
    }

    public void SetAccountAiEnabled(bool enabled)
    {
        var userId = _profile?.UserId ?? Definition.TelegramUserId;
        if (userId == 0 || !_store.Load().Accounts.TryGetValue(userId, out var profile))
            throw new InvalidOperationException("请先完成 Telegram 登录后再设置 AI 开关");
        profile.AiEnabled = enabled;
        if (_profile is not null) _profile.AiEnabled = enabled;
        _store.SaveAccount(profile);
    }


    public async Task<AccountRuntimeSnapshot> StartAsync(
        CancellationToken cancellationToken,
        bool notifyOnFailure = true)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_status is AccountRuntimeStatus.Online or AccountRuntimeStatus.Starting or AccountRuntimeStatus.AwaitingLoginInput)
                return Snapshot;
            DisposeServices();
            _status = AccountRuntimeStatus.Starting;
            _statusMessage = "正在连接 Telegram";
            _loginPrompt = "";
            _startedAt = DateTimeOffset.Now;

            _logger = new Log4NetAppLogger(Path.Combine(_dataDirectory, "logs", Definition.Id.ToString("N")));
            _logger.EntryWritten += OnLogEntry;
            _aiAssistant = new OpenAiCompatibleAssistantService(_logger);
            var settings = BuildSettings();
            _runtimeSettings = settings;
            _telegram = new TelegramService(_store, _logger, _messageIndexStore);
            _telegram.MessageReceived += OnMessageReceived;
            _telegram.MessageDeleted += OnMessageDeleted;
            _telegram.ConnectionStateChanged += OnConnectionStateChanged;
            _scheduler = new SchedulerService(_telegram, _store, settings, _logger);
            _intervalChatAutomation = new IntervalChatAutomationService(_telegram, _store, _logger);
            _exceptionMonitor = new ExceptionMonitorService(_store, _logger, _telegram, settings);
            _mentionMonitor = new MentionMonitorService(_store, _telegram, _logger);

            var prompt = await _telegram.BeginLoginAsync(settings);
            if (prompt is null) await CompleteLoginAsync();
            else SetLoginPrompt(prompt);
            return Snapshot;
        }
        catch (Exception ex)
        {
            _status = AccountRuntimeStatus.Faulted;
            _statusMessage = SafeMessage(ex);
            _logger?.Error("AccountRuntime", "账户启动失败", ex);
            if (notifyOnFailure)
                await SendManualLoginRequiredEmailAsync($"账户自动连接失败：{_statusMessage}");
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<AccountRuntimeSnapshot> ContinueLoginAsync(string value, CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_telegram is null || _status != AccountRuntimeStatus.AwaitingLoginInput)
                throw new InvalidOperationException("当前账户没有等待登录输入");
            var prompt = await _telegram.ContinueLoginAsync(value ?? "");
            if (prompt is null) await CompleteLoginAsync(); else SetLoginPrompt(prompt);
            return Snapshot;
        }
        catch (Exception ex)
        {
            _statusMessage = SafeMessage(ex);
            _logger?.Warning("AccountRuntime", "登录输入处理失败", ex);
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    private AppSettings BuildSettings()
    {
        var settings = _store.Load();
        settings.ApiId = Definition.ApiId;
        settings.ApiHash = Definition.ApiHash;
        settings.PhoneNumber = Definition.PhoneNumber;
        settings.Proxy = Definition.Proxy;
        return settings;
    }

    private static ExceptionAlertSettings CloneExceptionAlerts(ExceptionAlertSettings settings) => new()
    {
        NotificationsEnabled = settings.NotificationsEnabled,
        EmailNotificationsEnabled = settings.EmailNotificationsEnabled,
        ManualLoginEmailReminderEnabled = settings.ManualLoginEmailReminderEnabled,
        MinimumLevel = settings.MinimumLevel,
        TelegramPeerId = settings.TelegramPeerId,
        TelegramPeerKind = settings.TelegramPeerKind,
        TelegramPeerTitle = settings.TelegramPeerTitle,
        TelegramTargets = TelegramDeliveryTargets.Normalize(
            settings.TelegramTargets, settings.TelegramPeerId, settings.TelegramPeerKind, settings.TelegramPeerTitle),
        EmailRecipient = settings.EmailRecipient
    };

    private static MentionAlertSettings CloneMentionAlerts(MentionAlertSettings settings) => new()
    {
        NotificationsEnabled = settings.NotificationsEnabled,
        TargetPeerId = settings.TargetPeerId,
        TargetPeerKind = settings.TargetPeerKind,
        TargetPeerTitle = settings.TargetPeerTitle,
        Targets = TelegramDeliveryTargets.Normalize(
            settings.Targets, settings.TargetPeerId, settings.TargetPeerKind, settings.TargetPeerTitle)
    };

    private static void SyncExceptionLegacyTarget(ExceptionAlertSettings settings)
    {
        var first = settings.TelegramTargets.FirstOrDefault();
        settings.TelegramPeerId = first?.Id;
        settings.TelegramPeerKind = first?.Kind ?? "";
        settings.TelegramPeerTitle = first?.Title ?? "";
    }

    private static void SyncMentionLegacyTarget(MentionAlertSettings settings)
    {
        var first = settings.Targets.FirstOrDefault();
        settings.TargetPeerId = first?.Id;
        settings.TargetPeerKind = first?.Kind ?? "";
        settings.TargetPeerTitle = first?.Title ?? "";
    }


    private async Task CompleteLoginAsync()
    {
        if (_telegram is null || _scheduler is null || _exceptionMonitor is null || _mentionMonitor is null) return;
        Definition.TelegramUserId = _telegram.CurrentUserId;
        Definition.TelegramDisplayName = _telegram.CurrentUser;
        _catalog.Save(Definition);
        var settings = _store.Load();
        _profile = settings.Accounts.GetValueOrDefault(Definition.TelegramUserId) ?? new AccountProfile
        {
            UserId = Definition.TelegramUserId,
            LocalName = Definition.LocalName,
            DisplayName = Definition.TelegramDisplayName,
            PhoneNumber = Definition.PhoneNumber,
            AutoStart = Definition.AutoStart
        };
        _profile.LocalName = Definition.LocalName;
        _profile.DisplayName = Definition.TelegramDisplayName;
        _profile.PhoneNumber = Definition.PhoneNumber;
        _profile.AutoStart = Definition.AutoStart;
        _store.SaveAccount(_profile);
        try { await _telegram.LoadDialogsAsync(); }
        catch (Exception ex)
        {
            _logger?.Warning("AccountRuntime", "登录成功，但预加载会话失败；稍后可从页面重试", ex);
        }
        _telegram.ConfigureAutomationRules(_profile.AutomationRules);
        _telegram.ConfigureForwardedSenderFilters(_profile.ForwardedSenderFilters);
        await _scheduler.ActivateAccountAsync(_profile);
        await _intervalChatAutomation!.ActivateAccountAsync(_profile);
        await _scheduler.RunDueTasksAsync();
        _exceptionMonitor.ActivateAccount(_profile.UserId, _profile.ExceptionAlerts);
        _mentionMonitor.ActivateAccount(_profile.UserId, _profile.MentionAlerts);
        _status = AccountRuntimeStatus.Online;
        _statusMessage = "在线";
        _loginPrompt = "";
        _lastActivityAt = DateTimeOffset.Now;
    }

    private void SetLoginPrompt(string prompt)
    {
        _status = AccountRuntimeStatus.AwaitingLoginInput;
        _loginPrompt = prompt;
        _statusMessage = prompt switch
        {
            "verification_code" => "请输入 Telegram 验证码",
            "password" => "请输入二次验证密码",
            "email" => "请输入验证邮箱",
            "email_verification_code" => "请输入邮箱验证码",
            "first_name" => "请输入名字",
            "last_name" => "请输入姓氏",
            _ => $"登录需要输入：{prompt}"
        };
        _ = SendManualLoginRequiredEmailAsync(_statusMessage);
    }

    private void OnConnectionStateChanged(TelegramConnectionState state)
    {
        _statusMessage = state.Message;
        _status = state.Status switch
        {
            TelegramConnectionStatus.Connected => AccountRuntimeStatus.Online,
            TelegramConnectionStatus.Recovering => AccountRuntimeStatus.Recovering,
            TelegramConnectionStatus.Disconnected => AccountRuntimeStatus.Faulted,
            _ => AccountRuntimeStatus.Starting
        };
        switch (state.Status)
        {
            case TelegramConnectionStatus.Connected:
                CancelProlongedRecoveryAlert();
                lock (_connectionAlertSync) _manualLoginEmailSent = false;
                break;
            case TelegramConnectionStatus.Recovering:
                ScheduleProlongedRecoveryAlert();
                break;
            case TelegramConnectionStatus.Disconnected:
                CancelProlongedRecoveryAlert();
                _ = SendManualLoginRequiredEmailAsync(state.Message);
                break;
        }
    }

    private void ScheduleProlongedRecoveryAlert()
    {
        CancellationTokenSource cancellation;
        lock (_connectionAlertSync)
        {
            if (_manualLoginEmailSent || _prolongedRecoveryAlertCancellation is not null || _disposed) return;
            cancellation = new CancellationTokenSource();
            _prolongedRecoveryAlertCancellation = cancellation;
        }

        _ = SendProlongedRecoveryAlertAfterDelayAsync(cancellation);
    }

    private async Task SendProlongedRecoveryAlertAfterDelayAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(ProlongedRecoveryAlertDelay, cancellation.Token);
            if (!cancellation.IsCancellationRequested && !_disposed && _status == AccountRuntimeStatus.Recovering)
                await SendConnectionAlertEmailAsync(
                    "Telegram 账户持续连接异常",
                    "连接已连续 30 分钟无法恢复，系统仍在后台每 2 分钟自动重试。",
                    _statusMessage);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_connectionAlertSync)
            {
                if (ReferenceEquals(_prolongedRecoveryAlertCancellation, cancellation))
                    _prolongedRecoveryAlertCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private void CancelProlongedRecoveryAlert()
    {
        CancellationTokenSource? cancellation;
        lock (_connectionAlertSync)
        {
            cancellation = _prolongedRecoveryAlertCancellation;
            _prolongedRecoveryAlertCancellation = null;
        }
        cancellation?.Cancel();
    }

    private Task SendManualLoginRequiredEmailAsync(string reason) =>
        SendConnectionAlertEmailAsync(
            "Telegram 账户需要重新登录",
            "连接已确认无法自动恢复，需要手动重新登录。",
            reason);

    private async Task SendConnectionAlertEmailAsync(string subject, string status, string reason)
    {
        var profile = _profile;
        if (profile is null && Definition.TelegramUserId != 0)
            _store.Load().Accounts.TryGetValue(Definition.TelegramUserId, out profile);
        var settings = _runtimeSettings;
        if (profile is null || settings is null || !profile.ExceptionAlerts.ManualLoginEmailReminderEnabled) return;
        var recipient = profile.ExceptionAlerts.EmailRecipient.Trim();
        var email = settings.Email;
        if (string.IsNullOrWhiteSpace(recipient) || string.IsNullOrWhiteSpace(email.SmtpHost) ||
            string.IsNullOrWhiteSpace(email.FromAddress)) return;

        lock (_connectionAlertSync)
        {
            if (_manualLoginEmailSent) return;
            _manualLoginEmailSent = true;
        }
        var account = string.IsNullOrWhiteSpace(profile.DisplayName) ? profile.LocalName : profile.DisplayName;
        var body = $"【Telegram 控制台连接提醒】\n账户：{account}\n时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n状态：{status}\n原因：{reason}";
        try
        {
            await EmailNotificationService.SendAsync(email, recipient, subject, body);
            _logger?.Info("Telegram.Connection", $"已向 {recipient} 发送账户连接邮件提醒：{subject}");
        }
        catch (Exception ex)
        {
            lock (_connectionAlertSync) _manualLoginEmailSent = false;
            _logger?.Warning("Telegram.Connection", $"账户连接邮件提醒发送失败：{subject}", ex);
        }
    }

    private void OnMessageReceived(ChatLine line)
    {
        lock (_messagesSync)
        {
            UpsertMessage(line);
        }
        _lastActivityAt = DateTimeOffset.Now;
        _ = ProcessConversationArchiveAsync(line);
        if (!line.IsOutgoing)
            _ = ProcessAiAutoReplyAsync(line);
    }

    private async Task ProcessConversationArchiveAsync(ChatLine line)
    {
        var profile = _profile;
        var telegram = _telegram;
        if (profile is null || telegram is null || line.MessageId == 0) return;
        var rule = profile.ConversationArchiveRules.FirstOrDefault(x => x.Enabled &&
            x.SourceChatId == line.ChatId &&
            string.Equals(x.SourceChatKind, line.ChatKind, StringComparison.OrdinalIgnoreCase));
        if (rule is null || line.IsOutgoing && !rule.IncludeOutgoing) return;
        try
        {
            var targets = TelegramDeliveryTargets.Normalize(
                rule.Targets, rule.TargetPeerId, rule.TargetPeerKind, rule.TargetPeerTitle);
            var shouldForward = !line.IsOutgoing && rule.ForwardIncomingMessages && targets.Count > 0;
            var inserted = await _conversationArchiveStore.UpsertAsync(
                profile.UserId, rule.Id, line, shouldForward ? "待转发" : "");
            if (!inserted || !shouldForward) return;
            try
            {
                var source = new DialogItem(line.Chat, line.ChatId, line.ChatKind, line.IsGroup);
                foreach (var item in targets)
                {
                    var target = new DialogItem(item.Title, item.Id, item.Kind, item.Kind != "User");
                    await telegram.ForwardMessagesAsync(source, [line.MessageId], target);
                }
                await _conversationArchiveStore.SetForwardStatusAsync(
                    profile.UserId, line.ChatId, line.ChatKind, line.MessageId, $"已转发到 {targets.Count} 个目标");
            }
            catch (Exception ex)
            {
                await _conversationArchiveStore.SetForwardStatusAsync(
                    profile.UserId, line.ChatId, line.ChatKind, line.MessageId, $"转发失败：{ex.Message}");
                _logger?.Warning("ConversationArchive", $"归档消息自动转发失败：{line.Chat} #{line.MessageId}", ex);
            }
        }
        catch (Exception ex)
        {
            _logger?.Error("ConversationArchive", $"会话归档入库失败：{line.Chat} #{line.MessageId}", ex);
        }
    }

    private async Task ProcessAiAutoReplyAsync(ChatLine line)
    {
        if (!line.IsGroup || line.SenderId == 0 || _profile is null || _telegram is null || _aiAssistant is null) return;
        if (!GetAccountAiEnabled()) return;

        var settings = _store.Load().AiAssistant;
        if (!settings.Enabled) return;

        await _aiAutoReplyGate.WaitAsync();
        try
        {
            var rules = _profile.AiAutoReplyRules;
            var now = DateTimeOffset.Now;
            var today = DateOnly.FromDateTime(now.LocalDateTime);
            foreach (var rule in rules.Where(x => x.Enabled && x.ChatId == line.ChatId &&
                                                  string.Equals(x.ChatKind, line.ChatKind, StringComparison.OrdinalIgnoreCase)))
            {
                if (rule.FilterBots && line.SenderIsBot) continue;
                if (!rule.Targets.Any(x => x.UserId == line.SenderId)) continue;

                var key = $"{rule.Id:N}:{line.ChatKind}:{line.ChatId}:{line.MessageId}";
                if (!_handledAiAutoReplyMessages.Add(key)) continue;

                if (!rule.AutoSend)
                {
                    rule.LastStatus = $"已匹配 {line.Sender}，未开启自动发送";
                    _store.SaveAccount(_profile);
                    _logger?.Info("AI.AutoReply", $"命中规则“{rule.ChatTitle}”，但自动发送未开启：{line.Sender}");
                    continue;
                }

                if (rule.UsageDate != today)
                {
                    rule.UsageDate = today;
                    rule.UsageCount = 0;
                }
                if (rule.DailyLimit > 0 && rule.UsageCount >= rule.DailyLimit)
                {
                    rule.LastStatus = $"已达到每日上限（{rule.DailyLimit}）";
                    _store.SaveAccount(_profile);
                    continue;
                }
                if (rule.LastSentAt is { } last && now - last < TimeSpan.FromSeconds(Math.Clamp(rule.CooldownSeconds, 10, 86400)))
                {
                    rule.LastStatus = "处于冷却时间，已跳过";
                    _store.SaveAccount(_profile);
                    continue;
                }

                var dialog = new DialogItem(rule.ChatTitle, rule.ChatId, rule.ChatKind, true);
                var context = GetRecentMessages(Math.Clamp(settings.ContextMessageLimit, 5, 100))
                    .Where(x => x.ChatId == line.ChatId && string.Equals(x.ChatKind, line.ChatKind, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.Time).ToArray();
                var result = await _aiAssistant.GenerateAutoReplyAsync(settings, dialog, line, context, rule.Instruction);
                await _telegram.SendReplyAsync(dialog, line.MessageId, result.Text);
                rule.LastSentAt = now;
                rule.UsageCount++;
                rule.LastStatus = $"已回复 {line.Sender}（{now:HH:mm:ss}）";
                _store.SaveAccount(_profile);
                _logger?.Info("AI.AutoReply", $"AI 已在“{rule.ChatTitle}”回复 {line.Sender}，消息 ID {line.MessageId}");
            }
        }
        catch (Exception ex)
        {
            _logger?.Warning("AI.AutoReply", "AI 自动回复执行失败", ex);
        }
        finally
        {
            _aiAutoReplyGate.Release();
        }
    }

    private void OnMessageDeleted(MessageDeletion deletion)
    {
        lock (_messagesSync)
        {
            foreach (var deleted in deletion.Messages)
            {
                var index = _messages.FindIndex(x => SameMessage(x, deletion.ChatKind, deletion.ChatId, deleted.MessageId));
                if (index < 0) continue; // Only show withdrawals whose original text is cached.
                _messages[index] = _messages[index] with
                {
                    Text = string.IsNullOrWhiteSpace(deleted.Text) ? _messages[index].Text : deleted.Text,
                    IsDeleted = true
                };
            }
        }
        _lastActivityAt = DateTimeOffset.Now;
        var accountId = _profile?.UserId ?? Definition.TelegramUserId;
        if (accountId != 0) _ = _conversationArchiveStore.MarkDeletedAsync(accountId, deletion);
    }

    private void UpsertMessage(ChatLine line)
    {
        var index = line.MessageId > 0
            ? _messages.FindIndex(x => SameMessage(x, line.ChatKind, line.ChatId, line.MessageId))
            : -1;
        if (index >= 0) _messages[index] = line;
        else _messages.Add(line);
        while (_messages.Count > 500) _messages.RemoveAt(0);
    }

    private static bool SameMessage(ChatLine line, string kind, long chatId, int messageId) =>
        line.MessageId == messageId && line.ChatId == chatId &&
        string.Equals(line.ChatKind, kind, StringComparison.OrdinalIgnoreCase);

    private void OnLogEntry(AppLogEntry entry)
    {
        lock (_logsSync)
        {
            _logs.Enqueue(entry);
            while (_logs.Count > 1000) _logs.Dequeue();
        }
    }

    public IReadOnlyList<ChatLine> GetRecentMessages(int limit)
    {
        lock (_messagesSync) return _messages.TakeLast(Math.Clamp(limit, 1, 500)).ToArray();
    }

    public IReadOnlyList<AppLogEntry> GetRuntimeLogs(AppLogLevel? level, string keyword, int limit)
    {
        lock (_logsSync)
        {
            IEnumerable<AppLogEntry> query = _logs;
            if (level.HasValue) query = query.Where(x => x.Level == level.Value);
            if (!string.IsNullOrWhiteSpace(keyword))
                query = query.Where(x =>
                    x.Category.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    (x.Exception?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false));
            return query.TakeLast(Math.Clamp(limit, 1, 1000)).Reverse().ToArray();
        }
    }

    public Task<IReadOnlyList<ExceptionRecord>> QueryExceptionsAsync(ExceptionQuery query)
    {
        if (_exceptionMonitor is null) throw new InvalidOperationException("账户异常监控服务尚未启动");
        return _exceptionMonitor.QueryAsync(query with { Limit = Math.Clamp(query.Limit, 1, 1000) });
    }

    public Task RetryExceptionNotificationsAsync(IEnumerable<long> recordIds)
    {
        EnsureOnline();
        if (!GetAccountAiEnabled()) throw new InvalidOperationException("当前账号未启用 AI 功能，请在管理中心的账号列表中开启");
        return _exceptionMonitor?.RetryNotificationsAsync(recordIds) ??
               throw new InvalidOperationException("账户异常监控服务尚未启动");
    }

    public Task<IReadOnlyList<MentionRecord>> QueryMentionsAsync(MentionQuery query)
    {
        if (_mentionMonitor is null) throw new InvalidOperationException("账户 @消息监控服务尚未启动");
        return _mentionMonitor.QueryAsync(query with { Limit = Math.Clamp(query.Limit, 1, 1000) });
    }

    public Task<IReadOnlyList<OutgoingMessageRecord>> QueryOutboxAsync(int limit)
    {
        if (_telegram is null) throw new InvalidOperationException("账户 Telegram 服务尚未启动");
        return _telegram.QueryOutboxAsync(Math.Clamp(limit, 1, 1000));
    }

    public Task RetryOutboxAsync(long recordId)
    {
        EnsureOnline();
        if (!GetAccountAiEnabled()) throw new InvalidOperationException("当前账号未启用 AI 功能，请在管理中心的账号列表中开启");
        return _telegram!.RetryOutboxAsync(recordId);
    }

    public void UpdateEmailSettings(EmailSettings email)
    {
        if (_runtimeSettings is null) return;
        _runtimeSettings.Email.SmtpHost = email.SmtpHost;
        _runtimeSettings.Email.SmtpPort = email.SmtpPort;
        _runtimeSettings.Email.EnableSsl = email.EnableSsl;
        _runtimeSettings.Email.UserName = email.UserName;
        _runtimeSettings.Email.Password = email.Password;
        _runtimeSettings.Email.FromAddress = email.FromAddress;
    }

    public Task<IReadOnlyList<DialogItem>> LoadDialogsAsync()
    {
        EnsureOnline();
        return LoadDialogsCoreAsync();
    }

    public Task<IReadOnlyList<DialogItem>> RefreshDialogsAsync()
    {
        EnsureOnline();
        return RefreshDialogsCoreAsync();
    }

    private async Task<IReadOnlyList<DialogItem>> LoadDialogsCoreAsync() => await _telegram!.LoadDialogsAsync();
    private async Task<IReadOnlyList<DialogItem>> RefreshDialogsCoreAsync() => await _telegram!.RefreshDialogsAsync();

    public async Task<IReadOnlyList<ChatLine>> LoadHistoryAsync(DialogItem dialog, int limit)
    {
        EnsureOnline();
        var history = await _telegram!.LoadHistoryAsync(dialog, Math.Clamp(limit, 1, 300));
        lock (_messagesSync)
            foreach (var line in history) UpsertMessage(line);
        return history;
    }

    public async Task<AiTextResult> SummarizeWithAiAsync(DialogItem dialog, CancellationToken cancellationToken)
    {
        EnsureOnline();
        var settings = _store.Load().AiAssistant;
        var service = _aiAssistant ?? throw new InvalidOperationException("AI 助手服务尚未启动");
        var history = await LoadHistoryAsync(dialog, Math.Clamp(settings.ContextMessageLimit, 5, 100));
        return await service.SummarizeAsync(settings, dialog, history, cancellationToken);
    }

    public async Task<AiTextResult> DraftAiReplyAsync(
        DialogItem dialog, int messageId, string instruction, CancellationToken cancellationToken)
    {
        EnsureOnline();
        if (messageId <= 0) throw new ArgumentException("请选择需要生成草稿的消息");
        var settings = _store.Load().AiAssistant;
        var service = _aiAssistant ?? throw new InvalidOperationException("AI 助手服务尚未启动");
        var history = await LoadHistoryAsync(dialog, Math.Clamp(settings.ContextMessageLimit, 5, 100));
        var target = history.LastOrDefault(x => x.MessageId == messageId && x.ChatId == dialog.Id);
        if (target is null) throw new InvalidOperationException("未在当前会话的已加载消息中找到目标消息，请刷新会话后重试");
        return await service.DraftReplyAsync(settings, dialog, target, history, instruction ?? "", cancellationToken);
    }

    public async Task<AiTextResult> AskAiAsync(
        DialogItem dialog, string question, string previousConversation, CancellationToken cancellationToken)
    {
        EnsureOnline();
        if (!GetAccountAiEnabled()) throw new InvalidOperationException("当前账号未启用 AI 功能");
        if (string.IsNullOrWhiteSpace(question)) throw new ArgumentException("请输入要询问当前会话的问题");
        var settings = _store.Load().AiAssistant;
        var service = _aiAssistant ?? throw new InvalidOperationException("AI 助手服务尚未启动");
        var history = await LoadHistoryAsync(dialog, Math.Clamp(settings.ContextMessageLimit, 5, 100));
        return await service.AskAboutConversationAsync(
            settings, dialog, history, question.Trim(), previousConversation ?? "", cancellationToken);
    }

    public Task SendAsync(SendChatMessageRequest request)
    {
        EnsureOnline();
        if (string.IsNullOrWhiteSpace(request.Message)) throw new ArgumentException("消息不能为空");
        return _telegram!.SendAsync(
            new DialogItem(request.DialogName, request.DialogId, request.DialogKind, request.DialogKind != "User"),
            request.Message.Trim());
    }

    public Task SendReplyAsync(int messageId, SendChatMessageRequest request)
    {
        EnsureOnline();
        ValidateMessageOperation(messageId, request.Message);
        return _telegram!.SendReplyAsync(ToDialog(request), messageId, request.Message.Trim());
    }

    public Task EditMessageAsync(int messageId, SendChatMessageRequest request)
    {
        EnsureOnline();
        ValidateMessageOperation(messageId, request.Message);
        return _telegram!.EditMessageAsync(ToDialog(request), messageId, request.Message.Trim());
    }

    public Task DeleteMessageAsync(int messageId, DialogItem dialog)
    {
        EnsureOnline();
        if (messageId <= 0) throw new ArgumentException("消息 ID 无效");
        return _telegram!.DeleteMessagesAsync(dialog, [messageId], revoke: true);
    }

    public Task<IReadOnlyList<string>> LoadAvailableReactionsAsync(DialogItem dialog)
    {
        EnsureOnline();
        return _telegram!.LoadAvailableReactionsAsync(dialog);
    }

    public Task SendReactionAsync(int messageId, DialogItem dialog, string emoji)
    {
        EnsureOnline();
        if (messageId <= 0) throw new ArgumentException("消息 ID 无效");
        return _telegram!.SendReactionAsync(dialog, messageId, emoji?.Trim() ?? "");
    }

    public Task<string> DownloadMediaAsync(DialogItem dialog, int messageId)
    {
        EnsureOnline();
        if (messageId <= 0) throw new ArgumentException("消息 ID 无效");
        return _telegram!.DownloadMediaAsync(dialog, messageId);
    }

    public Task<string?> DownloadMediaThumbnailAsync(DialogItem dialog, int messageId)
    {
        EnsureOnline();
        if (messageId <= 0) throw new ArgumentException("消息 ID 无效");
        return _telegram!.DownloadMediaThumbnailAsync(dialog, messageId);
    }

    public Task<IReadOnlyList<MessageSearchResult>> SearchMessagesAsync(string query, DialogItem? dialog, int limit)
    {
        EnsureOnline();
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("请输入搜索关键词");
        return _telegram!.SearchMessagesAsync(query.Trim(), dialog, Math.Clamp(limit, 1, 500));
    }

    public Task<IReadOnlyList<ForumTopicItem>> LoadForumTopicsAsync(DialogItem dialog)
    {
        EnsureOnline();
        return _telegram!.LoadForumTopicsAsync(dialog);
    }

    public Task<ServerScheduledMessage> ScheduleServerMessageAsync(DialogItem dialog, string text, DateTime sendAt)
    {
        EnsureOnline();
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("定时消息内容不能为空");
        return _telegram!.ScheduleServerMessageAsync(dialog, text.Trim(), sendAt);
    }

    public Task<IReadOnlyList<ServerScheduledMessage>> LoadServerScheduledMessagesAsync(DialogItem dialog)
    {
        EnsureOnline();
        return _telegram!.LoadServerScheduledMessagesAsync(dialog);
    }

    public Task DeleteServerScheduledMessagesAsync(DialogItem dialog, IReadOnlyCollection<int> messageIds)
    {
        EnsureOnline();
        return _telegram!.DeleteServerScheduledMessagesAsync(dialog, messageIds);
    }

    public Task ForwardMessagesAsync(DialogItem source, IReadOnlyCollection<int> messageIds, DialogItem target)
    {
        EnsureOnline();
        if (messageIds.Count == 0) throw new ArgumentException("请选择要转发的消息");
        return _telegram!.ForwardMessagesAsync(source, messageIds, target);
    }

    public string GetMessageLink(DialogItem dialog, int messageId)
    {
        EnsureOnline();
        if (messageId <= 0) throw new ArgumentException("消息 ID 无效");
        return _telegram!.GetMessageLink(dialog, messageId);
    }

    public Task SaveCloudDraftAsync(DialogItem dialog, string text)
    {
        EnsureOnline();
        return _telegram!.SaveCloudDraftAsync(dialog, text ?? "");
    }

    public Task<string> LoadCloudDraftAsync(DialogItem dialog)
    {
        EnsureOnline();
        return _telegram!.LoadCloudDraftAsync(dialog);
    }

    public Task<IReadOnlyList<DialogFolderItem>> LoadDialogFoldersAsync()
    {
        EnsureOnline();
        return _telegram!.LoadDialogFoldersAsync();
    }

    public Task CreateDialogFolderAsync(string title, IReadOnlyCollection<DialogItem> dialogs)
    {
        EnsureOnline();
        return _telegram!.CreateDialogFolderAsync(title, dialogs);
    }

    private static DialogItem ToDialog(SendChatMessageRequest request) =>
        new(request.DialogName, request.DialogId, request.DialogKind, request.DialogKind != "User");

    private static void ValidateMessageOperation(int messageId, string message)
    {
        if (messageId <= 0) throw new ArgumentException("消息 ID 无效");
        if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("消息不能为空");
    }

    public IReadOnlyList<AutomationRule> GetAutomationRules() =>
        _profile?.AutomationRules.ToArray() ?? [];

    public void UpsertAutomationRule(AutomationRule rule)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户自动化规则尚未加载");
        if (string.IsNullOrWhiteSpace(rule.Name)) throw new ArgumentException("规则名称不能为空");
        if (rule.Trigger is not AutomationTrigger.Mention and not AutomationTrigger.Chat &&
            string.IsNullOrWhiteSpace(rule.Pattern))
            throw new ArgumentException("当前触发条件必须填写匹配内容");
        if (rule.Trigger == AutomationTrigger.RegularExpression)
            _ = new Regex(rule.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (rule.Trigger == AutomationTrigger.Chat && rule.ChatId is null)
            throw new ArgumentException("指定会话触发条件必须选择会话");
        rule.Targets = TelegramDeliveryTargets.Normalize(
            rule.Targets, rule.TargetPeerId, rule.TargetPeerKind, rule.TargetPeerTitle);
        var automationFirstTarget = rule.Targets.FirstOrDefault();
        rule.TargetPeerId = automationFirstTarget?.Id;
        rule.TargetPeerKind = automationFirstTarget?.Kind ?? "";
        rule.TargetPeerTitle = automationFirstTarget?.Title ?? "";
        if (rule.Action == AutomationAction.Telegram && rule.Targets.Count == 0)
            throw new ArgumentException("发送到 Telegram 必须选择目标");
        if (rule.Action == AutomationAction.Email && string.IsNullOrWhiteSpace(rule.EmailRecipient))
            throw new ArgumentException("发送邮件必须填写收件地址");
        rule.Name = rule.Name.Trim();
        rule.Pattern = rule.Pattern?.Trim() ?? "";
        rule.EmailRecipient = EmailNotificationService.NormalizeRecipients(rule.EmailRecipient ?? "");
        rule.MessageTemplate = string.IsNullOrWhiteSpace(rule.MessageTemplate)
            ? "规则 {规则} 命中：[{群聊}] {发送人}: {内容}"
            : rule.MessageTemplate.Trim();
        var index = profile.AutomationRules.FindIndex(x => x.Id == rule.Id);
        if (index < 0) profile.AutomationRules.Add(rule); else profile.AutomationRules[index] = rule;
        _store.SaveAccount(profile);
        _telegram!.ConfigureAutomationRules(profile.AutomationRules);
    }

    public void DeleteAutomationRule(Guid ruleId)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户自动化规则尚未加载");
        profile.AutomationRules.RemoveAll(x => x.Id == ruleId);
        _store.SaveAccount(profile);
        _telegram!.ConfigureAutomationRules(profile.AutomationRules);
    }

    public IReadOnlyList<TelegramUserOption> GetKnownUsers()
    {
        EnsureOnline();
        return _telegram!.GetKnownUsers();
    }

    public IReadOnlyList<ForwardedSenderFilterRule> GetForwardedSenderFilters()
    {
        if (_profile is not null) return _profile.ForwardedSenderFilters.ToArray();
        return Definition.TelegramUserId != 0 &&
               _store.Load().Accounts.TryGetValue(Definition.TelegramUserId, out var profile)
            ? profile.ForwardedSenderFilters.ToArray()
            : [];
    }

    public void UpsertForwardedSenderFilter(ForwardedSenderFilterRule rule)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户配置尚未加载");
        if (string.IsNullOrWhiteSpace(rule.Name)) throw new ArgumentException("规则名称不能为空");
        rule.Name = rule.Name.Trim();
        rule.ChatTitle = rule.ChatTitle?.Trim() ?? "";
        rule.AllowList ??= new ForwardedSenderList();
        rule.ExcludeList ??= new ForwardedSenderList();
        NormalizeForwardedSenderList(rule.AllowList, "显示名单");
        NormalizeForwardedSenderList(rule.ExcludeList, "过滤名单");
        var index = profile.ForwardedSenderFilters.FindIndex(x => x.Id == rule.Id);
        if (index < 0) profile.ForwardedSenderFilters.Add(rule); else profile.ForwardedSenderFilters[index] = rule;
        _store.SaveAccount(profile);
        _telegram!.ConfigureForwardedSenderFilters(profile.ForwardedSenderFilters);
    }

    public void DeleteForwardedSenderFilter(Guid ruleId)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户配置尚未加载");
        profile.ForwardedSenderFilters.RemoveAll(x => x.Id == ruleId);
        _store.SaveAccount(profile);
        _telegram!.ConfigureForwardedSenderFilters(profile.ForwardedSenderFilters);
    }

    private static void NormalizeForwardedSenderList(ForwardedSenderList list, string label)
    {
        list.Senders = (list.Senders ?? [])
            .Where(x => x is not null)
            .Select(x => new ForwardedSenderEntry { UserId = x.UserId, Text = (x.Text ?? "").Trim() })
            .Where(x => x.UserId != 0 || x.Text.Length > 0)
            .GroupBy(x => x.UserId != 0 ? $"id:{x.UserId}" : $"text:{x.Text}")
            .Select(x => x.First())
            .ToList();
        if (list.Enabled && list.Senders.Count == 0)
            throw new ArgumentException($"启用{label}时，请至少选择一个用户或输入一个名称/ID");
    }

    public IReadOnlyList<ConversationArchiveRule> GetConversationArchiveRules()
    {
        if (_profile is not null) return _profile.ConversationArchiveRules.ToArray();
        return Definition.TelegramUserId != 0 &&
               _store.Load().Accounts.TryGetValue(Definition.TelegramUserId, out var profile)
            ? profile.ConversationArchiveRules.ToArray()
            : [];
    }

    public async Task UpsertConversationArchiveRuleAsync(ConversationArchiveRule rule, int backfillLimit)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户会话归档配置尚未加载");
        if (rule.SourceChatId == 0) throw new ArgumentException("请选择需要归档的来源会话");
        if (string.IsNullOrWhiteSpace(rule.SourceChatKind)) throw new ArgumentException("来源会话类型无效");
        rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? rule.SourceChatTitle : rule.Name.Trim();
        rule.SourceChatKind = rule.SourceChatKind.Trim();
        rule.SourceChatTitle = rule.SourceChatTitle?.Trim() ?? "";
        rule.TargetPeerKind = rule.TargetPeerKind?.Trim() ?? "";
        rule.TargetPeerTitle = rule.TargetPeerTitle?.Trim() ?? "";
        rule.Targets = TelegramDeliveryTargets.Normalize(
            rule.Targets, rule.TargetPeerId, rule.TargetPeerKind, rule.TargetPeerTitle);
        var archiveFirstTarget = rule.Targets.FirstOrDefault();
        rule.TargetPeerId = archiveFirstTarget?.Id;
        rule.TargetPeerKind = archiveFirstTarget?.Kind ?? "";
        rule.TargetPeerTitle = archiveFirstTarget?.Title ?? "";
        if (rule.ForwardIncomingMessages && rule.Targets.Count == 0)
            throw new ArgumentException("启用自动转发时必须选择转发目标");
        if (rule.Targets.Any(x => SamePeer(rule.SourceChatId, rule.SourceChatKind, x.Id, x.Kind)))
            throw new ArgumentException("归档来源和转发目标不能是同一个会话");

        var others = profile.ConversationArchiveRules.Where(x => x.Id != rule.Id).ToArray();
        if (others.Any(x => SamePeer(x.SourceChatId, x.SourceChatKind, rule.SourceChatId, rule.SourceChatKind)))
            throw new ArgumentException("该来源会话已经存在归档规则");
        if (rule.ForwardIncomingMessages && rule.Targets.Any(target =>
                others.Any(x => SamePeer(x.SourceChatId, x.SourceChatKind, target.Id, target.Kind))))
            throw new ArgumentException("转发目标已是另一个归档来源，为防止循环转发不能保存");
        if (others.Any(x => x.ForwardIncomingMessages && TelegramDeliveryTargets.Normalize(
                x.Targets, x.TargetPeerId, x.TargetPeerKind, x.TargetPeerTitle).Any(target =>
                    SamePeer(rule.SourceChatId, rule.SourceChatKind, target.Id, target.Kind))))
            throw new ArgumentException("该来源会话是另一个归档规则的转发目标，为防止循环转发不能保存");

        var index = profile.ConversationArchiveRules.FindIndex(x => x.Id == rule.Id);
        if (index < 0) profile.ConversationArchiveRules.Add(rule);
        else profile.ConversationArchiveRules[index] = rule;
        _store.SaveAccount(profile);

        var limit = Math.Clamp(backfillLimit, 0, 1000);
        if (limit == 0) return;
        var dialog = new DialogItem(
            rule.SourceChatTitle, rule.SourceChatId, rule.SourceChatKind, rule.SourceChatKind != "User");
        var history = await _telegram!.LoadHistoryAsync(dialog, limit);
        foreach (var line in history.Where(x => rule.IncludeOutgoing || !x.IsOutgoing))
            await _conversationArchiveStore.UpsertAsync(profile.UserId, rule.Id, line, "历史导入");
    }

    public void DeleteConversationArchiveRule(Guid ruleId)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户会话归档配置尚未加载");
        profile.ConversationArchiveRules.RemoveAll(x => x.Id == ruleId);
        _store.SaveAccount(profile);
    }

    public Task<IReadOnlyList<ConversationArchiveRecord>> QueryConversationArchiveAsync(
        ConversationArchiveQuery query)
    {
        var accountId = _profile?.UserId ?? Definition.TelegramUserId;
        return _conversationArchiveStore.QueryAsync(accountId, query);
    }

    private static bool SamePeer(long firstId, string firstKind, long secondId, string secondKind) =>
        firstId == secondId && string.Equals(firstKind, secondKind, StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<AiAutoReplyRule> GetAiAutoReplyRules() =>
        _profile?.AiAutoReplyRules.ToArray() ?? [];

    public void UpsertAiAutoReplyRule(AiAutoReplyRule rule)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户 AI 自动回复规则尚未加载");
        if (rule.ChatId == 0 || !string.Equals(rule.ChatKind, "Channel", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(rule.ChatKind, "Chat", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("AI 自动回复必须选择群聊或频道");
        if (rule.Targets.Count == 0) throw new ArgumentException("请至少选择一个指定成员");
        rule.Targets = rule.Targets.Where(x => x.UserId != 0).GroupBy(x => x.UserId).Select(x => x.First()).ToList();
        rule.CooldownSeconds = Math.Clamp(rule.CooldownSeconds, 10, 86400);
        rule.DailyLimit = Math.Clamp(rule.DailyLimit, 0, 1000);
        rule.Instruction = string.IsNullOrWhiteSpace(rule.Instruction)
            ? "用简洁、友好的语气回答对方的问题；不确定时坦诚说明。"
            : rule.Instruction.Trim();
        var index = profile.AiAutoReplyRules.FindIndex(x => x.Id == rule.Id);
        if (index >= 0)
        {
            var existing = profile.AiAutoReplyRules[index];
            rule.UsageDate = existing.UsageDate;
            rule.UsageCount = existing.UsageCount;
            rule.LastSentAt = existing.LastSentAt;
            rule.LastStatus = existing.LastStatus;
            profile.AiAutoReplyRules[index] = rule;
        }
        else profile.AiAutoReplyRules.Add(rule);
        _store.SaveAccount(profile);
    }

    public void DeleteAiAutoReplyRule(Guid ruleId)
    {
        EnsureOnline();
        var profile = _profile ?? throw new InvalidOperationException("账户 AI 自动回复规则尚未加载");
        profile.AiAutoReplyRules.RemoveAll(x => x.Id == ruleId);
        _store.SaveAccount(profile);
    }

    public IReadOnlyList<ScheduledMessage> GetSchedules()
    {
        if (_profile is not null) return _profile.Schedules.ToArray();
        return Definition.TelegramUserId != 0 &&
               _store.Load().Accounts.TryGetValue(Definition.TelegramUserId, out var profile)
            ? profile.Schedules.ToArray()
            : [];
    }

    public async Task UpsertScheduleAsync(ScheduledMessage schedule)
    {
        EnsureOnline();
        if (_profile is null || _scheduler is null) throw new InvalidOperationException("账户任务尚未加载");
        schedule.DeliveryEmail = EmailNotificationService.NormalizeRecipients(schedule.DeliveryEmail ?? "");
        schedule.ConfirmationEmail = EmailNotificationService.NormalizeRecipients(schedule.ConfirmationEmail ?? "");
        schedule.TelegramTargets = TelegramDeliveryTargets.Normalize(
            schedule.TelegramTargets, schedule.ChatId, schedule.ChatKind, schedule.ChatTitle);
        var scheduleFirstTarget = schedule.TelegramTargets.FirstOrDefault();
        schedule.ChatId = scheduleFirstTarget?.Id ?? 0;
        schedule.ChatKind = scheduleFirstTarget?.Kind ?? "";
        schedule.ChatTitle = scheduleFirstTarget?.Title ?? "";
        schedule.ConfirmationTelegramTargets = TelegramDeliveryTargets.Normalize(
            schedule.ConfirmationTelegramTargets, schedule.ConfirmationPeerId,
            schedule.ConfirmationPeerKind, schedule.ConfirmationPeerTitle);
        var confirmationFirstTarget = schedule.ConfirmationTelegramTargets.FirstOrDefault();
        schedule.ConfirmationPeerId = confirmationFirstTarget?.Id;
        schedule.ConfirmationPeerKind = confirmationFirstTarget?.Kind ?? "";
        schedule.ConfirmationPeerTitle = confirmationFirstTarget?.Title ?? "";
        if (schedule.TelegramTargets.Count == 0 && string.IsNullOrWhiteSpace(schedule.DeliveryEmail))
            throw new ArgumentException("至少需要选择一个 Telegram 会话或填写投递邮箱");
        if (schedule.TaskType == ScheduledTaskType.StaticMessage && string.IsNullOrWhiteSpace(schedule.Message))
            throw new ArgumentException("固定消息内容不能为空");
        if (schedule.Time < TimeSpan.Zero || schedule.Time >= TimeSpan.FromDays(1))
            throw new ArgumentException("执行时间必须在 00:00 至 23:59 之间");
        if (schedule.Period == SchedulePeriod.Weekly && schedule.WeekDays.Count == 0)
            throw new ArgumentException("每周任务至少需要选择一天");
        schedule.WeekDays = schedule.WeekDays.Distinct().OrderBy(x => x).ToList();
        schedule.Name = string.IsNullOrWhiteSpace(schedule.Name)
            ? schedule.TaskType switch
            {
                ScheduledTaskType.AShareOpen => "A股每日盘前分析",
                ScheduledTaskType.AShareClose => "A股每日收盘简报",
                _ => schedule.ChatTitle
            }
            : schedule.Name.Trim();
        schedule.Message = schedule.Message?.Trim() ?? "";
        schedule.TopCount = Math.Clamp(schedule.TopCount, 0, 10);
        schedule.ResearchWatchCount = schedule.ResearchWatchCount >= 15 ? 15 : 10;
        var index = _profile.Schedules.FindIndex(x => x.Id == schedule.Id);
        if (index < 0) _profile.Schedules.Add(schedule); else _profile.Schedules[index] = schedule;
        _store.SaveAccount(_profile);
        await _scheduler.UpsertAsync(schedule);
    }

    public async Task DeleteScheduleAsync(Guid scheduleId)
    {
        EnsureOnline();
        if (_profile is null || _scheduler is null) return;
        _profile.Schedules.RemoveAll(x => x.Id == scheduleId);
        _store.SaveAccount(_profile);
        await _scheduler.DeleteAsync(scheduleId);
    }

    public Task ExecuteScheduleAsync(Guid scheduleId)
    {
        EnsureOnline();
        return _scheduler!.ExecuteNowAsync(scheduleId);
    }

    public IReadOnlyList<IntervalChatRule> GetIntervalChatRules() =>
        _profile?.IntervalChatRules.ToArray() ?? [];

    public async Task UpsertIntervalChatRuleAsync(IntervalChatRule rule)
    {
        EnsureOnline();
        if (_profile is null || _intervalChatAutomation is null)
            throw new InvalidOperationException("账户间隔分析服务尚未加载");
        rule.Targets = TelegramDeliveryTargets.Normalize(
            rule.Targets, rule.TargetChatId, rule.TargetChatKind, rule.TargetChatTitle);
        if (rule.Targets.Count == 0) throw new ArgumentException("请至少选择一个发送目标");
        var firstTarget = rule.Targets[0];
        rule.TargetChatId = firstTarget.Id;
        rule.TargetChatKind = firstTarget.Kind;
        rule.TargetChatTitle = firstTarget.Title;
        var index = _profile.IntervalChatRules.FindIndex(x => x.Id == rule.Id);
        if (index < 0) _profile.IntervalChatRules.Add(rule); else _profile.IntervalChatRules[index] = rule;
        _store.SaveAccount(_profile);
        await _intervalChatAutomation.UpsertAsync(rule);
    }

    public async Task DeleteIntervalChatRuleAsync(Guid ruleId)
    {
        EnsureOnline();
        if (_profile is null || _intervalChatAutomation is null) return;
        _profile.IntervalChatRules.RemoveAll(x => x.Id == ruleId);
        _store.SaveAccount(_profile);
        await _intervalChatAutomation.DeleteAsync(ruleId);
    }

    public Task ExecuteIntervalChatRuleAsync(Guid ruleId)
    {
        EnsureOnline();
        return _intervalChatAutomation!.ExecuteNowAsync(ruleId);
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            DisposeServices();
            _status = AccountRuntimeStatus.Stopped;
            _statusMessage = "已停止";
            _loginPrompt = "";
            _startedAt = null;
        }
        finally { _lifecycle.Release(); }
    }

    private void DisposeServices()
    {
        CancelProlongedRecoveryAlert();
        if (_telegram is not null) _telegram.MessageReceived -= OnMessageReceived;
        if (_telegram is not null) _telegram.MessageDeleted -= OnMessageDeleted;
        if (_telegram is not null) _telegram.ConnectionStateChanged -= OnConnectionStateChanged;
        _mentionMonitor?.Dispose();
        _exceptionMonitor?.Dispose();
        _intervalChatAutomation?.Dispose();
        _scheduler?.Dispose();
        _telegram?.Dispose();
        if (_logger is not null) _logger.EntryWritten -= OnLogEntry;
        _logger?.Dispose();
        _mentionMonitor = null;
        _exceptionMonitor = null;
        _intervalChatAutomation = null;
        _aiAssistant = null;
        _scheduler = null;
        _telegram = null;
        _logger = null;
        _profile = null;
        _runtimeSettings = null;
    }

    private void EnsureOnline()
    {
        if (_status != AccountRuntimeStatus.Online || _telegram?.IsLoggedIn != true)
            throw new InvalidOperationException("账户当前不在线");
    }

    private static string MaskPhone(string phone)
    {
        if (phone.Length < 7) return "***";
        return phone[..Math.Min(3, phone.Length)] + new string('*', Math.Max(3, phone.Length - 7)) + phone[^4..];
    }

    private static string SafeMessage(Exception ex) => ex is AggregateException aggregate
        ? aggregate.GetBaseException().Message
        : ex.Message;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync();
        _aiAutoReplyGate.Dispose();
        _lifecycle.Dispose();
    }
}
