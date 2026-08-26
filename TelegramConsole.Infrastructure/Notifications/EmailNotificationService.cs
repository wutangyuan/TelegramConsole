using System.Net;
using System.Net.Mail;
using TelegramConsole.Core;

namespace TelegramConsole.Infrastructure;

public static class EmailNotificationService
{
    private static readonly char[] RecipientSeparators = [',', ';', '，', '；', '\r', '\n'];

    public static IReadOnlyList<string> ParseRecipients(string recipients)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (recipients ?? "").Split(
                     RecipientSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string address;
            try
            {
                address = new MailAddress(raw).Address;
            }
            catch (FormatException ex)
            {
                throw new ArgumentException($"无效的收件邮箱：{raw}", nameof(recipients), ex);
            }
            if (seen.Add(address)) result.Add(address);
        }
        if (result.Count > 50) throw new ArgumentException("单个任务最多支持 50 个收件邮箱", nameof(recipients));
        return result;
    }

    public static string NormalizeRecipients(string recipients) =>
        string.Join("; ", ParseRecipients(recipients));

    public static async Task SendAsync(
        EmailSettings settings,
        string recipients,
        string subject,
        string body,
        string? htmlBody = null)
    {
        if (string.IsNullOrWhiteSpace(settings.SmtpHost))
            throw new InvalidOperationException("尚未配置 SMTP 服务器");
        if (string.IsNullOrWhiteSpace(settings.FromAddress))
            throw new InvalidOperationException("尚未配置发件人邮箱");
        var recipientList = ParseRecipients(recipients);
        if (recipientList.Count == 0) throw new InvalidOperationException("尚未填写收件邮箱");

        using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort)
        {
            EnableSsl = settings.EnableSsl,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(settings.UserName, settings.Password)
        };
        var failures = new List<string>();
        foreach (var recipient in recipientList)
        {
            try
            {
                using var message = new MailMessage(
                    settings.FromAddress,
                    recipient,
                    subject,
                    string.IsNullOrWhiteSpace(htmlBody) ? body : htmlBody)
                {
                    IsBodyHtml = !string.IsNullOrWhiteSpace(htmlBody)
                };
                await client.SendMailAsync(message);
            }
            catch (Exception ex) when (ex is SmtpException or FormatException)
            {
                failures.Add($"{recipient}：{ex.Message}");
            }
        }
        if (failures.Count > 0)
            throw new InvalidOperationException($"部分收件人投递失败：{string.Join("；", failures)}");
    }
}
