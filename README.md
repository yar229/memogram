This is [Memos telegram-integration](https://github.com/usememos/telegram-integration) converted with AI to C#.
.NET 10 required

Works with Memos **26.11+** (the `/api/v1` REST API was removed in that release; the client uses `/api`).

> After upgrading Memos to 26.11 or newer, existing access tokens are invalidated by Memos.
> Create a new Personal Access Token in Memos (Settings → Access Tokens) and re-register the bot with `/start <token>`.

Some functionality added:
- more telegram markdowns converted to memos
- forward and reply conversions
- trim large memos when /search
- ability bot just like telegram message, not posting new message after save to memos
- serilog logging
- memos and telegram http requests retries
- WebAPI: healscheck enpoint /api/health
- when telegram message edited changes applies to memo
- temporary "Save to Memogram" prompt with an inline button; the memo is created only after the button is clicked, and the prompt lifetime is configurable via `Telegram:TemporaryMessage` (`Enabled`, `LifetimeSeconds`, `ButtonText`). Set `Enabled` to `false` to save messages immediately without a prompt.
