using System.Globalization;
using Microsoft.Data.Sqlite;
using TelegramConsole.Core;

namespace TelegramConsole.Infrastructure;

/// <summary>Durable, account-isolated storage for explicitly selected conversations.</summary>
public sealed class ConversationArchiveStore
{
    private readonly string _databasePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public ConversationArchiveStore(ISettingsStore store) =>
        _databasePath = Path.Combine(store.DataDirectory, "conversation-archive.db");

    public async Task<bool> UpsertAsync(long accountId, Guid ruleId, ChatLine line, string initialForwardStatus = "")
    {
        if (accountId == 0 || line.MessageId == 0) return false;
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var connection = OpenConnection();
            await using var transaction = connection.BeginTransaction();
            await using var existsCommand = connection.CreateCommand();
            existsCommand.Transaction = transaction;
            existsCommand.CommandText = """
                SELECT 1 FROM conversation_archive
                WHERE account_id=$account AND chat_id=$chat AND chat_kind=$kind AND message_id=$message;
                """;
            existsCommand.Parameters.AddWithValue("$account", accountId);
            existsCommand.Parameters.AddWithValue("$chat", line.ChatId);
            existsCommand.Parameters.AddWithValue("$kind", line.ChatKind);
            existsCommand.Parameters.AddWithValue("$message", line.MessageId);
            var inserted = await existsCommand.ExecuteScalarAsync() is null;

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO conversation_archive(
                    account_id, rule_id, occurred_at, chat_id, chat_kind, chat_title, message_id,
                    sender, content, is_outgoing, media_label, is_edited, is_deleted,
                    forwarded_from, forward_status, archived_at)
                VALUES($account, $rule, $occurred, $chat, $kind, $title, $message,
                       $sender, $content, $outgoing, $media, $edited, $deleted,
                       $forwarded, $status, $archived)
                ON CONFLICT(account_id, chat_id, chat_kind, message_id) DO UPDATE SET
                    rule_id=excluded.rule_id, occurred_at=excluded.occurred_at,
                    chat_title=excluded.chat_title, sender=excluded.sender, content=excluded.content,
                    is_outgoing=excluded.is_outgoing, media_label=excluded.media_label,
                    is_edited=excluded.is_edited, is_deleted=excluded.is_deleted,
                    forwarded_from=excluded.forwarded_from;
                """;
            command.Parameters.AddWithValue("$account", accountId);
            command.Parameters.AddWithValue("$rule", ruleId.ToString("D"));
            command.Parameters.AddWithValue("$occurred", new DateTimeOffset(line.Time).ToUniversalTime().ToString("O"));
            command.Parameters.AddWithValue("$chat", line.ChatId);
            command.Parameters.AddWithValue("$kind", line.ChatKind);
            command.Parameters.AddWithValue("$title", line.Chat);
            command.Parameters.AddWithValue("$message", line.MessageId);
            command.Parameters.AddWithValue("$sender", line.Sender);
            command.Parameters.AddWithValue("$content", line.Text ?? "");
            command.Parameters.AddWithValue("$outgoing", line.IsOutgoing ? 1 : 0);
            command.Parameters.AddWithValue("$media", line.MediaLabel ?? "");
            command.Parameters.AddWithValue("$edited", line.IsEdited ? 1 : 0);
            command.Parameters.AddWithValue("$deleted", line.IsDeleted ? 1 : 0);
            command.Parameters.AddWithValue("$forwarded", line.ForwardedFrom ?? "");
            command.Parameters.AddWithValue("$status", initialForwardStatus);
            command.Parameters.AddWithValue("$archived", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            return inserted;
        }
        finally { _gate.Release(); }
    }

    public async Task SetForwardStatusAsync(long accountId, long chatId, string chatKind, int messageId, string status)
    {
        await EnsureInitializedAsync();
        await using var connection = OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE conversation_archive SET forward_status=$status
            WHERE account_id=$account AND chat_id=$chat AND chat_kind=$kind AND message_id=$message;
            """;
        command.Parameters.AddWithValue("$status", status.Length <= 300 ? status : status[..300]);
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$chat", chatId);
        command.Parameters.AddWithValue("$kind", chatKind);
        command.Parameters.AddWithValue("$message", messageId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task MarkDeletedAsync(long accountId, MessageDeletion deletion)
    {
        if (accountId == 0 || deletion.MessageIds.Count == 0) return;
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var connection = OpenConnection();
            await using var transaction = connection.BeginTransaction();
            foreach (var item in deletion.Messages)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE conversation_archive
                    SET is_deleted=1, content=CASE WHEN $content='' THEN content ELSE $content END
                    WHERE account_id=$account AND chat_id=$chat AND chat_kind=$kind AND message_id=$message;
                    """;
                command.Parameters.AddWithValue("$content", item.Text ?? "");
                command.Parameters.AddWithValue("$account", accountId);
                command.Parameters.AddWithValue("$chat", deletion.ChatId);
                command.Parameters.AddWithValue("$kind", deletion.ChatKind);
                command.Parameters.AddWithValue("$message", item.MessageId);
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ConversationArchiveRecord>> QueryAsync(long accountId, ConversationArchiveQuery query)
    {
        if (accountId == 0) return [];
        await EnsureInitializedAsync();
        await using var connection = OpenConnection();
        await using var command = connection.CreateCommand();
        var conditions = new List<string> { "account_id=$account" };
        command.Parameters.AddWithValue("$account", accountId);
        if (query.RuleId is Guid ruleId)
        {
            conditions.Add("rule_id=$rule");
            command.Parameters.AddWithValue("$rule", ruleId.ToString("D"));
        }
        if (query.From is DateTimeOffset from)
        {
            conditions.Add("occurred_at >= $from");
            command.Parameters.AddWithValue("$from", from.ToUniversalTime().ToString("O"));
        }
        if (query.ToExclusive is DateTimeOffset to)
        {
            conditions.Add("occurred_at < $to");
            command.Parameters.AddWithValue("$to", to.ToUniversalTime().ToString("O"));
        }
        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            conditions.Add("(chat_title LIKE $keyword OR sender LIKE $keyword OR content LIKE $keyword OR media_label LIKE $keyword)");
            command.Parameters.AddWithValue("$keyword", $"%{query.Keyword.Trim()}%");
        }
        command.CommandText = $"""
            SELECT id, rule_id, occurred_at, chat_id, chat_kind, chat_title, message_id,
                   sender, content, is_outgoing, media_label, is_edited, is_deleted,
                   forwarded_from, forward_status
            FROM conversation_archive
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY occurred_at DESC, id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 2000));
        var result = new List<ConversationArchiveRecord>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result.Add(new ConversationArchiveRecord(
                reader.GetInt64(0), Guid.Parse(reader.GetString(1)),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetInt64(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6),
                reader.GetString(7), reader.GetString(8), reader.GetInt32(9) != 0,
                reader.GetString(10), reader.GetInt32(11) != 0, reader.GetInt32(12) != 0,
                reader.GetString(13), reader.GetString(14)));
        return result;
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        await _gate.WaitAsync();
        try
        {
            if (_initialized) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            await using var connection = OpenConnection();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS conversation_archive(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    account_id INTEGER NOT NULL,
                    rule_id TEXT NOT NULL,
                    occurred_at TEXT NOT NULL,
                    chat_id INTEGER NOT NULL,
                    chat_kind TEXT NOT NULL,
                    chat_title TEXT NOT NULL,
                    message_id INTEGER NOT NULL,
                    sender TEXT NOT NULL,
                    content TEXT NOT NULL,
                    is_outgoing INTEGER NOT NULL,
                    media_label TEXT NOT NULL,
                    is_edited INTEGER NOT NULL,
                    is_deleted INTEGER NOT NULL,
                    forwarded_from TEXT NOT NULL,
                    forward_status TEXT NOT NULL,
                    archived_at TEXT NOT NULL);
                CREATE UNIQUE INDEX IF NOT EXISTS ux_conversation_archive_message
                    ON conversation_archive(account_id, chat_id, chat_kind, message_id);
                CREATE INDEX IF NOT EXISTS ix_conversation_archive_account_time
                    ON conversation_archive(account_id, occurred_at DESC);
                CREATE INDEX IF NOT EXISTS ix_conversation_archive_rule_time
                    ON conversation_archive(account_id, rule_id, occurred_at DESC);
                """;
            await command.ExecuteNonQueryAsync();
            _initialized = true;
        }
        finally { _gate.Release(); }
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString());
        connection.Open();
        return connection;
    }
}
