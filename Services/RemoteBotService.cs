using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ChatManagement.Data;
using ChatManagement.Models;

namespace ChatManagement.Services;

public class RemoteBotService : BackgroundService
{
    private readonly AppDb _db;
    private readonly OrchestratorService _orchestrator;
    private readonly EventBus _events;
    private readonly HttpClient _http;
    private readonly ILogger<RemoteBotService> _logger;
    private long _telegramOffset;

    public RemoteBotService(
        AppDb db,
        OrchestratorService orchestrator,
        EventBus events,
        IHttpClientFactory factory,
        ILogger<RemoteBotService> logger)
    {
        _db = db;
        _orchestrator = orchestrator;
        _events = events;
        _http = factory.CreateClient("RemoteHttp");
        _logger = logger;

        _orchestrator.OnRemoteNotify = BroadcastNotificationAsync;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tgTask = RunTelegramLoopAsync(stoppingToken);
        var dcTask = RunDiscordLoopAsync(stoppingToken);
        await Task.WhenAll(tgTask, dcTask);
    }

    public async Task BroadcastNotificationAsync(string message, long? taskId, bool withActionButtons)
    {
        var cfg = _db.GetRemoteSettings();
        if (cfg.TelegramEnabled && !string.IsNullOrWhiteSpace(cfg.TelegramBotToken) && !string.IsNullOrWhiteSpace(cfg.TelegramAllowedChatId))
        {
            await SendTelegramMessageAsync(cfg.TelegramBotToken, cfg.TelegramAllowedChatId, message, taskId, withActionButtons);
        }

        if (cfg.DiscordEnabled && !string.IsNullOrWhiteSpace(cfg.DiscordBotToken) && !string.IsNullOrWhiteSpace(cfg.DiscordChannelId))
        {
            var suffix = withActionButtons && taskId.HasValue
                ? $"\n> Lệnh nhanh: `!approve {taskId}` | `!retry {taskId}` | `!skip {taskId}` | `!switch {taskId} claude-cli`"
                : "";
            await SendDiscordMessageAsync(cfg.DiscordBotToken, cfg.DiscordChannelId, message + suffix);
        }
    }

    // --- Telegram Long Polling ---
    private async Task RunTelegramLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _db.GetRemoteSettings();
                if (!cfg.TelegramEnabled || string.IsNullOrWhiteSpace(cfg.TelegramBotToken))
                {
                    await Task.Delay(3000, ct);
                    continue;
                }

