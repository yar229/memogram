using Memogram.Configs;
using Microsoft.Extensions.Caching.Memory;

namespace Memogram.Services.Telegram;

public sealed class PendingMemo
{
    public required string Id { get; init; }
    public required long ChatId { get; init; }
    public required string Content { get; set; }
    public string? MediaGroupId { get; init; }
    public List<int> MessageIds { get; } = [];
    public List<string> FileIds { get; } = [];
    public int? PromptMessageId { get; set; }
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public bool Closed { get; set; }
}

public sealed class PendingMemoCache
{
    private const int DefaultLifetimeSeconds = 30;
    private const int TtlPaddingSeconds = 5;

    private readonly IMemoryCache _cache;
    private readonly TimeSpan _ttl;

    public PendingMemoCache(IMemoryCache cache, TelegramConfig config)
    {
        _cache = cache;

        var lifetimeSeconds = config.TemporaryMessage.LifetimeSeconds;
        if (lifetimeSeconds <= 0)
            lifetimeSeconds = DefaultLifetimeSeconds;

        _ttl = TimeSpan.FromSeconds(lifetimeSeconds + TtlPaddingSeconds);
    }

    public PendingMemo Create(long chatId, string content, string? mediaGroupId)
    {
        var memo = new PendingMemo
        {
            Id = Guid.NewGuid().ToString("N"),
            ChatId = chatId,
            Content = content,
            MediaGroupId = mediaGroupId,
        };

        Store(memo);
        return memo;
    }

    public bool TryGet(string id, out PendingMemo? memo)
    {
        return _cache.TryGetValue(Key(id), out memo);
    }

    public bool TryGetByMediaGroup(long chatId, string mediaGroupId, out PendingMemo? memo)
    {
        memo = null;
        return _cache.TryGetValue(GroupKey(chatId, mediaGroupId), out string? id)
            && id is not null
            && TryGet(id, out memo);
    }

    public bool TryGetByMessage(long chatId, int messageId, out PendingMemo? memo)
    {
        memo = null;
        return _cache.TryGetValue(MessageKey(chatId, messageId), out string? id)
            && id is not null
            && TryGet(id, out memo);
    }

    public void Store(PendingMemo memo)
    {
        _cache.Set(Key(memo.Id), memo, _ttl);

        if (!string.IsNullOrEmpty(memo.MediaGroupId))
            _cache.Set(GroupKey(memo.ChatId, memo.MediaGroupId), memo.Id, _ttl);

        foreach (var messageId in memo.MessageIds)
            _cache.Set(MessageKey(memo.ChatId, messageId), memo.Id, _ttl);
    }

    public void Remove(PendingMemo memo)
    {
        _cache.Remove(Key(memo.Id));

        if (!string.IsNullOrEmpty(memo.MediaGroupId))
            _cache.Remove(GroupKey(memo.ChatId, memo.MediaGroupId));

        foreach (var messageId in memo.MessageIds)
            _cache.Remove(MessageKey(memo.ChatId, messageId));
    }

    private static string Key(string id) => $"pending-memo:{id}";

    private static string GroupKey(long chatId, string mediaGroupId) => $"pending-memo-group:{chatId}:{mediaGroupId}";

    private static string MessageKey(long chatId, int messageId) => $"pending-memo-message:{chatId}:{messageId}";
}
