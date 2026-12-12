using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using TelegramConsole.Core;
using TelegramConsole.Infrastructure;
using TelegramConsole.Runtime;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var dataDirectory = builder.Configuration["TELEGRAMCONSOLE_DATA_DIR"] ??
                    Environment.GetEnvironmentVariable("TELEGRAMCONSOLE_DATA_DIR") ??
                    Path.Combine(builder.Environment.ContentRootPath, "data");
builder.Services.AddSingleton<ISettingsStore>(_ => new PortableSettingsStore(dataDirectory));
builder.Services.AddSingleton<IManagedAccountCatalog>(_ => new EncryptedManagedAccountCatalog(dataDirectory));
builder.Services.AddSingleton<IApplicationResourceMonitor>(_ => new ApplicationResourceMonitor(dataDirectory));
builder.Services.AddSingleton<MessageIndexStore>();
builder.Services.AddSingleton<AccountRuntimeManager>();
builder.Services.AddHostedService<AccountRuntimeHostedService>();
builder.Services.AddHostedService<MessageIndexMaintenanceService>();
builder.Services.AddHealthChecks();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "TelegramConsole.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
    });

var app = builder.Build();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (path.StartsWithSegments("/health") ||
        path.StartsWithSegments("/auth") ||
        path.StartsWithSegments("/locales") ||
        path == "/settings/language" ||
        path == "/login.html" ||
        path == "/styles.css")
    {
        await next();
        return;
    }

    if (context.User.Identity?.IsAuthenticated == true)
    {
        await next();
        return;
    }

    if (path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { title = "未登录", detail = "请先登录管理端", status = 401 });
        return;
    }

    context.Response.Redirect("/login.html");
});
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "0";
        return Task.CompletedTask;
    });
    await next();
});

app.UseStaticFiles();
app.MapGet("/", () => Results.Redirect("/index.html?v=20260717-settings"));
app.MapPost("/auth/login", async (AdminLoginInput request, HttpContext context) =>
{
    var configuredPassword = Environment.GetEnvironmentVariable("TELEGRAMCONSOLE_ADMIN_PASSWORD");
    if (string.IsNullOrWhiteSpace(configuredPassword))
        return Results.Problem("TELEGRAMCONSOLE_ADMIN_PASSWORD 未配置", statusCode: 503);

    if (request.Username != "admin" || !FixedTimeEquals(request.Password, configuredPassword))
        return Results.Json(new { title = "登录失败", detail = "账号或密码错误", status = 401 }, statusCode: 401);

    var identity = new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "admin")],
        CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = request.RememberMe });
    return Results.Ok(new { username = "admin" });
});
app.MapPost("/auth/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
});
app.MapGet("/settings/language", (ISettingsStore store) =>
    Results.Ok(new { Language = NormalizeLanguagePreference(store.Load().Language) }));
app.MapHealthChecks("/health/live");
app.MapGet("/health/ready", (AccountRuntimeManager manager) =>
{
    var snapshots = manager.GetSnapshots();
    return Results.Ok(new
    {
        status = "ready",
        accounts = snapshots.Count,
        online = snapshots.Count(x => x.Status == AccountRuntimeStatus.Online),
        recovering = snapshots.Count(x => x.Status == AccountRuntimeStatus.Recovering),
        faulted = snapshots.Count(x => x.Status == AccountRuntimeStatus.Faulted)
    });
});

