namespace TelegramConsole.Core;

/// <summary>Persist messages from one selected Telegram conversation and optionally forward new incoming messages.</summary>
public sealed class ConversationArchiveRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "新会话归档";
    public long SourceChatId { get; set; }
    public string SourceChatKind { get; set; } = "User";
    public string SourceChatTitle { get; set; } = "";
    public bool IncludeOutgoing { get; set; } = true;
    public bool ForwardIncomingMessages { get; set; }
    public long? TargetPeerId { get; set; }
    public string TargetPeerKind { get; set; } = "";
    public string TargetPeerTitle { get; set; } = "";
    public List<TelegramDeliveryTarget> Targets { get; set; } = [];
}

public sealed record ConversationArchiveRecord(
    long Id,
    Guid RuleId,
    DateTimeOffset OccurredAt,
    long ChatId,
    string ChatKind,
    string ChatTitle,
    int MessageId,
    string Sender,
    string Content,
    bool IsOutgoing,
    string MediaLabel,
    bool IsEdited,
    bool IsDeleted,
    string ForwardedFrom,
    string ForwardStatus);

public sealed record ConversationArchiveQuery(
    Guid? RuleId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? ToExclusive = null,
    string Keyword = "",
    int Limit = 300);
