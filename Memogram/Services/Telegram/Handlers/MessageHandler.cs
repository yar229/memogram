using Memogram.Clients.Memos.Models;
using Memogram.Clients.Telegram;
using Memogram.Configs;
using Memogram.Services.Memos;
using Memogram.Services.MimeTypeDetectors;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Memogram.Services.Telegram.Handlers;

public class MessageHandler(IMyTelegramBotClient _tgBotClient, MemogramService _memoService,
    TelegramConfig _config,
    IMimeTypeDetector _mimeTypeDetector,
    MemoLinkCache _linkCache,
    PendingMemoCache _pendingCache,
    ILogger<MessageHandler> _logger)
{
    public async Task HandleMessageCreateAsync(Message message, string memoAccessToken, CancellationToken ct)
    {
        var chatId = message.Chat.Id;

        string content = _memoService.PrepareMessageContent(message);

        bool hasAttachment = message.Document is not null
            || message.Photo?.Length > 0
            || message.Voice is not null
            || message.Video is not null;

        if (string.IsNullOrEmpty(content) && !hasAttachment)
        {
            await _tgBotClient.SendMessage(chatId, "Please input memo content", cancellationToken: ct);
            return;
        }

        if (_config.TemporaryMessage.Enabled)
        {
            await CreateSavePromptAsync(message, content, ct);
            return;
        }

        await SaveMessageAsync(message, content, memoAccessToken, ct);
    }

    private async Task SaveMessageAsync(Message message, string content, string memoAccessToken, CancellationToken ct)
    {
        var chatId = message.Chat.Id;

        Memo memo;
        try
        {
            memo = await _memoService.HandleMemoCreation(memoAccessToken, message.MediaGroupId, content, ct);
            _logger.LogInformation("Memo {MemoName} created from message (chat {ChatId}, message {MessageId})", memo.Name, chatId, message.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create memo from message (chat {ChatId}, message {MessageId})", chatId, message.Id);
            await _tgBotClient.SendMessage(chatId, "Failed to create memo", cancellationToken: ct);
            return;
        }

        await SaveAttachmentsAsync(memoAccessToken, chatId, memo, GetFileIds(message), ct);

        await SendMessageSaved(message, chatId, memo.Name, BuildSavedMessage(memo), ct);

        _linkCache.Record(message.Chat.Id, message.Id, memo.Name);
    }

    private async Task CreateSavePromptAsync(Message message, string content, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        PendingMemo? pending = null;

        if (!string.IsNullOrEmpty(message.MediaGroupId))
            _pendingCache.TryGetByMediaGroup(chatId, message.MediaGroupId, out pending);

        if (pending is not null)
        {
            await pending.Gate.WaitAsync(ct);
            try
            {
                if (pending.Closed)
                    return;

                if (!string.IsNullOrEmpty(content))
                    pending.Content = content;

                if (!pending.MessageIds.Contains(message.Id))
                    pending.MessageIds.Add(message.Id);

                foreach (var fileId in GetFileIds(message))
                {
                    if (!pending.FileIds.Contains(fileId))
                        pending.FileIds.Add(fileId);
                }

                _pendingCache.Store(pending);
            }
            finally
            {
                pending.Gate.Release();
            }
            return;
        }

        pending = _pendingCache.Create(chatId, content, message.MediaGroupId);
        pending.MessageIds.Add(message.Id);
        pending.FileIds.AddRange(GetFileIds(message));

        try
        {
            var sent = await _tgBotClient.SendMessage(
                chatId,
                "Save this message to Memogram?",
                disableNotification: true,
                replyParameters: new ReplyParameters { MessageId = message.MessageId },
                replyMarkup: CallbackQueryHandler.BuildSaveKeyboard(pending.Id, _config.TemporaryMessage.ButtonText),
                cancellationToken: ct);

            pending.PromptMessageId = sent.MessageId;
            _pendingCache.Store(pending);
            SchedulePromptDeletion(pending);
        }
        catch
        {
            await pending.Gate.WaitAsync(CancellationToken.None);
            try
            {
                pending.Closed = true;
                _pendingCache.Remove(pending);
            }
            finally
            {
                pending.Gate.Release();
            }
            throw;
        }
    }

    public async Task<Memo> SavePendingMemoAsync(PendingMemo pending, string memoAccessToken, CancellationToken ct)
    {
        var memo = await _memoService.HandleMemoCreation(memoAccessToken, null, pending.Content, ct);
        _logger.LogInformation("Memo {MemoName} created from save prompt (chat {ChatId})", memo.Name, pending.ChatId);

        await SaveAttachmentsAsync(memoAccessToken, pending.ChatId, memo, pending.FileIds, ct);

        foreach (var messageId in pending.MessageIds)
            _linkCache.Record(pending.ChatId, messageId, memo.Name);

        await SetMemoCreatedReactionAsync(pending, ct);

        return memo;
    }

    public async Task HandleMessageEditAsync(Message message, string memoAccessToken, CancellationToken ct)
    {
        var chatId = message.Chat.Id;

        if (!_linkCache.TryGetMemoName(chatId, message.Id, out var memoName) || memoName is null)
        {
            if (_pendingCache.TryGetByMessage(chatId, message.Id, out var pending) && pending is not null)
            {
                var pendingContent = _memoService.PrepareMessageContent(message);

                await pending.Gate.WaitAsync(ct);
                try
                {
                    if (!pending.Closed)
                    {
                        pending.Content = pendingContent;
                        _pendingCache.Store(pending);
                    }
                }
                finally
                {
                    pending.Gate.Release();
                }
                return;
            }

            _logger.LogWarning("Memo not found in cache for edited message (chat {ChatId}, message {MessageId})", chatId, message.Id);
            return;
        }

        string content = _memoService.PrepareMessageContent(message);
        if (string.IsNullOrEmpty(content))
            return;

        try
        {
            var memo = await _memoService.GetMemoAsync(memoAccessToken, memoName, ct);
            if (memo.Content == content)
                return;

            memo.Content = content;
            await _memoService.UpdateMemoAsync(memoAccessToken, memo, ct);
            _logger.LogInformation("Memo {MemoName} updated from edited message (chat {ChatId}, message {MessageId})", memoName, chatId, message.Id);

            var likeReaction = new ReactionTypeEmoji { Emoji = _config.Reactions.MemoEdited };
            await _tgBotClient.SetMessageReaction(chatId, message.Id, [likeReaction]);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update memo {MemoName} from edited message", memoName);
        }
    }

    private async Task SaveAttachmentsAsync(string accessToken, long chatId, Memo memo, IEnumerable<string> fileIds, CancellationToken ct)
    {
        foreach (var fileId in fileIds)
            await ProcessFileMessage(accessToken, chatId, fileId, memo, ct);
    }

    private async Task ProcessFileMessage(string accessToken, long chatId, string fileId, Memo memo, CancellationToken ct)
    {
        string filepath = string.Empty;
        Stream? contentStream = null;
        try
        {
            (filepath, contentStream) = await GetFileAsync(fileId, ct);
            var contentType = _mimeTypeDetector.Detect(filepath, contentStream);

            await _memoService.ProcessFileMessage(accessToken,
                new MemogramService.FileInfo { FilePath = filepath, Content = contentStream, ContentType = contentType },
                memo, ct);
            _logger.LogInformation("Attachment {FilePath} created for memo {MemoName} from (chat {ChatId}, file {FileId})", filepath, memo.Name, chatId, fileId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save attachment {FilePath} for memo {MemoName} from (chat {ChatId}, file {FileId})", filepath, memo.Name, chatId, fileId);
            await SendError(chatId, new InvalidOperationException($"Failed to save attachment: {ex.Message}"), ct);
        }
        finally
        {
            if (null != contentStream)
                await contentStream.DisposeAsync();
        }
    }

    public async Task SendMessageSaved(Message message, long chatId, string memoname, string msg, CancellationToken ct)
    {
        if (_config.DoReplyToMessage)
        {
            await _tgBotClient.SendMessage(
                chatId,
                msg,
                parseMode: ParseMode.Markdown,
                disableNotification: true,
                replyParameters: new ReplyParameters { MessageId = message.MessageId },
                replyMarkup: CallbackQueryHandler.BuildKeyboard(memoname),
                cancellationToken: ct);
        }

        var likeReaction = new ReactionTypeEmoji { Emoji = _config.Reactions.MemoCreated };
        await _tgBotClient.SetMessageReaction(chatId, message.Id, [likeReaction]);
    }

    public string BuildSavedMessage(Memo memo)
    {
        var memoUid = MemogramService.ExtractMemoUidFromName(memo.Name);
        return $"Content saved as {memo.Visibility} with [{memo.Name}]({_memoService.BaseUrl}/memos/{memoUid})";
    }

    private void SchedulePromptDeletion(PendingMemo pending)
    {
        var lifetimeSeconds = _config.TemporaryMessage.LifetimeSeconds;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(lifetimeSeconds));

                await pending.Gate.WaitAsync();
                try
                {
                    pending.Closed = true;
                    if (pending.PromptMessageId is { } messageId)
                        await _tgBotClient.DeleteMessage(pending.ChatId, messageId);
                }
                finally
                {
                    _pendingCache.Remove(pending);
                    pending.Gate.Release();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to delete temporary save prompt (chat {ChatId})", pending.ChatId);
            }
        });
    }

    private async Task SetMemoCreatedReactionAsync(PendingMemo pending, CancellationToken ct)
    {
        try
        {
            var likeReaction = new ReactionTypeEmoji { Emoji = _config.Reactions.MemoCreated };
            foreach (var messageId in pending.MessageIds)
                await _tgBotClient.SetMessageReaction(pending.ChatId, messageId, [likeReaction], cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to set memo created reaction (chat {ChatId})", pending.ChatId);
        }
    }

    private static IEnumerable<string> GetFileIds(Message message)
    {
        if (message.Document is not null)
            yield return message.Document.FileId;
        if (message.Voice is not null)
            yield return message.Voice.FileId;
        if (message.Video is not null)
            yield return message.Video.FileId;
        if (message.Photo?.Length > 0)
            yield return message.Photo[^1].FileId;
    }

    public async Task<(string filePath, Stream content)> GetFileAsync(string fileId, CancellationToken ct)
    {
        var file = await _tgBotClient.GetFile(fileId, cancellationToken: ct);
        if (null == file)
            throw new FileNotFoundException($"Telegram cannot find file with fileId = {fileId}");
        var fileLink = $"{_config.BotProxyAddr.TrimEnd('/')}/file/bot{_config.BotToken}/{file.FilePath!}";

        var response = await _tgBotClient.HttpClient!.GetAsync(fileLink, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var stream = await response.Content.ReadAsStreamAsync(ct);
        return (file.FilePath!, stream);
    }

    public async Task SendError(long chatId, Exception ex, CancellationToken ct)
    {
        try
        {
            await _tgBotClient.SendMessage(chatId, $"Error: {ex.Message}", cancellationToken: ct);
        }
        catch
        {
            _logger.LogError(ex, "Failed to send error to telegram: {Message}", ex.Message);
        }
    }
}