var api = app.MapGroup("/api");
api.MapGet("/settings/language", (ISettingsStore store) =>
{
    var language = NormalizeLanguagePreference(store.Load().Language);
    return Results.Ok(new { Language = language });
});
api.MapPut("/settings/language", (LanguageSettingsInput request, ISettingsStore store) =>
{
    var language = NormalizeLanguagePreference(request.Language);
    var settings = store.Load();
    settings.Language = language;
    store.SaveGlobalSettings(settings);
    return Results.NoContent();
});
api.MapGet("/settings/message-index", async (ISettingsStore store, MessageIndexStore index, CancellationToken ct) =>
{
    var settings = store.Load().MessageIndexRetention;
    var stats = await index.GetStatsAsync(ct);
    return Results.Ok(new
    {
        settings.Enabled,
        settings.RetentionDays,
        settings.MaxRowsPerAccount,
        settings.CleanupIntervalHours,
        settings.BatchSize,
        stats.RowCount,
        stats.FirstMessageAt,
        stats.LastMessageAt,
        stats.FileBytes
    });
});
api.MapPut("/settings/message-index", (MessageIndexRetentionInput request, ISettingsStore store) =>
{
    if (request.RetentionDays is < 1 or > 3650) throw new ArgumentException("保留天数必须是 1 到 3650");
    if (request.MaxRowsPerAccount is < 0 or > 10_000_000) throw new ArgumentException("每账户条数上限必须是 0 到 10000000");
    if (request.CleanupIntervalHours is < 1 or > 168) throw new ArgumentException("清理间隔必须是 1 到 168 小时");
    if (request.BatchSize is < 100 or > 10000) throw new ArgumentException("批量大小必须是 100 到 10000");

    var settings = store.Load();
    settings.MessageIndexRetention = new MessageIndexRetentionSettings
    {
        Enabled = request.Enabled,
        RetentionDays = request.RetentionDays,
        MaxRowsPerAccount = request.MaxRowsPerAccount,
        CleanupIntervalHours = request.CleanupIntervalHours,
        BatchSize = request.BatchSize
    };
    store.SaveGlobalSettings(settings);
    return Results.NoContent();
});
api.MapPost("/settings/message-index/cleanup", async (ISettingsStore store, MessageIndexStore index, CancellationToken ct) =>
{
    var settings = store.Load().MessageIndexRetention;
    var result = await index.CleanupAsync(
        settings.RetentionDays, settings.MaxRowsPerAccount, settings.BatchSize, ct);
    return Results.Ok(result);
});
api.MapGet("/settings/email", (AccountRuntimeManager manager) =>
{
    var email = manager.GetEmailSettings();
    return Results.Ok(new
    {
        email.SmtpHost,
        email.SmtpPort,
        email.EnableSsl,
        email.UserName,
        email.FromAddress,
        PasswordConfigured = !string.IsNullOrEmpty(email.Password)
    });
});
api.MapPut("/settings/email", (EmailSettingsInput request, AccountRuntimeManager manager) =>
{
    var host = request.SmtpHost?.Trim() ?? "";
    var from = request.FromAddress?.Trim() ?? "";
    var userName = request.UserName?.Trim() ?? "";
    if (request.SmtpPort is < 1 or > 65535) throw new ArgumentException("SMTP 端口必须是 1 到 65535");
    var hasAnyValue = host.Length > 0 || from.Length > 0 || userName.Length > 0 || !string.IsNullOrEmpty(request.Password);
    if (hasAnyValue && (host.Length == 0 || from.Length == 0))
        throw new ArgumentException("请至少填写 SMTP 服务器和发件地址");
    var previous = manager.GetEmailSettings();
    manager.SaveEmailSettings(new EmailSettings
    {
        SmtpHost = host,
        SmtpPort = request.SmtpPort,
        EnableSsl = request.EnableSsl,
        UserName = userName,
        Password = request.ClearPassword ? "" : string.IsNullOrEmpty(request.Password) ? previous.Password : request.Password,
        FromAddress = from
    });
    return Results.NoContent();
});
api.MapPost("/settings/email/test", async (EmailTestInput request, AccountRuntimeManager manager) =>
{
    var recipient = request.Recipient?.Trim() ?? "";
    if (recipient.Length == 0) throw new ArgumentException("请输入测试收件邮箱");
    recipient = EmailNotificationService.NormalizeRecipients(recipient);
    await EmailNotificationService.SendAsync(
        manager.GetEmailSettings(), recipient, "TelegramConsole 邮件测试", $"TelegramConsole SMTP 配置测试成功。\n时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
    return Results.Ok(new { message = $"测试邮件已发送到 {EmailNotificationService.ParseRecipients(recipient).Count} 个邮箱" });
});
api.MapPost("/system/proxy-test", async (ProxyTestInput request, CancellationToken cancellationToken) =>
{
    var host = request.Host?.Trim() ?? "";
    if (host.Length == 0) throw new ArgumentException("代理地址不能为空");
    if (request.Port is < 1 or > 65535) throw new ArgumentException("代理端口必须是 1 到 65535");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(8));
    var stopwatch = Stopwatch.StartNew();
    using var client = new TcpClient();
    try { await client.ConnectAsync(host, request.Port, timeout.Token); }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        throw new TimeoutException($"连接 {host}:{request.Port} 超时");
    }
    return Results.Ok(new { message = $"容器可以连接 {host}:{request.Port}", elapsedMilliseconds = stopwatch.ElapsedMilliseconds });
});
api.MapGet("/system", (AccountRuntimeManager manager) => Results.Ok(new
{
    name = "TelegramConsole NAS",
    version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0.0",
    startedAt = SystemStart.StartedAt,
    accounts = manager.GetSnapshots().Count,
    online = manager.GetSnapshots().Count(x => x.Status == AccountRuntimeStatus.Online)
}));
api.MapGet("/system/resources", (IApplicationResourceMonitor monitor) => Results.Ok(monitor.Capture()));
api.MapGet("/accounts", (AccountRuntimeManager manager) => manager.GetSnapshots());
api.MapPost("/accounts", async (CreateManagedAccountRequest request, AccountRuntimeManager manager, CancellationToken ct) =>
    Results.Ok(await manager.AddAsync(request, ct)));
api.MapPost("/accounts/{id:guid}/start", async (Guid id, AccountRuntimeManager manager, CancellationToken ct) =>
    Results.Ok(await manager.StartAsync(id, ct)));
api.MapPost("/accounts/{id:guid}/login", async (Guid id, LoginInput request, AccountRuntimeManager manager, CancellationToken ct) =>
    Results.Ok(await manager.ContinueLoginAsync(id, request.Value, ct)));
