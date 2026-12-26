using Microsoft.Data.Sqlite;
using TelegramConsole.Core;

namespace TelegramConsole.Infrastructure;

public sealed class MessageIndexStore
{
    private const string UpsertSql = """
        INSERT INTO message_index(account_id, chat_id, chat_kind, chat_title, message_id,
                                  occurred_at, sender, content, is_outgoing, topic_id)
        VALUES($account, $chat, $kind, $title, $message, $at, $sender, $content, $outgoing, $topic)
        ON CONFLICT(account_id, chat_id, message_id) DO UPDATE SET
            chat_kind=excluded.chat_kind, chat_title=excluded.chat_title,
            occurred_at=excluded.occurred_at, sender=excluded.sender,
            content=excluded.content, is_outgoing=excluded.is_outgoing,
            topic_id=excluded.topic_id, indexed_at=CURRENT_TIMESTAMP
        WHERE message_index.chat_kind IS NOT excluded.chat_kind
           OR message_index.chat_title IS NOT excluded.chat_title
           OR message_index.occurred_at IS NOT excluded.occurred_at
           OR message_index.sender IS NOT excluded.sender
           OR message_index.content IS NOT excluded.content
           OR message_index.is_outgoing IS NOT excluded.is_outgoing
           OR message_index.topic_id IS NOT excluded.topic_id;
        """;

    private const string InsertIgnoreSql = """
        INSERT INTO message_index(account_id, chat_id, chat_kind, chat_title, message_id,
                                  occurred_at, sender, content, is_outgoing, topic_id)
        VALUES($account, $chat, $kind, $title, $message, $at, $sender, $content, $outgoing, $topic)
        ON CONFLICT(account_id, chat_id, message_id) DO NOTHING;
        """;

    private readonly string _databasePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public MessageIndexStore(ISettingsStore store) =>
        _databasePath = Path.Combine(store.DataDirectory, "messages.db");

    public string DatabasePath => _databasePath;