                var url = $"https://api.telegram.org/bot{cfg.TelegramBotToken}/getUpdates?offset={_telegramOffset}&timeout=20";
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    await Task.Delay(5000, ct);
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("result", out var updates)) continue;

                foreach (var upd in updates.EnumerateArray())
                {
                    _telegramOffset = upd.GetProperty("update_id").GetInt64() + 1;

                    if (upd.TryGetProperty("callback_query", out var cb))
                    {
                        var cbId = cb.GetProperty("id").GetString() ?? "";
                        var data = cb.TryGetProperty("data", out var d) ? d.GetString() ?? "" : "";
                        var chatId = cb.GetProperty("message").GetProperty("chat").GetProperty("id").GetInt64().ToString();

                        if (IsTelegramAuthorized(cfg, chatId))
                        {
                            var reply = await HandleRemoteCommandAsync(data);
                            await AnswerTelegramCallbackAsync(cfg.TelegramBotToken, cbId, reply);
                            await SendTelegramMessageAsync(cfg.TelegramBotToken, chatId, reply, null, false);
                        }
                    }
                    else if (upd.TryGetProperty("message", out var msg))
                    {
                        var chatId = msg.GetProperty("chat").GetProperty("id").GetInt64().ToString();
                        var text = msg.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        if (!IsTelegramAuthorized(cfg, chatId))
                        {
                            await SendTelegramMessageAsync(cfg.TelegramBotToken, chatId,
                                $"🔒 Chat ID của bạn là `{chatId}`. Hãy điền vào mục Allowed Chat ID trong App để cấp quyền.", null, false);
                            continue;
                        }

                        var reply = await HandleRemoteCommandAsync(text);
                        await SendTelegramMessageAsync(cfg.TelegramBotToken, chatId, reply, null, false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Telegram polling error");
                await Task.Delay(4000, ct);
            }
        }
    }

    private static bool IsTelegramAuthorized(RemoteSettingsItem cfg, string chatId)
        => !string.IsNullOrWhiteSpace(cfg.TelegramAllowedChatId) &&
           cfg.TelegramAllowedChatId.Trim().Equals(chatId, StringComparison.OrdinalIgnoreCase);

    private async Task<(bool Ok, string Error)> SendTelegramMessageAsync(string token, string chatId, string text, long? taskId, bool withButtons)
    {
        object payload = withButtons && taskId.HasValue
            ? new
            {
                chat_id = chatId,
                text,
                reply_markup = new
                {
                    inline_keyboard = new[]
                    {
                        new[]
                        {
                            new { text = "✅ Approve", callback_data = $"/approve {taskId}" },
                            new { text = "🔄 Retry", callback_data = $"/retry {taskId}" }
                        },
                        new[]
                        {
                            new { text = "⏭️ Skip", callback_data = $"/skip {taskId}" },
                            new { text = "🤖 Switch Claude", callback_data = $"/switch {taskId} claude-cli" }
                        }
                    }
                }
            }
            : new { chat_id = chatId, text };

        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"https://api.telegram.org/bot{token}/sendMessage", content);
        var respBody = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode
            ? (true, "")
            : (false, $"Telegram sendMessage HTTP {(int)resp.StatusCode}: {respBody}");
    }

    private async Task AnswerTelegramCallbackAsync(string token, string callbackId, string text)
    {
        var content = new StringContent(JsonSerializer.Serialize(new { callback_query_id = callbackId, text }), Encoding.UTF8, "application/json");
        await _http.PostAsync($"https://api.telegram.org/bot{token}/answerCallbackQuery", content);
    }

    // --- Discord Gateway WebSocket ---
    private async Task RunDiscordLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var cfg = _db.GetRemoteSettings();
            if (!cfg.DiscordEnabled || string.IsNullOrWhiteSpace(cfg.DiscordBotToken))
            {
                await Task.Delay(3000, ct);
                continue;
            }

            try
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri("wss://gateway.discord.gg/?v=10&encoding=json"), ct);

                var buffer = new byte[16384];
                var heartbeatIntervalMs = 40000;
                var lastSeq = (int?)null;
                using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                // Receive Hello
                var helloMsg = await ReceiveWsMessageAsync(ws, buffer, ct);
                if (helloMsg != null)
                {
                    using var helloDoc = JsonDocument.Parse(helloMsg);
                    if (helloDoc.RootElement.TryGetProperty("d", out var d) && d.TryGetProperty("heartbeat_interval", out var hb))
                    {
                        heartbeatIntervalMs = hb.GetInt32();
                    }
                }

                // Send Identify
                var identify = JsonSerializer.Serialize(new
                {
                    op = 2,
                    d = new
                    {
                        token = cfg.DiscordBotToken,
                        intents = 37377, // GUILDS (1) | GUILD_MESSAGES (512) | DIRECT_MESSAGES (4096) | MESSAGE_CONTENT (32768)
                        properties = new { os = Environment.OSVersion.Platform.ToString(), browser = "agy-orchestrator", device = "pc" }
                    }
                });
                await SendWsMessageAsync(ws, identify, ct);

                // Heartbeat loop
                _ = Task.Run(async () =>
                {
                    while (!hbCts.Token.IsCancellationRequested && ws.State == WebSocketState.Open)
                    {
                        await Task.Delay(heartbeatIntervalMs, hbCts.Token);
                        var hbPayload = JsonSerializer.Serialize(new { op = 1, d = lastSeq });
                        await SendWsMessageAsync(ws, hbPayload, hbCts.Token);
                    }
                }, hbCts.Token);

                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var latestCfg = _db.GetRemoteSettings();
                    if (!latestCfg.DiscordEnabled) break;

                    var raw = await ReceiveWsMessageAsync(ws, buffer, ct);
                    if (raw == null) break;

                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("s", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number)
                        lastSeq = seqEl.GetInt32();

                    var op = doc.RootElement.TryGetProperty("op", out var opEl) ? opEl.GetInt32() : -1;
                    var t = doc.RootElement.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;

                    if (op == 0 && t == "MESSAGE_CREATE" && doc.RootElement.TryGetProperty("d", out var msg))
                    {
                        var isBot = msg.TryGetProperty("author", out var auth) &&
                                    auth.TryGetProperty("bot", out var bEl) && bEl.GetBoolean();
                        if (isBot) continue;

                        var userId = auth.TryGetProperty("id", out var uid) ? uid.GetString() ?? "" : "";
                        var channelId = msg.TryGetProperty("channel_id", out var cid) ? cid.GetString() ?? "" : "";
                        var content = msg.TryGetProperty("content", out var cnt) ? cnt.GetString() ?? "" : "";

                        if (!content.StartsWith('!') && !content.StartsWith('/')) continue;

                        if (!string.IsNullOrWhiteSpace(latestCfg.DiscordAllowedUserId) &&
                            !latestCfg.DiscordAllowedUserId.Trim().Equals(userId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var reply = await HandleRemoteCommandAsync(content);
                        await SendDiscordMessageAsync(latestCfg.DiscordBotToken, channelId, reply);
                    }
                }
                hbCts.Cancel();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Discord gateway error");
                await Task.Delay(5000, ct);
            }
        }
    }

    private async Task<(bool Ok, string Error)> SendDiscordMessageAsync(string botToken, string channelId, string content)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v10/channels/{channelId}/messages");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bot", botToken);
        req.Content = new StringContent(JsonSerializer.Serialize(new { content }), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req);
        var respBody = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode
            ? (true, "")
            : (false, $"Discord HTTP {(int)resp.StatusCode}: {respBody}");
    }

    private static async Task SendWsMessageAsync(ClientWebSocket ws, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private static async Task<string?> ReceiveWsMessageAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // --- Shared Command Handler ---
    public async Task<string> HandleRemoteCommandAsync(string rawInput)
    {
        var input = rawInput.Trim();
        if (input.StartsWith('!')) input = "/" + input[1..];

        var parts = input.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case "/status":
            {
                var batches = _db.GetBatches();
                var batch = batches.FirstOrDefault();
                if (batch == null) return "Chưa có batch nào.";
                var tasks = _db.GetTasks(batch.Id);
                var done = tasks.Count(t => t.Status == TaskStatuses.Done);
                var queued = tasks.Count(t => t.Status == TaskStatuses.Queued);
                var running = tasks.FirstOrDefault(t => t.Status is TaskStatuses.Running or TaskStatuses.Verifying);
                var blocked = tasks.Count(t => t.Status is TaskStatuses.Blocked or TaskStatuses.Failed);
                var quota = batch.Status == "Waiting_Quota" && batch.QuotaResumeAt != null
                    ? $"\n⏳ Quota Resume At: {DateTime.Parse(batch.QuotaResumeAt).ToLocalTime():HH:mm dd/MM}"
                    : "";
                return $"📊 Batch #{batch.Id} ({batch.Title}) — [{batch.Status}]{quota}\n" +
                       $"• Done: {done} | Queued: {queued} | Blocked/Failed: {blocked}\n" +
                       $"• Đang chạy: {(running != null ? $"#{running.Id} {running.Title} ({running.ActiveAgent})" : "Không có")}";
            }
            case "/add":
            {
                var prompt = input.Length > 4 ? input[4..].Trim() : "";
                if (string.IsNullOrWhiteSpace(prompt)) return "Cú pháp: /add <nội dung câu lệnh>";
                var batch = _db.GetBatches().FirstOrDefault();
                if (batch == null) return "Không tìm thấy batch.";
                var t = _db.CreateTask(new TaskItem
                {
                    BatchId = batch.Id,
                    Title = prompt.Length > 45 ? prompt[..45] + "..." : prompt,
                    Prompt = prompt,
                    PreferredAgent = "antigravity",
                    Model = "flash"
                });
                _events.Publish("task_created", t);
                return $"➕ Đã thêm Task #{t.Id} vào hàng đợi.";
            }
            case "/pause":
            {
                var batch = _db.GetBatches().FirstOrDefault();
                if (batch == null) return "Không có batch.";
                _db.UpdateBatchStatus(batch.Id, "Paused");
                _events.Publish("batch_updated", new { batchId = batch.Id, status = "Paused" });
                return $"⏸️ Đã tạm dừng Batch #{batch.Id}.";
            }
            case "/resume":
            {
                var batch = _db.GetBatches().FirstOrDefault();
                if (batch == null) return "Không có batch.";
                _db.UpdateBatchStatus(batch.Id, "Running", null);
                _events.Publish("batch_updated", new { batchId = batch.Id, status = "Running" });
                return $"▶️ Đã tiếp tục chạy Batch #{batch.Id}.";
            }
            case "/approve":
            {
                if (parts.Length < 2 || !long.TryParse(parts[1], out var id)) return "Cú pháp: /approve <taskId>";
                var ok = await _orchestrator.ApproveTaskAsync(id);
                return ok ? $"✅ Đã duyệt Task #{id}." : $"Không tìm thấy Task #{id}.";
            }
            case "/retry":
            {
                if (parts.Length < 2 || !long.TryParse(parts[1], out var id)) return "Cú pháp: /retry <taskId>";
                var t = _db.GetTask(id);
                if (t == null) return $"Không tìm thấy Task #{id}.";
                t.Status = TaskStatuses.Queued;
                t.RetryCount = 0;
                _db.UpdateTask(t);
                _events.Publish("task_updated", t);
                return $"🔄 Đã đưa Task #{id} vào hàng đợi chạy lại.";
            }
            case "/skip":
            {
                if (parts.Length < 2 || !long.TryParse(parts[1], out var id)) return "Cú pháp: /skip <taskId>";
                var t = _db.GetTask(id);
                if (t == null) return $"Không tìm thấy Task #{id}.";
                t.Status = TaskStatuses.Skipped;
                _db.UpdateTask(t);
                _events.Publish("task_updated", t);
                return $"⏭️ Đã bỏ qua Task #{id}.";
            }
            case "/switch":
            {
                if (parts.Length < 3 || !long.TryParse(parts[1], out var id)) return "Cú pháp: /switch <taskId> <agentKey>";
                var t = _db.GetTask(id);
                if (t == null) return $"Không tìm thấy Task #{id}.";
                t.PreferredAgent = parts[2].Trim();
                t.Status = TaskStatuses.Queued;
                _db.UpdateTask(t);
                _events.Publish("task_updated", t);
                return $"🤖 Đã chuyển Task #{id} sang `{t.PreferredAgent}` và xếp vào hàng đợi.";
            }
            default:
                return "Lệnh hỗ trợ:\n/status\n/add <prompt>\n/pause | /resume\n/approve <id>\n/retry <id>\n/skip <id>\n/switch <id> <agent>";
        }
    }

    public async Task<(bool Ok, string Message)> TestTelegramAsync(RemoteSettingsItem cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.TelegramBotToken)) return (false, "Telegram Bot Token trống.");
        try
        {
            using var resp = await _http.GetAsync($"https://api.telegram.org/bot{cfg.TelegramBotToken}/getMe");
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) return (false, $"Telegram error: {body}");
            if (!string.IsNullOrWhiteSpace(cfg.TelegramAllowedChatId))
            {
                var (sentOk, sendErr) = await SendTelegramMessageAsync(cfg.TelegramBotToken, cfg.TelegramAllowedChatId, "🔵 Kết nối thành công từ Antigravity Orchestrator!", null, false);
                if (!sentOk) return (false, $"Token đúng nhưng không gửi được tới Chat ID '{cfg.TelegramAllowedChatId}' (hãy kiểm tra Chat ID hoặc bấm /start với bot trước): {sendErr}");
            }
            return (true, "Telegram Bot kết nối thành công!");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public async Task<(bool Ok, string Message)> TestDiscordAsync(RemoteSettingsItem cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.DiscordBotToken) || string.IsNullOrWhiteSpace(cfg.DiscordChannelId))
            return (false, "Thiếu Discord Bot Token hoặc Channel ID.");
        try
        {
            var (sentOk, sendErr) = await SendDiscordMessageAsync(cfg.DiscordBotToken, cfg.DiscordChannelId, "🔵 Kết nối thành công từ Antigravity Orchestrator!");
            return sentOk
                ? (true, "Đã gửi tin nhắn test tới Discord Channel!")
                : (false, $"Không gửi được tin nhắn tới Discord (kiểm tra Token / Channel ID / quyền Bot): {sendErr}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