api.MapPost("/accounts/{id:guid}/stop", async (Guid id, AccountRuntimeManager manager) =>
{
    await manager.StopAsync(id);
    return Results.NoContent();
});
api.MapDelete("/accounts/{id:guid}", async (Guid id, AccountRuntimeManager manager) =>
{
    await manager.RemoveAsync(id);
    return Results.NoContent();
});
api.MapPut("/accounts/{id:guid}/ai-enabled", (Guid id, AccountAiEnabledInput request, AccountRuntimeManager manager) =>
{
    manager.SetAccountAiEnabled(id, request.Enabled);
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/dialogs", async (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(await manager.LoadDialogsAsync(id)));
api.MapPost("/accounts/{id:guid}/dialogs/refresh", async (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(await manager.RefreshDialogsAsync(id)));
api.MapGet("/accounts/{id:guid}/history", async (
    Guid id, long dialogId, string dialogKind, string dialogName, bool isGroup,
    int? limit, AccountRuntimeManager manager) =>
    Results.Ok(await manager.LoadHistoryAsync(
        id, new DialogItem(dialogName, dialogId, dialogKind, isGroup), limit ?? 300)));
api.MapGet("/settings/ai", (AccountRuntimeManager manager) =>
{
    var settings = manager.GetAiAssistantSettings();
    return Results.Ok(new
    {
        settings.Enabled,
        settings.Provider,
        settings.UseCodexCliOAuth,
        settings.Endpoint,
        settings.Model,
        settings.ContextMessageLimit,
        settings.TimeoutSeconds,
        ApiKeyConfigured = !string.IsNullOrWhiteSpace(settings.ApiKey)
    });
});
api.MapPut("/settings/ai", (AiAssistantSettingsInput request, AccountRuntimeManager manager) =>
{
    var previous = manager.GetAiAssistantSettings();
    var endpoint = request.Endpoint?.Trim() ?? "";
    var model = request.Model?.Trim() ?? "";
    var codexCliOAuth = request.UseCodexCliOAuth || string.Equals(request.Provider, "CodexCliOAuth", StringComparison.OrdinalIgnoreCase);
    if (request.Enabled && !codexCliOAuth && (endpoint.Length == 0 || model.Length == 0))
        throw new ArgumentException("启用 AI 助手前，请填写接口地址和模型名称");
    manager.SaveAiAssistantSettings(new AiAssistantSettings
    {
        Enabled = request.Enabled,
        Provider = codexCliOAuth ? "CodexCliOAuth" : "OpenAICompatible",
        UseCodexCliOAuth = codexCliOAuth,
        Endpoint = endpoint,
        Model = model,
        ApiKey = request.ClearApiKey ? "" : string.IsNullOrWhiteSpace(request.ApiKey) ? previous.ApiKey : request.ApiKey.Trim(),
        ContextMessageLimit = Math.Clamp(request.ContextMessageLimit, 5, 100),
        TimeoutSeconds = Math.Clamp(request.TimeoutSeconds, 10, 300)
    });
    return Results.NoContent();
});
api.MapPost("/settings/ai/test", async (AiAssistantSettingsInput request, AccountRuntimeManager manager, CancellationToken ct) =>
{
    var previous = manager.GetAiAssistantSettings();
    var settings = new AiAssistantSettings
    {
        Enabled = true,
        Provider = request.UseCodexCliOAuth || string.Equals(request.Provider, "CodexCliOAuth", StringComparison.OrdinalIgnoreCase) ? "CodexCliOAuth" : "OpenAICompatible",
        UseCodexCliOAuth = request.UseCodexCliOAuth || string.Equals(request.Provider, "CodexCliOAuth", StringComparison.OrdinalIgnoreCase),
        Endpoint = request.Endpoint?.Trim() ?? "",
        Model = request.Model?.Trim() ?? "",
        ApiKey = request.ClearApiKey ? "" : string.IsNullOrWhiteSpace(request.ApiKey) ? previous.ApiKey : request.ApiKey.Trim(),
        ContextMessageLimit = Math.Clamp(request.ContextMessageLimit, 5, 100),
        TimeoutSeconds = Math.Clamp(request.TimeoutSeconds, 10, 300)
    };
    var result = await manager.TestAiAssistantAsync(settings, ct);
    return Results.Ok(new { message = $"AI 连接成功：{result.Text}" });
});
api.MapPost("/accounts/{id:guid}/ai/summary", async (Guid id, AiDialogInput request, AccountRuntimeManager manager, CancellationToken ct) =>
    Results.Ok(await manager.SummarizeWithAiAsync(id, request.ToDialog(), ct)));
api.MapPost("/accounts/{id:guid}/ai/reply-draft", async (Guid id, AiReplyDraftInput request, AccountRuntimeManager manager, CancellationToken ct) =>
    Results.Ok(await manager.DraftAiReplyAsync(id, request.ToDialog(), request.MessageId, request.Instruction ?? "", ct)));
api.MapPost("/accounts/{id:guid}/ai/ask", async (Guid id, AiQuestionInput request, AccountRuntimeManager manager, CancellationToken ct) =>
    Results.Ok(await manager.AskAiAsync(id, request.ToDialog(), request.Question, request.PreviousConversation ?? "", ct)));
api.MapGet("/accounts/{id:guid}/ai-auto-reply-rules", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetAiAutoReplyRules(id)));
api.MapPost("/accounts/{id:guid}/ai-auto-reply-rules", (Guid id, AiAutoReplyRule request, AccountRuntimeManager manager) =>
{
    manager.UpsertAiAutoReplyRule(id, request);
    return Results.Ok(request);
});
api.MapDelete("/accounts/{id:guid}/ai-auto-reply-rules/{ruleId:guid}", (Guid id, Guid ruleId, AccountRuntimeManager manager) =>
{
    manager.DeleteAiAutoReplyRule(id, ruleId);
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/messages", (Guid id, int? limit, AccountRuntimeManager manager) =>
    manager.GetRecentMessages(id, limit ?? 300));
api.MapPost("/accounts/{id:guid}/messages", async (Guid id, SendChatMessageRequest request, AccountRuntimeManager manager) =>
{
    await manager.SendAsync(id, request);
    return Results.Accepted();
});
api.MapPost("/accounts/{id:guid}/messages/{messageId:int}/reply", async (
    Guid id, int messageId, SendChatMessageRequest request, AccountRuntimeManager manager) =>
{
    await manager.SendReplyAsync(id, messageId, request);
    return Results.Accepted();
});
api.MapPut("/accounts/{id:guid}/messages/{messageId:int}", async (
    Guid id, int messageId, SendChatMessageRequest request, AccountRuntimeManager manager) =>
{
    await manager.EditMessageAsync(id, messageId, request);
    return Results.Accepted();
});
api.MapDelete("/accounts/{id:guid}/messages/{messageId:int}", async (
    Guid id, int messageId, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
{
    await manager.DeleteMessageAsync(
        id, messageId, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User"));
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/reactions", async (
    Guid id, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
    Results.Ok(await manager.LoadAvailableReactionsAsync(
        id, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User"))));
api.MapPost("/accounts/{id:guid}/messages/{messageId:int}/reaction", async (
    Guid id, int messageId, SendReactionInput request, AccountRuntimeManager manager) =>
{
    await manager.SendReactionAsync(
        id, messageId,
        new DialogItem(request.DialogName, request.DialogId, request.DialogKind, request.DialogKind != "User"),
        request.Emoji);
    return Results.Accepted();
});
api.MapGet("/accounts/{id:guid}/message-search", async (
    Guid id, string query, long? dialogId, string? dialogKind, string? dialogName, bool? isGroup, int? limit,
    AccountRuntimeManager manager) =>
{
    DialogItem? dialog = dialogId is long value
        ? new DialogItem(dialogName ?? "", value, dialogKind ?? "User", isGroup ?? dialogKind != "User")
        : null;
    return Results.Ok(await manager.SearchMessagesAsync(id, query, dialog, limit ?? 100));
});
api.MapGet("/accounts/{id:guid}/forum-topics", async (
    Guid id, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
    Results.Ok(await manager.LoadForumTopicsAsync(id, new DialogItem(dialogName, dialogId, dialogKind, true))));
api.MapPost("/accounts/{id:guid}/messages/forward", async (
    Guid id, ForwardMessagesInput request, AccountRuntimeManager manager) =>
{
    await manager.ForwardMessagesAsync(id, request.Source.ToDialog(), request.MessageIds, request.Target.ToDialog());
    return Results.Accepted();
});
api.MapGet("/accounts/{id:guid}/messages/{messageId:int}/link", (
    Guid id, int messageId, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
    Results.Ok(new { link = manager.GetMessageLink(id, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User"), messageId) }));
api.MapGet("/accounts/{id:guid}/messages/{messageId:int}/media", async (
    Guid id, int messageId, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
{
    var path = await manager.DownloadMediaAsync(
        id, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User"), messageId);
    return Results.File(path, fileDownloadName: Path.GetFileName(path), enableRangeProcessing: true);
});
api.MapGet("/accounts/{id:guid}/messages/{messageId:int}/thumbnail", async (
    Guid id, int messageId, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
{
    var path = await manager.DownloadMediaThumbnailAsync(
        id, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User"), messageId);
    return path is null ? Results.NotFound() : Results.File(path, enableRangeProcessing: true);
});
api.MapGet("/accounts/{id:guid}/server-schedules", async (
    Guid id, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
    Results.Ok(await manager.LoadServerScheduledMessagesAsync(id, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User"))));
api.MapPost("/accounts/{id:guid}/server-schedules", async (
    Guid id, ServerScheduleInput request, AccountRuntimeManager manager) =>
    Results.Ok(await manager.ScheduleServerMessageAsync(id, request.Dialog.ToDialog(), request.Text, request.SendAt.LocalDateTime)));
api.MapDelete("/accounts/{id:guid}/server-schedules", async (
    Guid id, [FromBody] DeleteServerSchedulesInput request, AccountRuntimeManager manager) =>
{
    await manager.DeleteServerScheduledMessagesAsync(id, request.Dialog.ToDialog(), request.MessageIds);
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/cloud-draft", async (
    Guid id, long dialogId, string dialogKind, string dialogName, AccountRuntimeManager manager) =>
    Results.Ok(new { text = await manager.LoadCloudDraftAsync(id, new DialogItem(dialogName, dialogId, dialogKind, dialogKind != "User")) }));
api.MapPut("/accounts/{id:guid}/cloud-draft", async (Guid id, CloudDraftInput request, AccountRuntimeManager manager) =>
{
    await manager.SaveCloudDraftAsync(id, request.Dialog.ToDialog(), request.Text ?? "");
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/dialog-folders", async (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(await manager.LoadDialogFoldersAsync(id)));
api.MapPost("/accounts/{id:guid}/dialog-folders", async (Guid id, CreateDialogFolderInput request, AccountRuntimeManager manager) =>
{
    await manager.CreateDialogFolderAsync(id, request.Title, request.Dialogs.Select(x => x.ToDialog()).ToArray());
    return Results.Accepted();
});
api.MapGet("/accounts/{id:guid}/automation-rules", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetAutomationRules(id)));
api.MapPost("/accounts/{id:guid}/automation-rules", (Guid id, AutomationRule request, AccountRuntimeManager manager) =>
{
    manager.UpsertAutomationRule(id, request);
    return Results.Ok(request);
});
api.MapDelete("/accounts/{id:guid}/automation-rules/{ruleId:guid}", (Guid id, Guid ruleId, AccountRuntimeManager manager) =>
{
    manager.DeleteAutomationRule(id, ruleId);
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/known-users", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetKnownUsers(id)));
api.MapGet("/accounts/{id:guid}/forwarded-sender-filters", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetForwardedSenderFilters(id)));
api.MapPost("/accounts/{id:guid}/forwarded-sender-filters", (Guid id, ForwardedSenderFilterRule request, AccountRuntimeManager manager) =>
{
    manager.UpsertForwardedSenderFilter(id, request);
    return Results.Ok(request);
});
api.MapDelete("/accounts/{id:guid}/forwarded-sender-filters/{ruleId:guid}", (Guid id, Guid ruleId, AccountRuntimeManager manager) =>
{
    manager.DeleteForwardedSenderFilter(id, ruleId);
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/conversation-archive/rules", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetConversationArchiveRules(id)));
api.MapPost("/accounts/{id:guid}/conversation-archive/rules", async (
    Guid id, ConversationArchiveRuleInput request, AccountRuntimeManager manager) =>
{
    var rule = request.ToModel();
    await manager.UpsertConversationArchiveRuleAsync(id, rule, request.BackfillLimit);
    return Results.Ok(rule);
});
api.MapDelete("/accounts/{id:guid}/conversation-archive/rules/{ruleId:guid}", (
    Guid id, Guid ruleId, AccountRuntimeManager manager) =>
{
    manager.DeleteConversationArchiveRule(id, ruleId);
    return Results.NoContent();
});
api.MapGet("/accounts/{id:guid}/conversation-archive/records", async (
    Guid id, Guid? ruleId, DateTimeOffset? from, DateTimeOffset? to, string? keyword, int? limit,
    AccountRuntimeManager manager) =>
    Results.Ok(await manager.QueryConversationArchiveAsync(id,
        new ConversationArchiveQuery(ruleId, from, to, keyword ?? "", limit ?? 300))));
api.MapGet("/accounts/{id:guid}/schedules", (Guid id, AccountRuntimeManager manager) => manager.GetSchedules(id));
api.MapPost("/accounts/{id:guid}/schedules", async (Guid id, ScheduleInput request, AccountRuntimeManager manager) =>
{
    var schedule = request.ToModel();
    if (request.Id is Guid scheduleId && manager.GetSchedules(id).FirstOrDefault(x => x.Id == scheduleId) is { } existing)
    {
        var executionChanged = !SameTargets(existing.TelegramTargets, existing.ChatId, existing.ChatKind, existing.ChatTitle,
                                   schedule.TelegramTargets, schedule.ChatId, schedule.ChatKind, schedule.ChatTitle) ||
                               existing.TaskType != schedule.TaskType ||
                               existing.Time != schedule.Time || existing.Period != schedule.Period ||
                               !existing.WeekDays.OrderBy(x => x).SequenceEqual(schedule.WeekDays.OrderBy(x => x)) ||
                               !string.Equals(existing.Message, schedule.Message, StringComparison.Ordinal) ||
                               !string.Equals(existing.DeliveryEmail, schedule.DeliveryEmail, StringComparison.OrdinalIgnoreCase) ||
                               existing.TopCount != schedule.TopCount ||
                               existing.ResearchWatchCount != schedule.ResearchWatchCount;
        schedule.LastSentDate = executionChanged ? null : existing.LastSentDate;
        schedule.LastRunAt = existing.LastRunAt;
        schedule.LastRunStatus = existing.LastRunStatus;
        schedule.LastRunDetail = existing.LastRunDetail;
    }
    await manager.UpsertScheduleAsync(id, schedule);
    return Results.Ok(schedule);
});
api.MapDelete("/accounts/{id:guid}/schedules/{scheduleId:guid}", async (Guid id, Guid scheduleId, AccountRuntimeManager manager) =>
{
    await manager.DeleteScheduleAsync(id, scheduleId);
    return Results.NoContent();
});
api.MapPost("/accounts/{id:guid}/schedules/{scheduleId:guid}/execute", async (Guid id, Guid scheduleId, AccountRuntimeManager manager) =>
{
    await manager.ExecuteScheduleAsync(id, scheduleId);
    return Results.Ok(manager.GetSchedules(id).First(x => x.Id == scheduleId));
});
api.MapGet("/accounts/{id:guid}/interval-rules", (Guid id, AccountRuntimeManager manager) =>
    manager.GetIntervalChatRules(id));
api.MapPost("/accounts/{id:guid}/interval-rules", async (Guid id, IntervalChatRuleInput request, AccountRuntimeManager manager) =>
{
    var rule = request.ToModel();
    if (request.Id is Guid ruleId && manager.GetIntervalChatRules(id).FirstOrDefault(x => x.Id == ruleId) is { } existing)
    {
        rule.WindowStartedAt = existing.WindowStartedAt;
        rule.LastCheckedAt = existing.LastCheckedAt;
        rule.LastSentAt = existing.LastSentAt;
        rule.LastObservedMessageCount = existing.LastObservedMessageCount;
        rule.LastStatus = existing.LastStatus;
    }
    await manager.UpsertIntervalChatRuleAsync(id, rule);
    return Results.Ok(rule);
});
api.MapDelete("/accounts/{id:guid}/interval-rules/{ruleId:guid}", async (Guid id, Guid ruleId, AccountRuntimeManager manager) =>
{
    await manager.DeleteIntervalChatRuleAsync(id, ruleId);
    return Results.NoContent();
});
api.MapPost("/accounts/{id:guid}/interval-rules/{ruleId:guid}/execute", async (Guid id, Guid ruleId, AccountRuntimeManager manager) =>
{
    await manager.ExecuteIntervalChatRuleAsync(id, ruleId);
    return Results.Accepted();
});
api.MapGet("/accounts/{id:guid}/logs", (
    Guid id, string? level, string? keyword, int? limit, AccountRuntimeManager manager) =>
{
    AppLogLevel? parsedLevel = null;
    if (!string.IsNullOrWhiteSpace(level))
    {
        if (!Enum.TryParse<AppLogLevel>(level, true, out var value))
            throw new ArgumentException("日志级别无效");
        parsedLevel = value;
    }
    return manager.GetRuntimeLogs(id, parsedLevel, keyword ?? "", limit ?? 300);
});
api.MapGet("/accounts/{id:guid}/exceptions", async (
    Guid id, DateTimeOffset? from, DateTimeOffset? to, string? level, string? keyword, int? limit,
    AccountRuntimeManager manager) =>
{
    AppLogLevel? parsedLevel = null;
    if (!string.IsNullOrWhiteSpace(level))
    {
        if (!Enum.TryParse<AppLogLevel>(level, true, out var value))
            throw new ArgumentException("异常级别无效");
        parsedLevel = value;
    }
    return Results.Ok(await manager.QueryExceptionsAsync(
        id, new ExceptionQuery(from, to, parsedLevel, keyword ?? "", limit ?? 200)));
});
api.MapPost("/accounts/{id:guid}/exceptions/retry", async (
    Guid id, RecordIdsInput request, AccountRuntimeManager manager) =>
{
    await manager.RetryExceptionNotificationsAsync(id, request.Ids.Distinct());
    return Results.Accepted();
});
api.MapGet("/accounts/{id:guid}/exception-alerts", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetExceptionAlerts(id)));
api.MapPut("/accounts/{id:guid}/exception-alerts", (Guid id, ExceptionAlertsInput request, AccountRuntimeManager manager) =>
{
    manager.SaveExceptionAlerts(id, request.ToModel());
    return Results.NoContent();
});
api.MapPost("/accounts/{id:guid}/exception-alerts/test", async (Guid id, AccountRuntimeManager manager) =>
{
    await manager.TestExceptionAlertAsync(id);
    return Results.Ok(new { message = "测试异常通知已发送" });
});
api.MapGet("/accounts/{id:guid}/mentions", async (
    Guid id, string? keyword, int? limit, AccountRuntimeManager manager) =>
    Results.Ok(await manager.QueryMentionsAsync(id, new MentionQuery(keyword ?? "", limit ?? 300))));
api.MapGet("/accounts/{id:guid}/mention-alerts", (Guid id, AccountRuntimeManager manager) =>
    Results.Ok(manager.GetMentionAlerts(id)));
api.MapPut("/accounts/{id:guid}/mention-alerts", (Guid id, MentionAlertsInput request, AccountRuntimeManager manager) =>
{
    manager.SaveMentionAlerts(id, request.ToModel());
    return Results.NoContent();
});
api.MapPost("/accounts/{id:guid}/mention-alerts/test", async (Guid id, AccountRuntimeManager manager) =>
{
    await manager.TestMentionAlertAsync(id);
    return Results.Ok(new { message = "测试通知已发送" });
});
api.MapGet("/accounts/{id:guid}/outbox", async (Guid id, int? limit, AccountRuntimeManager manager) =>
    Results.Ok(await manager.QueryOutboxAsync(id, limit ?? 300)));
api.MapPost("/accounts/{id:guid}/outbox/{recordId:long}/retry", async (
    Guid id, long recordId, AccountRuntimeManager manager) =>
{
    await manager.RetryOutboxAsync(id, recordId);
    return Results.Accepted();
});

app.Use(async (context, next) =>
{
    try { await next(); }
    catch (KeyNotFoundException ex) { await WriteProblem(context, 404, ex.Message); }
    catch (ArgumentException ex) { await WriteProblem(context, 400, ex.Message); }
    catch (TimeoutException ex) { await WriteProblem(context, 408, ex.Message); }
    catch (SocketException ex) { await WriteProblem(context, 503, $"代理端口连接失败：{ex.Message}"); }
    catch (InvalidOperationException ex) { await WriteProblem(context, 409, ex.Message); }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled API exception");
        await WriteProblem(context, 500, "服务器处理失败，请查看容器日志");
    }
});

app.MapFallbackToFile("index.html");
app.Run();

static bool FixedTimeEquals(string actualValue, string expectedValue)
{
    var actual = Encoding.UTF8.GetBytes(actualValue ?? string.Empty);
    var expected = Encoding.UTF8.GetBytes(expectedValue);
    return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
}


static string NormalizeLanguagePreference(string? language) =>
    language?.Trim() switch
    {
        "zh-CN" or "zh" or "ZH-CN" or "ZH" => "zh-CN",
        "en-US" or "en" or "EN-US" or "EN" => "en-US",
        _ => ""
    };

static bool SameTargets(
    IEnumerable<TelegramDeliveryTarget>? first, long? firstLegacyId, string? firstLegacyKind, string? firstLegacyTitle,
    IEnumerable<TelegramDeliveryTarget>? second, long? secondLegacyId, string? secondLegacyKind, string? secondLegacyTitle)
{
    static string[] Keys(IEnumerable<TelegramDeliveryTarget> values) => values
        .Select(x => $"{x.Kind.ToUpperInvariant()}:{x.Id}")
        .OrderBy(x => x, StringComparer.Ordinal)
        .ToArray();
    return Keys(TelegramDeliveryTargets.Normalize(first, firstLegacyId, firstLegacyKind, firstLegacyTitle))
        .SequenceEqual(Keys(TelegramDeliveryTargets.Normalize(second, secondLegacyId, secondLegacyKind, secondLegacyTitle)));
}

static async Task WriteProblem(HttpContext context, int status, string detail)
{
    if (context.Response.HasStarted) return;
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { title = "操作失败", detail, status });
}

internal sealed record LoginInput(string Value);
internal sealed record AdminLoginInput(string Username, string Password, bool RememberMe);
internal sealed record LanguageSettingsInput(string? Language);
internal sealed record MessageIndexRetentionInput(
    bool Enabled,
    int RetentionDays,
    int MaxRowsPerAccount,
    int CleanupIntervalHours,
    int BatchSize);
internal sealed record RecordIdsInput(IReadOnlyList<long> Ids);
internal sealed record EmailSettingsInput(
    string SmtpHost, int SmtpPort, bool EnableSsl, string UserName,
    string Password, string FromAddress, bool ClearPassword);
internal sealed record EmailTestInput(string Recipient);
internal sealed record ProxyTestInput(string Host, int Port);
internal sealed record AccountAiEnabledInput(bool Enabled);
internal sealed record AiAssistantSettingsInput(
    bool Enabled,
    string? Provider,
    bool UseCodexCliOAuth,
    string? Endpoint,
    string? Model,
    string? ApiKey,
    bool ClearApiKey,
    int ContextMessageLimit,
    int TimeoutSeconds);
internal sealed record AiDialogInput(long DialogId, string DialogKind, string DialogName, bool IsGroup)
{
    public DialogItem ToDialog() => new(DialogName, DialogId, DialogKind, IsGroup);
}
internal sealed record AiReplyDraftInput(
    long DialogId, string DialogKind, string DialogName, bool IsGroup, int MessageId, string? Instruction)
{
    public DialogItem ToDialog() => new(DialogName, DialogId, DialogKind, IsGroup);
}
internal sealed record AiQuestionInput(
    long DialogId, string DialogKind, string DialogName, bool IsGroup,
    string Question, string? PreviousConversation)
{
    public DialogItem ToDialog() => new(DialogName, DialogId, DialogKind, IsGroup);
}
internal sealed record DialogInput(long Id, string Kind, string Name, bool IsGroup)
{
    public DialogItem ToDialog() => new(Name, Id, Kind, IsGroup);
}
internal sealed record ForwardMessagesInput(
    DialogInput Source, DialogInput Target, IReadOnlyList<int> MessageIds);
internal sealed record ServerScheduleInput(DialogInput Dialog, string Text, DateTimeOffset SendAt);
internal sealed record DeleteServerSchedulesInput(DialogInput Dialog, IReadOnlyList<int> MessageIds);
internal sealed record CloudDraftInput(DialogInput Dialog, string? Text);
internal sealed record CreateDialogFolderInput(string Title, IReadOnlyList<DialogInput> Dialogs);
internal sealed record ConversationArchiveRuleInput(
    Guid? Id,
    bool Enabled,
    string? Name,
    DialogInput Source,
    bool IncludeOutgoing,
    bool ForwardIncomingMessages,
    DialogInput? Target,
    IReadOnlyList<DialogInput>? Targets,
    int BackfillLimit)
{
    public ConversationArchiveRule ToModel() => new()
    {
        Id = Id ?? Guid.NewGuid(),
        Enabled = Enabled,
        Name = Name?.Trim() ?? "",
        SourceChatId = Source.Id,
        SourceChatKind = Source.Kind,
        SourceChatTitle = Source.Name,
        IncludeOutgoing = IncludeOutgoing,
        ForwardIncomingMessages = ForwardIncomingMessages,
        TargetPeerId = Target?.Id,
        TargetPeerKind = Target?.Kind ?? "",
        TargetPeerTitle = Target?.Name ?? "",
        Targets = Targets?.Select(x => new TelegramDeliveryTarget
        {
            Id = x.Id,
            Kind = x.Kind,
            Title = x.Name
        }).ToList() ?? []
    };
}
internal sealed record ExceptionAlertsInput(
    bool TelegramNotificationsEnabled,
    bool EmailNotificationsEnabled,
    bool ManualLoginEmailReminderEnabled,
    string MinimumLevel,
    long? TelegramPeerId,
    string? TelegramPeerKind,
    string? TelegramPeerTitle,
    IReadOnlyList<TelegramDeliveryTarget>? TelegramTargets,
    string? EmailRecipient)
{
    public ExceptionAlertSettings ToModel()
    {
        if (!Enum.TryParse<AppLogLevel>(MinimumLevel, true, out var minimumLevel) ||
            minimumLevel is not (AppLogLevel.Error or AppLogLevel.Critical))
            throw new ArgumentException("异常通知级别必须为 Error 或 Critical");
        return new ExceptionAlertSettings
        {
            NotificationsEnabled = TelegramNotificationsEnabled,
            EmailNotificationsEnabled = EmailNotificationsEnabled,
            ManualLoginEmailReminderEnabled = ManualLoginEmailReminderEnabled,
            MinimumLevel = minimumLevel,
            TelegramPeerId = TelegramPeerId,
            TelegramPeerKind = TelegramPeerKind?.Trim() ?? "",
            TelegramPeerTitle = TelegramPeerTitle?.Trim() ?? "",
            TelegramTargets = TelegramTargets?.ToList() ?? [],
            EmailRecipient = EmailRecipient?.Trim() ?? ""
        };
    }
}
internal sealed record SendReactionInput(
    long DialogId, string DialogKind, string DialogName, string Emoji);

internal sealed record MentionAlertsInput(
    bool NotificationsEnabled,
    long? TargetPeerId,
    string? TargetPeerKind,
    string? TargetPeerTitle,
    IReadOnlyList<TelegramDeliveryTarget>? Targets)
{
    public MentionAlertSettings ToModel() => new()
    {
        NotificationsEnabled = NotificationsEnabled,
        TargetPeerId = TargetPeerId,
        TargetPeerKind = TargetPeerKind?.Trim() ?? "",
        TargetPeerTitle = TargetPeerTitle?.Trim() ?? "",
        Targets = Targets?.ToList() ?? []
    };
}

internal sealed record ScheduleInput(
    Guid? Id,
    bool Enabled,
    ScheduledTaskType TaskType,
    string? Name,
    long ChatId,
    string ChatKind,
    string ChatTitle,
    IReadOnlyList<TelegramDeliveryTarget>? TelegramTargets,
    string Time,
    SchedulePeriod Period,
    IReadOnlyList<DayOfWeek>? WeekDays,
    string Message,
    string? DeliveryEmail,
    int TopCount,
    int ResearchWatchCount,
    long? ConfirmationPeerId,
    string? ConfirmationPeerKind,
    string? ConfirmationPeerTitle,
    IReadOnlyList<TelegramDeliveryTarget>? ConfirmationTelegramTargets,
    string? ConfirmationEmail,
    string? ConfirmationText)
{
    public ScheduledMessage ToModel()
    {
        if (!TimeSpan.TryParse(Time, out var time)) throw new ArgumentException("时间格式必须为 HH:mm");
        return new ScheduledMessage
        {
            Id = Id ?? Guid.NewGuid(),
            Enabled = Enabled,
            TaskType = TaskType,
            Name = Name?.Trim() ?? "",
            ChatId = ChatId,
            ChatKind = ChatKind,
            ChatTitle = ChatTitle,
            TelegramTargets = TelegramTargets?.ToList() ?? [],
            Time = time,
            Period = Period,
            WeekDays = WeekDays?.Distinct().ToList() ?? [],
            Message = Message,
            DeliveryEmail = DeliveryEmail?.Trim() ?? "",
            TopCount = Math.Clamp(TopCount, 0, 10),
            ResearchWatchCount = ResearchWatchCount >= 15 ? 15 : 10,
            ConfirmationPeerId = ConfirmationPeerId,
            ConfirmationPeerKind = ConfirmationPeerKind?.Trim() ?? "",
            ConfirmationPeerTitle = ConfirmationPeerTitle?.Trim() ?? "",
            ConfirmationTelegramTargets = ConfirmationTelegramTargets?.ToList() ?? [],
            ConfirmationEmail = ConfirmationEmail?.Trim() ?? "",
            ConfirmationText = string.IsNullOrWhiteSpace(ConfirmationText)
                ? "签到完成：{群聊}，时间 {时间}"
                : ConfirmationText.Trim()
        };
    }
}

internal sealed record IntervalChatRuleInput(
    Guid? Id,
    bool Enabled,
    string Name,
    long SourceChatId,
    string SourceChatKind,
    string SourceChatTitle,
    long TargetChatId,
    string TargetChatKind,
    string TargetChatTitle,
    IReadOnlyList<TelegramDeliveryTarget>? Targets,
    int IntervalMinutes,
    int MinimumMessageCount,
    int SummaryLineCount)
{
    public IntervalChatRule ToModel() => new()
    {
        Id = Id ?? Guid.NewGuid(),
        Enabled = Enabled,
        Name = Name,
        SourceChatId = SourceChatId,
        SourceChatKind = SourceChatKind,
        SourceChatTitle = SourceChatTitle,
        TargetChatId = TargetChatId,
        TargetChatKind = TargetChatKind,
        TargetChatTitle = TargetChatTitle,
        Targets = Targets?.ToList() ?? [],
        IntervalMinutes = IntervalMinutes,
        MinimumMessageCount = MinimumMessageCount,
        SummaryLineCount = SummaryLineCount,
        WindowStartedAt = DateTimeOffset.Now,
        LastCheckedAt = DateTimeOffset.Now
    };
}

internal sealed class AccountRuntimeHostedService(AccountRuntimeManager manager, ILogger<AccountRuntimeHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Starting configured Telegram accounts");
        await manager.StartAutoAccountsAsync(stoppingToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Stopping Telegram account runtimes");
        await base.StopAsync(cancellationToken);
        await manager.DisposeAsync();
    }
}

internal static class SystemStart
{
    public static readonly DateTimeOffset StartedAt = DateTimeOffset.Now;
}

public partial class Program { }