    public async Task IndexAsync(
        long accountId,
        IEnumerable<MessageSearchResult> messages,
        bool updateExisting = true)
    {
        if (accountId == 0) return;
        await EnsureInitializedAsync();
        await _gate.WaitAsync();
        try
        {
            await using var connection = OpenConnection();
            await using var transaction = connection.BeginTransaction();
            foreach (var item in messages.Where(x => x.MessageId != 0))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = updateExisting ? UpsertSql : InsertIgnoreSql;
                command.Parameters.AddWithValue("$account", accountId);
                command.Parameters.AddWithValue("$chat", item.ChatId);
                command.Parameters.AddWithValue("$kind", item.ChatKind);
                command.Parameters.AddWithValue("$title", item.ChatTitle);
                command.Parameters.AddWithValue("$message", item.MessageId);
                command.Parameters.AddWithValue("$at", item.Time.ToUniversalTime().ToString("O"));
                command.Parameters.AddWithValue("$sender", item.Sender);
                command.Parameters.AddWithValue("$content", item.Text);
                command.Parameters.AddWithValue("$outgoing", item.IsOutgoing ? 1 : 0);
                command.Parameters.AddWithValue("$topic", (object?)item.TopicId ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<MessageSearchResult>> SearchAsync(
        long accountId, string query, DialogItem? dialog, int limit)
    {
        await EnsureInitializedAsync();
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => $"\"{x.Replace("\"", "\"\"")}\"");
        var match = string.Join(" AND ", terms);
        if (match.Length == 0) return [];
        await using var connection = OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT chat_id, chat_kind, chat_title, message_id, occurred_at, sender, content,
                   is_outgoing, topic_id
            FROM (
                SELECT m.chat_id, m.chat_kind, m.chat_title, m.message_id, m.occurred_at,
                       m.sender, m.content, m.is_outgoing, m.topic_id
                FROM message_index AS m
                JOIN message_index_fts AS f ON f.rowid=m.id
                WHERE m.account_id=$account AND message_index_fts MATCH $query
                  AND ($chat=0 OR m.chat_id=$chat)
                UNION
                SELECT m.chat_id, m.chat_kind, m.chat_title, m.message_id, m.occurred_at,
                       m.sender, m.content, m.is_outgoing, m.topic_id
                FROM message_index AS m
                WHERE m.account_id=$account AND ($chat=0 OR m.chat_id=$chat)
                  AND (m.content LIKE $like ESCAPE '\' OR m.sender LIKE $like ESCAPE '\'
                       OR m.chat_title LIKE $like ESCAPE '\')
            )
            ORDER BY occurred_at DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$query", match);
        command.Parameters.AddWithValue("$like", $"%{EscapeLike(query)}%");
        command.Parameters.AddWithValue("$chat", dialog?.Id ?? 0);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var result = new List<MessageSearchResult>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result.Add(new(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                DateTimeOffset.Parse(reader.GetString(4)).LocalDateTime, reader.GetString(5), reader.GetString(6),
                reader.GetInt32(7) != 0, reader.IsDBNull(8) ? null : reader.GetInt32(8), "本地索引"));
        return result;
    }

    public async Task<MessageIndexStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync();
        await using var connection = OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), MIN(occurred_at), MAX(occurred_at)
            FROM message_index;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        long count = 0;
        string? first = null;
        string? last = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            count = reader.GetInt64(0);
            first = reader.IsDBNull(1) ? null : reader.GetString(1);
            last = reader.IsDBNull(2) ? null : reader.GetString(2);
        }
        var fileBytes = File.Exists(_databasePath) ? new FileInfo(_databasePath).Length : 0;
        return new MessageIndexStats(count, first, last, fileBytes);
    }

    public async Task<MessageIndexCleanupResult> CleanupAsync(
        int retentionDays,
        int maxRowsPerAccount,
        int batchSize = 2000,
        CancellationToken cancellationToken = default)
    {
        if (retentionDays <= 0 || batchSize <= 0)
            return new MessageIndexCleanupResult(0, 0, 0);

        await EnsureInitializedAsync();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToString("O");
        var batch = Math.Clamp(batchSize, 100, 10000);
        var expiredDeleted = 0L;
        var capDeleted = 0L;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = OpenConnection();
                await using var transaction = connection.BeginTransaction();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    DELETE FROM message_index
                    WHERE id IN (
                        SELECT id FROM message_index
                        WHERE occurred_at < $cutoff
                        ORDER BY occurred_at
                        LIMIT $batch
                    );
                    """;
                command.Parameters.AddWithValue("$cutoff", cutoff);
                command.Parameters.AddWithValue("$batch", batch);
                var affected = await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                expiredDeleted += affected;
                if (affected < batch) break;
            }
            finally { _gate.Release(); }
        }

        if (maxRowsPerAccount > 0)
        {
            var accountIds = new List<long>();
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = OpenConnection();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT DISTINCT account_id FROM message_index;";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) accountIds.Add(reader.GetInt64(0));
            }
            finally { _gate.Release(); }

            foreach (var accountId in accountIds)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await _gate.WaitAsync(cancellationToken);
                    try
                    {
                        await using var connection = OpenConnection();
                        await using var countCommand = connection.CreateCommand();
                        countCommand.CommandText =
                            "SELECT COUNT(*) FROM message_index WHERE account_id=$account;";
                        countCommand.Parameters.AddWithValue("$account", accountId);
                        var count = Convert.ToInt64(await countCommand.ExecuteScalarAsync(cancellationToken));
                        if (count <= maxRowsPerAccount) break;

                        await using var transaction = connection.BeginTransaction();
                        await using var deleteCommand = connection.CreateCommand();
                        deleteCommand.Transaction = transaction;
                        deleteCommand.CommandText = """
                            DELETE FROM message_index
                            WHERE id IN (
                                SELECT id FROM message_index
                                WHERE account_id=$account
                                ORDER BY occurred_at ASC
                                LIMIT $batch
                            );
                            """;
                        deleteCommand.Parameters.AddWithValue("$account", accountId);
                        deleteCommand.Parameters.AddWithValue("$batch", batch);
                        var affected = await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        capDeleted += affected;
                        if (affected == 0) break;
                    }
                    finally { _gate.Release(); }
                }
            }
        }

        var stats = await GetStatsAsync(cancellationToken);
        return new MessageIndexCleanupResult(expiredDeleted, capDeleted, stats.RowCount);
    }

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\")
        .Replace("%", "\\%")
        .Replace("_", "\\_");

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
                PRAGMA busy_timeout=5000;
                CREATE TABLE IF NOT EXISTS message_index(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    account_id INTEGER NOT NULL, chat_id INTEGER NOT NULL, chat_kind TEXT NOT NULL,
                    chat_title TEXT NOT NULL, message_id INTEGER NOT NULL, occurred_at TEXT NOT NULL,
                    sender TEXT NOT NULL, content TEXT NOT NULL, is_outgoing INTEGER NOT NULL,
                    topic_id INTEGER NULL,
                    indexed_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
                """;
            await command.ExecuteNonQueryAsync();

            command.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('message_index') WHERE name='indexed_at';";
            var hasIndexedAt = Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
            if (!hasIndexedAt)
            {
                // SQLite rejects non-constant defaults (e.g. CURRENT_TIMESTAMP) in ADD COLUMN.
                command.CommandText =
                    "ALTER TABLE message_index ADD COLUMN indexed_at TEXT NOT NULL DEFAULT '';";
                await command.ExecuteNonQueryAsync();
            }

            command.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS ux_message_index_identity
                    ON message_index(account_id, chat_id, message_id);
                CREATE INDEX IF NOT EXISTS ix_message_index_occurred_at
                    ON message_index(occurred_at);
                CREATE INDEX IF NOT EXISTS ix_message_index_account_occurred_at
                    ON message_index(account_id, occurred_at);
                CREATE VIRTUAL TABLE IF NOT EXISTS message_index_fts USING fts5(
                    chat_title, sender, content, content='message_index', content_rowid='id',
                    tokenize='unicode61', detail=none);
                CREATE TRIGGER IF NOT EXISTS message_index_ai AFTER INSERT ON message_index BEGIN
                    INSERT INTO message_index_fts(rowid, chat_title, sender, content)
                    VALUES(new.id, new.chat_title, new.sender, new.content);
                END;
                CREATE TRIGGER IF NOT EXISTS message_index_ad AFTER DELETE ON message_index BEGIN
                    INSERT INTO message_index_fts(message_index_fts, rowid, chat_title, sender, content)
                    VALUES('delete', old.id, old.chat_title, old.sender, old.content);
                END;
                CREATE TRIGGER IF NOT EXISTS message_index_au AFTER UPDATE ON message_index BEGIN
                    INSERT INTO message_index_fts(message_index_fts, rowid, chat_title, sender, content)
                    VALUES('delete', old.id, old.chat_title, old.sender, old.content);
                    INSERT INTO message_index_fts(rowid, chat_title, sender, content)
                    VALUES(new.id, new.chat_title, new.sender, new.content);
                END;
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
