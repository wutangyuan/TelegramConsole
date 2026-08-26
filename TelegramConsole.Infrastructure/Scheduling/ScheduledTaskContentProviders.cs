using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TelegramConsole.Core;

namespace TelegramConsole.Infrastructure;

internal sealed record ScheduledTaskContent(
    string Subject,
    string Text,
    string Detail = "",
    bool Skipped = false,
    bool UsedLatestAvailable = false,
    bool IsPremarket = false,
    bool IsIntraday = false,
    string TelegramHtml = "",
    string EmailHtml = "");

internal interface IScheduledTaskContentProvider
{
    ScheduledTaskType TaskType { get; }
    Task<ScheduledTaskContent> GenerateAsync(
        ScheduledMessage task,
        DateOnly sessionDate,
        bool allowLatestAvailable,
        CancellationToken cancellationToken);
}

internal sealed class StaticMessageContentProvider : IScheduledTaskContentProvider
{
    public ScheduledTaskType TaskType => ScheduledTaskType.StaticMessage;

    public Task<ScheduledTaskContent> GenerateAsync(
        ScheduledMessage task,
        DateOnly sessionDate,
        bool allowLatestAvailable,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(task.Message))
            throw new InvalidOperationException("固定消息内容不能为空");
        var subject = string.IsNullOrWhiteSpace(task.Name) ? "Telegram 定时消息" : task.Name.Trim();
        return Task.FromResult(new ScheduledTaskContent(subject, task.Message.Trim()));
    }
}

internal sealed class AShareMarketContentProvider : IScheduledTaskContentProvider
{
    private readonly string _mode;
    private readonly IAppLogger _logger;

    public AShareMarketContentProvider(ScheduledTaskType taskType, string mode, IAppLogger logger)
    {
        TaskType = taskType;
        _mode = mode;
        _logger = logger;
    }

    public ScheduledTaskType TaskType { get; }

