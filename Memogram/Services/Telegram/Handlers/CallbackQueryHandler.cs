using Memogram.Clients.Memos.Models;
using Memogram.Clients.Telegram;
using Memogram.Configs;
using Memogram.Services.Memos;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Memogram.Services.Telegram.Handlers;

public class CallbackQueryHandler(MemogramService _memoService, IMyTelegramBotClient _tgBotClient,
        TelegramConfig _config,
        PendingMemoCache _pendingCache,
        MessageHandler _messageHandler,
        ILogger<CallbackQueryHandler> _logger)
{
    public async Task HandleAsync(CallbackQuery callbackQuery, string memoAccessToken, CancellationToken ct)
    {
        var data = callbackQuery.Data ?? "";
        var chatId = callbackQuery.Message?.Chat.Id ?? 0;
        var messageId = callbackQuery.Message?.MessageId ?? 0;

        var parts = data.Split(' ', 2);
        if (parts.Length != 2)
        {
            await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "Invalid command", showAlert: true, cancellationToken: ct);
            return;
        }

        var action = parts[0];
        var value = parts[1];

        if (action == "save")
        {
            await HandleSaveAsync(callbackQuery, value, memoAccessToken, ct);
            return;
        }

        var memoName = value;

        Memo memo;
        try
        {
            memo = await _memoService.GetMemoAsync(memoAccessToken!, memoName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Memo {memoName} not found", memoName);
            await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, $"Memo {memoName} not found", true, cancellationToken: ct);
            return;
        }

        switch (action)
        {
            case "public":
                memo.Visibility = "PUBLIC";
                break;
            case "protected":
                memo.Visibility = "PROTECTED";
                break;
            case "private":
                memo.Visibility = "PRIVATE";
                break;
            case "pin":
                memo.Pinned = !memo.Pinned;
                break;
            default:
                await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "Unknown action", showAlert: true, cancellationToken: ct);
                return;
        }

        try
        {
            memo = await _memoService.UpdateMemoAsync(memoAccessToken!, memo, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update memo callbackQuery.Id = {id}", callbackQuery.Id);
            await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "Failed to update memo", showAlert: true, cancellationToken: ct);
            return;
        }

        var pinnedMarker = memo.Pinned ? "📌" : "";
        var memoUid = MemogramService.ExtractMemoUidFromName(memo.Name);
        var inlineKeyboard = BuildKeyboard(memo.Name);
        await _tgBotClient.EditMessageText(chatId, messageId,
            $"Memo updated as {memo.Visibility} with [{memo.Name}]({_memoService.BaseUrl}/memos/{memoUid}) {pinnedMarker}",
            ParseMode.Markdown, inlineKeyboard,
            cancellationToken: ct);

        await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "Memo updated", showAlert: false, cancellationToken: ct);
    }

    private async Task HandleSaveAsync(CallbackQuery callbackQuery, string pendingId, string memoAccessToken, CancellationToken ct)
    {
        if (!_pendingCache.TryGet(pendingId, out var pending) || pending is null)
        {
            await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "This message has expired", showAlert: true, cancellationToken: ct);
            return;
        }

        await pending.Gate.WaitAsync(ct);
        try
        {
            if (pending.Closed)
            {
                await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "Already saved or expired", showAlert: true, cancellationToken: ct);
                return;
            }

            await _tgBotClient.AnswerCallbackQuery(callbackQuery.Id, "Saving...", showAlert: false, cancellationToken: ct);

            Memo memo;
            try
            {
                memo = await _messageHandler.SavePendingMemoAsync(pending, memoAccessToken!, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save pending memo {PendingId}", pendingId);
                await ShowSaveFailedAsync(pending, ct);
                return;
            }

            pending.Closed = true;
            _pendingCache.Remove(pending);

            await ShowSavedAsync(pending, memo, ct);
        }
        finally
        {
            pending.Gate.Release();
        }
    }

    private async Task ShowSavedAsync(PendingMemo pending, Memo memo, CancellationToken ct)
    {
        var promptMessageId = pending.PromptMessageId;
        var text = _messageHandler.BuildSavedMessage(memo);

        if (promptMessageId is > 0)
        {
            try
            {
                await _tgBotClient.EditMessageText(
                    pending.ChatId,
                    promptMessageId.Value,
                    text,
                    ParseMode.Markdown,
                    BuildKeyboard(memo.Name),
                    cancellationToken: ct);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update save prompt for memo {MemoName}", memo.Name);
            }
        }

        try
        {
            await _tgBotClient.SendMessage(
                pending.ChatId,
                text,
                parseMode: ParseMode.Markdown,
                disableNotification: true,
                replyMarkup: BuildKeyboard(memo.Name),
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send save confirmation for memo {MemoName}", memo.Name);
        }
    }

    private async Task ShowSaveFailedAsync(PendingMemo pending, CancellationToken ct)
    {
        if (pending.PromptMessageId is not > 0)
            return;

        try
        {
            await _tgBotClient.EditMessageText(
                pending.ChatId,
                pending.PromptMessageId.Value,
                "Failed to save memo. Try again.",
                replyMarkup: BuildSaveKeyboard(pending.Id, _config.TemporaryMessage.ButtonText),
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to update save prompt after an error (chat {ChatId})", pending.ChatId);
        }
    }

    public static InlineKeyboardMarkup BuildKeyboard(string memoname)
    {
        return new InlineKeyboardMarkup(
        [
            [
                InlineKeyboardButton.WithCallbackData("Public", $"public {memoname}"),
                InlineKeyboardButton.WithCallbackData("Private", $"private {memoname}"),
                InlineKeyboardButton.WithCallbackData("Pin", $"pin {memoname}"),
            ]
        ]);
    }

    public static InlineKeyboardMarkup BuildSaveKeyboard(string pendingId, string buttonText)
    {
        return new InlineKeyboardMarkup(
        [
            [
                InlineKeyboardButton.WithCallbackData(buttonText, $"save {pendingId}"),
            ]
        ]);
    }
}
