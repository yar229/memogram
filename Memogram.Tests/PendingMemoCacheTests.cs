using Memogram.Configs;
using Memogram.Services.Telegram;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Memogram.Tests;

public class PendingMemoCacheTests
{
    private static TelegramConfig TgConfig() => new()
    {
        BotToken = "123:token",
        SearchReplyMessagesTrim = 200,
        DoReplyToMessage = false,
        Reactions = new TelegramConfig.ReactionsConfig(),
    };

    [Fact]
    public void PendingMemoCache_StoreAndGetByMessage_ReturnsSameDraft()
    {
        var cache = new PendingMemoCache(new MemoryCache(new MemoryCacheOptions()), TgConfig());
        var draft = cache.Create(100, "hello", null);
        draft.MessageIds.Add(5);
        cache.Store(draft);

        Assert.True(cache.TryGet(draft.Id, out var byId));
        Assert.Same(draft, byId);

        Assert.True(cache.TryGetByMessage(100, 5, out var byMessage));
        Assert.Same(draft, byMessage);
    }

    [Fact]
    public void PendingMemoCache_StoreAndGetByMediaGroup_ReturnsSameDraft()
    {
        var cache = new PendingMemoCache(new MemoryCache(new MemoryCacheOptions()), TgConfig());
        var draft = cache.Create(100, "hello", "group-1");
        draft.MessageIds.Add(5);
        cache.Store(draft);

        Assert.True(cache.TryGetByMediaGroup(100, "group-1", out var byGroup));
        Assert.Same(draft, byGroup);

        Assert.False(cache.TryGetByMediaGroup(200, "group-1", out _));
    }

    [Fact]
    public void PendingMemoCache_Remove_ClearsAllIndexes()
    {
        var cache = new PendingMemoCache(new MemoryCache(new MemoryCacheOptions()), TgConfig());
        var draft = cache.Create(100, "hello", "group-1");
        draft.MessageIds.Add(5);
        cache.Store(draft);

        cache.Remove(draft);

        Assert.False(cache.TryGet(draft.Id, out _));
        Assert.False(cache.TryGetByMessage(100, 5, out _));
        Assert.False(cache.TryGetByMediaGroup(100, "group-1", out _));
    }
}