    public async Task<ScheduledTaskContent> GenerateAsync(
        ScheduledMessage task,
        DateOnly sessionDate,
        bool allowLatestAvailable,
        CancellationToken cancellationToken)
    {
        var scriptPath = ResolveScriptPath();
        var python = Environment.GetEnvironmentVariable("TELEGRAMCONSOLE_PYTHON");
        if (string.IsNullOrWhiteSpace(python))
            python = OperatingSystem.IsWindows() ? "python" : "python3";

        var startInfo = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add(_mode);
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add("json");
        if (_mode == "open")
        {
            startInfo.ArgumentList.Add("--premarket-date");
            startInfo.ArgumentList.Add(sessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--intraday-if-open");
        }
        else if (!allowLatestAvailable)
        {
            startInfo.ArgumentList.Add("--date");
            startInfo.ArgumentList.Add(sessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        startInfo.ArgumentList.Add("--top");
        startInfo.ArgumentList.Add(Math.Clamp(task.TopCount, 0, 10).ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--research-top");
        startInfo.ArgumentList.Add((_mode == "open"
            ? task.ResearchWatchCount >= 15 ? 15 : 10
            : Math.Clamp(task.TopCount, 0, 10)).ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--timeout");
        startInfo.ArgumentList.Add("15");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 A 股行情任务进程");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("A 股行情任务执行超过 120 秒");
        }

        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode == 3)
        {
            var reason = ReadErrorMessage(output) ?? "行情源没有返回当前交易日数据，可能是休市日";
            return new ScheduledTaskContent("A股行情任务已跳过", "", reason, Skipped: true);
        }
        if (process.ExitCode != 0)
        {
            var reason = ReadErrorMessage(output) ?? (string.IsNullOrWhiteSpace(error) ? $"退出码 {process.ExitCode}" : error.Trim());
            throw new InvalidOperationException($"A 股行情生成失败：{reason}");
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (!root.GetProperty("ok").GetBoolean())
                throw new InvalidOperationException(ReadErrorMessage(output) ?? "行情生成器返回失败");
            var schema = root.GetProperty("schema_version").GetString() ?? "";
            if (!schema.StartsWith("1.", StringComparison.Ordinal))
                throw new InvalidOperationException($"不支持的行情数据版本：{schema}");
            var text = root.TryGetProperty("rendered_text", out var renderedText) &&
                       renderedText.ValueKind == JsonValueKind.String &&
                       !string.IsNullOrWhiteSpace(renderedText.GetString())
                ? renderedText.GetString()!
                : RenderText(root);
            var telegramHtml = root.TryGetProperty("rendered_telegram_html", out var renderedTelegramHtml) &&
                               renderedTelegramHtml.ValueKind == JsonValueKind.String
                ? renderedTelegramHtml.GetString() ?? ""
                : "";
            var emailHtml = root.TryGetProperty("rendered_html", out var renderedHtml) &&
                            renderedHtml.ValueKind == JsonValueKind.String
                ? renderedHtml.GetString() ?? ""
                : "";
            var isPremarket = root.TryGetProperty("analysis_type", out var analysisType) &&
                               string.Equals(analysisType.GetString(), "premarket", StringComparison.OrdinalIgnoreCase);
            var isIntraday = root.TryGetProperty("analysis_type", out analysisType) &&
                             string.Equals(analysisType.GetString(), "intraday", StringComparison.OrdinalIgnoreCase);
            var label = isPremarket ? "盘前" : isIntraday ? "盘中" : _mode == "open" ? "开盘" : "收盘";
            var sourceDate = root.GetProperty("session_date").GetString() ?? sessionDate.ToString("yyyy-MM-dd");
            var reportDate = root.TryGetProperty("report_date", out var reportDateElement)
                ? reportDateElement.GetString() ?? sourceDate
                : sourceDate;
            var status = root.GetProperty("data_status").GetString() ?? "";
            var latestAvailable = string.Equals(status, "latest_available", StringComparison.OrdinalIgnoreCase);
            var statusText = latestAvailable ? "最近可用行情" : "当日行情";
            var snapshotAt = root.TryGetProperty("as_of", out var asOfElement) ? asOfElement.GetString() ?? "" : "";
            var executionNote = root.TryGetProperty("execution_note", out var noteElement) && noteElement.ValueKind == JsonValueKind.String
                ? noteElement.GetString() ?? ""
                : "";
            _logger.Info("ScheduledTask", $"A股{label}数据生成完成：报告日 {reportDate}，行情基准日 {sourceDate}，状态 {status}");
            return new ScheduledTaskContent(
                isPremarket
                    ? $"A股每日盘前分析 · {reportDate}"
                    : isIntraday
                        ? $"A股盘中分析 · {reportDate}"
                    : $"A股每日{label}简报 · {sourceDate}{(latestAvailable ? " · 最近可用行情" : "")}",
                text,
                !string.IsNullOrWhiteSpace(executionNote)
                    ? $"{executionNote} 行情时点 {snapshotAt}"
                    : isPremarket ? $"报告日 {reportDate}，基于 {sourceDate} 收盘及最新隔夜数据" : $"交易日 {sourceDate}，{statusText}",
                UsedLatestAvailable: latestAvailable,
                IsPremarket: isPremarket,
                IsIntraday: isIntraday,
                TelegramHtml: telegramHtml,
                EmailHtml: emailHtml);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("A 股行情生成器返回了无效 JSON", ex);
        }
    }

    private static string ResolveScriptPath()
    {
        var configured = Environment.GetEnvironmentVariable("TELEGRAMCONSOLE_A_SHARE_SCRIPT");
        var path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppContext.BaseDirectory, "Skills", "a-share-open-close", "a_share_daily.py")
            : Path.GetFullPath(configured);
        if (!File.Exists(path)) throw new FileNotFoundException("未找到 A 股开收盘 skill 脚本", path);
        return path;
    }

    private static string? ReadErrorMessage(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("error", out var error) &&
                   error.TryGetProperty("message", out var message)
                ? message.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    private string RenderText(JsonElement report)
    {
        var isOpen = _mode == "open";
        var label = isOpen ? "开盘" : "收盘";
        var date = report.GetProperty("session_date").GetString() ?? "--";
        var snapshot = report.GetProperty(isOpen ? "snapshot_at" : "as_of").GetString() ?? "--";
        var dataStatus = report.GetProperty("data_status").GetString() == "current_session" ? "当日行情" : "最近可用行情";
        var builder = new StringBuilder()
            .Append("A股每日").Append(label).Append("简报 | ").AppendLine(date)
            .Append(isOpen ? "开盘快照：" : "数据时点：").Append(snapshot).Append("（").Append(dataStatus).AppendLine("）")
            .AppendLine()
            .AppendLine("主要指数");

        foreach (var item in report.GetProperty("indices").EnumerateArray())
            builder.Append("• ").Append(item.GetProperty("name").GetString())
                .Append("：").Append(Number(item, "value"))
                .Append("（").Append(Percent(item, "change_pct")).AppendLine("）");

        var breadth = report.GetProperty("breadth");
        builder.AppendLine().AppendLine("市场宽度")
            .Append("• 上涨 ").Append(Int(breadth, "advancing"))
            .Append(" / 下跌 ").Append(Int(breadth, "declining"))
            .Append(" / 平盘 ").Append(Int(breadth, "unchanged"))
            .Append("，涨跌比 ").Append(Number(breadth, "advance_decline_ratio")).AppendLine()
            .Append("• 涨幅≥5% ").Append(Int(breadth, "up_5_pct_or_more"))
            .Append(" 家，跌幅≤-5% ").Append(Int(breadth, "down_5_pct_or_more")).AppendLine(" 家");

        if (report.TryGetProperty("turnover", out var turnover) && turnover.ValueKind == JsonValueKind.Object)
            builder.Append("• 沪深 A 股成交额约 ").Append(Number(turnover, "amount_trillion_cny", 3)).AppendLine(" 万亿元");

        builder.AppendLine().Append("领涨：").AppendLine(Movers(report.GetProperty("leaders")))
            .Append("领跌：").AppendLine(Movers(report.GetProperty("laggards")))
            .AppendLine().AppendLine("数据源：腾讯行情 / 新浪行情")
            .Append("行情仅供信息参考，不构成投资建议。");
        return builder.ToString();
    }

    private static string Movers(JsonElement items) => string.Join("；", items.EnumerateArray().Select(item =>
        $"{item.GetProperty("name").GetString()} {Percent(item, "change_pct")}"));

    private static string Number(JsonElement element, string property, int digits = 2)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number))
            return "--";
        return number.ToString($"N{digits}", CultureInfo.GetCultureInfo("zh-CN"));
    }

    private static string Percent(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number))
            return "--";
        return $"{number:+0.00;-0.00;0.00}%";
    }

    private static int Int(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;
}
