using System.Net;
using System.Net.Sockets;
using System.Text;
using ChatManagement.Data;
using ChatManagement.Models;
using ChatManagement.Services;
using ChatManagement.Services.Agents;
using Microsoft.Web.WebView2.WinForms;

namespace ChatManagement;

public class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var port = GetAvailablePort(5050);
        var url = Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? $"http://127.0.0.1:{port}";

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
        });

        builder.WebHost.UseUrls(url);
        builder.Host.ConfigureHostOptions(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));

        builder.Services.AddSingleton<AppDb>();
        builder.Services.AddSingleton<EventBus>();
        builder.Services.AddSingleton<GitService>();
        builder.Services.AddSingleton<HandoffService>();
        builder.Services.AddSingleton<VerifyService>();

        builder.Services.AddHttpClient("AgentHttp", c => c.Timeout = TimeSpan.FromMinutes(5));
        builder.Services.AddHttpClient("RemoteHttp", c => c.Timeout = TimeSpan.FromSeconds(35));

        builder.Services.AddSingleton<IAgentAdapter, AntigravityAdapter>();
        builder.Services.AddSingleton<IAgentAdapter, CliAgentAdapter>();
        builder.Services.AddSingleton<IAgentAdapter, DirectApiAdapter>();
        builder.Services.AddSingleton<IAgentAdapter, ClipboardBridgeAdapter>();

        builder.Services.AddSingleton<OrchestratorService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<OrchestratorService>());

        builder.Services.AddSingleton<RemoteBotService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RemoteBotService>());

        var app = builder.Build();

        // Host & Origin guard against DNS rebinding and cross-origin CSRF
        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host.Host;
            if (!string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Forbidden host.");
                return;
            }

            if (ctx.Request.Path.StartsWithSegments("/api") &&
                ctx.Request.Headers.TryGetValue("Origin", out var originVals))
            {
                var origin = originVals.ToString();
                if (!string.IsNullOrEmpty(origin) &&
                    !origin.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                    !origin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(origin, "http://127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(origin, "http://localhost", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsync("Forbidden cross-origin request.");
                    return;
                }
            }

            await next();
        });

        var asm = typeof(Program).Assembly;
        app.MapGet("/", () => ServeEmbedded(asm, "ChatManagement.wwwroot.index.html", "text/html; charset=utf-8"));
        app.MapGet("/css/liquid.css", () => ServeEmbedded(asm, "ChatManagement.wwwroot.css.liquid.css", "text/css; charset=utf-8"));
        app.MapGet("/js/app.js", () => ServeEmbedded(asm, "ChatManagement.wwwroot.js.app.js", "application/javascript; charset=utf-8"));

        Form? mainForm = null;

        static string MaskSecret(string? s) => string.IsNullOrWhiteSpace(s) ? "" : "••••••••";
        static bool IsMasked(string? s) => !string.IsNullOrEmpty(s) && s.StartsWith("••••");

// --- State ---
app.MapGet("/api/state", (AppDb db) =>
{
    var agents = db.GetAgentConfigs().Select(a => new AgentConfigItem
    {
        Key = a.Key,
        DisplayName = a.DisplayName,
        Kind = a.Kind,
        Enabled = a.Enabled,
        EndpointOrCommand = a.EndpointOrCommand,
        ApiKeyOrToken = MaskSecret(a.ApiKeyOrToken),
        DefaultModel = a.DefaultModel,
        ExtraJson = a.ExtraJson
    }).ToList();

    var r = db.GetRemoteSettings();
    var maskedRemote = new RemoteSettingsItem
    {
        TelegramEnabled = r.TelegramEnabled,
        TelegramBotToken = MaskSecret(r.TelegramBotToken),
        TelegramAllowedChatId = r.TelegramAllowedChatId,
        DiscordEnabled = r.DiscordEnabled,
        DiscordBotToken = MaskSecret(r.DiscordBotToken),
        DiscordChannelId = r.DiscordChannelId,
        DiscordAllowedUserId = r.DiscordAllowedUserId
    };

    return Results.Ok(new
    {
        projects = db.GetProjects(),
        batches = db.GetBatches(),
        tasks = db.GetTasks(),
        templates = db.GetTemplates(),
        agents,
        remote = maskedRemote,
        quotaEvents = db.GetQuotaEvents()
    });
});

// --- SSE Live Events ---
app.MapGet("/api/events", async (HttpContext ctx, EventBus bus, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    var (id, reader) = bus.Subscribe();
    try
    {
        await ctx.Response.WriteAsync("data: {\"type\":\"connected\"}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);

        await foreach (var msg in reader.ReadAllAsync(ct))
        {
            await ctx.Response.WriteAsync($"data: {msg}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException) { }
    finally
    {
        bus.Unsubscribe(id);
    }
});

// --- Projects ---
app.MapPost("/api/projects", (ProjectItem item, AppDb db, EventBus bus) =>
{
    var isNew = item.Id == 0;
    var saved = db.CreateOrUpdateProject(item);
    if (isNew)
    {
        db.CreateBatch(new BatchItem
        {
            ProjectId = saved.Id,
            Title = $"{saved.Name} Queue",
            Status = "Idle"
        });
    }
    bus.Publish("state_changed");
    return Results.Ok(saved);
});

// --- Native Folder & File Pickers ---
app.MapPost("/api/ui/pick-folder", () =>
{
    if (mainForm == null || mainForm.IsDisposed) return Results.Ok(new { path = (string?)null });
    string? selected = null;
    mainForm.Invoke(() =>
    {
        using var dlg = new FolderBrowserDialog { Description = "Chọn thư mục dự án (Workspace)" };
        if (dlg.ShowDialog(mainForm) == DialogResult.OK) selected = dlg.SelectedPath;
    });
    return Results.Ok(new { path = selected });
});

app.MapPost("/api/ui/pick-file", (string? initialDir) =>
{
    if (mainForm == null || mainForm.IsDisposed) return Results.Ok(new { path = (string?)null });
    string? selected = null;
    mainForm.Invoke(() =>
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Chọn file mục tiêu",
            InitialDirectory = !string.IsNullOrWhiteSpace(initialDir) && Directory.Exists(initialDir) ? initialDir : Environment.CurrentDirectory
        };
        if (dlg.ShowDialog(mainForm) == DialogResult.OK) selected = dlg.FileName;
    });
    return Results.Ok(new { path = selected });
});

// --- Batches ---
app.MapPost("/api/batches", (BatchItem item, AppDb db, EventBus bus) =>
{
    var created = db.CreateBatch(item);
    bus.Publish("state_changed");
    return Results.Ok(created);
});

app.MapPost("/api/batches/{id:long}/start", (long id, BatchControlDto? dto, AppDb db, EventBus bus) =>
{
    db.UpdateBatchStatus(id, "Running", null, dto?.FailoverChain, dto?.QuotaWaitMinutes);
    bus.Publish("batch_updated", new { batchId = id, status = "Running" });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/batches/{id:long}/pause", (long id, AppDb db, EventBus bus) =>
{
    db.UpdateBatchStatus(id, "Paused");
    bus.Publish("batch_updated", new { batchId = id, status = "Paused" });
    return Results.Ok(new { ok = true });
});

// --- Tasks ---
app.MapPost("/api/tasks", (TaskItem item, AppDb db, EventBus bus) =>
{
    var created = db.CreateTask(item);
    bus.Publish("task_created", created);
    return Results.Ok(created);
});

app.MapPost("/api/tasks/bulk", (BulkImportDto dto, AppDb db, EventBus bus) =>
{
    var created = new List<TaskItem>();
    var separator = string.IsNullOrEmpty(dto.Separator) ? "---" : dto.Separator;
    var chunks = dto.RawText.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (var chunk in chunks)
    {
        var lines = chunk.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var title = lines[0].TrimStart('#', '-', '*', ' ').Trim();
        if (title.Length > 60) title = title[..60] + "...";
        var t = db.CreateTask(new TaskItem
        {
            BatchId = dto.BatchId,
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled Task" : title,
            Prompt = chunk,
            PreferredAgent = dto.PreferredAgent ?? "antigravity",
            Model = dto.Model ?? "flash",
            VerifyCmd = dto.VerifyCmd ?? "",
            RequireApproval = dto.RequireApproval
        });
        created.Add(t);
    }
    bus.Publish("state_changed");
    return Results.Ok(created);
});

app.MapPut("/api/tasks/{id:long}", (long id, TaskItem item, AppDb db, EventBus bus) =>
{
    item.Id = id;
    db.UpdateTask(item);
    bus.Publish("task_updated", item);
    return Results.Ok(item);
});

app.MapDelete("/api/tasks/{id:long}", (long id, AppDb db, EventBus bus) =>
{
    db.DeleteTask(id);
    bus.Publish("state_changed");
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/tasks/reorder", (ReorderDto dto, AppDb db, EventBus bus) =>
{
    db.ReorderTasks(dto.TaskIds);
    bus.Publish("state_changed");
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/tasks/{id:long}/approve", async (long id, OrchestratorService orch) =>
    await orch.ApproveTaskAsync(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

app.MapPost("/api/tasks/{id:long}/manual-done", async (long id, OrchestratorService orch) =>
    await orch.MarkManualDoneAsync(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

app.MapPost("/api/tasks/{id:long}/retry", (long id, AppDb db, EventBus bus) =>
{
    var t = db.GetTask(id);
    if (t == null) return Results.NotFound();
    t.Status = TaskStatuses.Queued;
    t.RetryCount = 0;
    db.UpdateTask(t);
    bus.Publish("task_updated", t);
    return Results.Ok(t);
});

app.MapPost("/api/tasks/{id:long}/reset", (long id, AppDb db, EventBus bus) =>
{
    var t = db.GetTask(id);
    if (t == null) return Results.NotFound();
    t.Status = TaskStatuses.Queued;
    t.LastError = "Reset manually by user.";
    db.UpdateTask(t);
    bus.Publish("task_updated", t);
    return Results.Ok(t);
});

app.MapPost("/api/tasks/{id:long}/skip", (long id, AppDb db, EventBus bus) =>
{
    var t = db.GetTask(id);
    if (t == null) return Results.NotFound();
    t.Status = TaskStatuses.Skipped;
    db.UpdateTask(t);
    bus.Publish("task_updated", t);
    return Results.Ok(t);
});

app.MapPost("/api/tasks/{id:long}/switch-agent", (long id, SwitchAgentDto dto, AppDb db, EventBus bus) =>
{
    var t = db.GetTask(id);
    if (t == null) return Results.NotFound();
    t.PreferredAgent = dto.AgentKey;
    t.Status = TaskStatuses.Queued;
    db.UpdateTask(t);
    bus.Publish("task_updated", t);
    return Results.Ok(t);
});

app.MapGet("/api/tasks/{id:long}/runs", (long id, AppDb db) => Results.Ok(db.GetTaskRuns(id)));

// --- Templates ---
app.MapPost("/api/templates", (PromptTemplateItem item, AppDb db, EventBus bus) =>
{
    var t = db.CreateTemplate(item);
    bus.Publish("state_changed");
    return Results.Ok(t);
});

app.MapDelete("/api/templates/{id:long}", (long id, AppDb db, EventBus bus) =>
{
    db.DeleteTemplate(id);
    bus.Publish("state_changed");
    return Results.Ok(new { ok = true });
});

// --- Agents ---
app.MapPut("/api/agents/{key}", (string key, AgentConfigItem item, AppDb db, EventBus bus) =>
{
    item.Key = key;
    if (IsMasked(item.ApiKeyOrToken))
    {
        var existing = db.GetAgentConfigs().FirstOrDefault(a => a.Key == key);
        item.ApiKeyOrToken = existing?.ApiKeyOrToken ?? "";
    }
    db.UpsertAgentConfig(item);
    bus.Publish("state_changed");
    return Results.Ok(new { item.Key, item.DisplayName, item.Kind, item.Enabled, item.EndpointOrCommand, apiKeyOrToken = MaskSecret(item.ApiKeyOrToken), item.DefaultModel });
});

app.MapPost("/api/agents/{key}/test", async (string key, AppDb db, IEnumerable<IAgentAdapter> adapters, CancellationToken ct) =>
{
    var cfg = db.GetAgentConfigs().FirstOrDefault(a => a.Key == key);
    if (cfg == null) return Results.NotFound();
    var adapter = adapters.FirstOrDefault(a => a.Kind.Equals(cfg.Kind, StringComparison.OrdinalIgnoreCase));
    if (adapter == null) return Results.BadRequest(new { ok = false, message = "Adapter not found" });
    var (ok, msg) = await adapter.TestConnectionAsync(cfg, ct);
    return Results.Ok(new { ok, message = msg });
});

app.MapPost("/api/agents/direct-api/models", async (FetchModelsDto dto, AppDb db, IEnumerable<IAgentAdapter> adapters, CancellationToken ct) =>
{
    var direct = adapters.OfType<DirectApiAdapter>().FirstOrDefault();
    if (direct == null) return Results.BadRequest(new { ok = false, models = Array.Empty<string>(), message = "Adapter not found" });
    var key = dto.ApiKey;
    if (IsMasked(key))
    {
        key = db.GetAgentConfigs().FirstOrDefault(a => a.Key == "direct-api")?.ApiKeyOrToken ?? "";
    }
    var (ok, models, msg) = await direct.FetchModelsAsync(dto.Endpoint, key, ct);
    return Results.Ok(new { ok, models, message = msg });
});

app.MapGet("/api/agents/antigravity/projects", async (AppDb db, IEnumerable<IAgentAdapter> adapters, CancellationToken ct) =>
{
    var cfg = db.GetAgentConfigs().FirstOrDefault(a => a.Key == "antigravity");
    var agy = adapters.OfType<AntigravityAdapter>().FirstOrDefault();
    if (cfg == null || agy == null) return Results.Ok(new { ok = false, projects = Array.Empty<object>(), message = "Antigravity adapter not found" });
    var (ok, projects, msg) = await agy.ListAntigravityProjectsAsync(cfg, ct);
    return Results.Ok(new { ok, projects, message = msg });
});

// --- Remote Bots ---
app.MapPut("/api/remote", (RemoteSettingsItem item, AppDb db, EventBus bus) =>
{
    var existing = db.GetRemoteSettings();
    if (IsMasked(item.TelegramBotToken)) item.TelegramBotToken = existing.TelegramBotToken;
    if (IsMasked(item.DiscordBotToken)) item.DiscordBotToken = existing.DiscordBotToken;
    db.SaveRemoteSettings(item);
    bus.Publish("state_changed");
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/remote/test-telegram", async (RemoteSettingsItem item, AppDb db, RemoteBotService bot) =>
{
    if (IsMasked(item.TelegramBotToken)) item.TelegramBotToken = db.GetRemoteSettings().TelegramBotToken;
    var (ok, msg) = await bot.TestTelegramAsync(item);
    return Results.Ok(new { ok, message = msg });
});

app.MapPost("/api/remote/test-discord", async (RemoteSettingsItem item, AppDb db, RemoteBotService bot) =>
{
    if (IsMasked(item.DiscordBotToken)) item.DiscordBotToken = db.GetRemoteSettings().DiscordBotToken;
    var (ok, msg) = await bot.TestDiscordAsync(item);
    return Results.Ok(new { ok, message = msg });
});

// --- Handoff & Git ---
app.MapGet("/api/handoff/{projectId:long}", async (long projectId, AppDb db, HandoffService handoff, CancellationToken ct) =>
{
    var p = db.GetProject(projectId);
    if (p == null) return Results.NotFound();
    var content = await handoff.ReadHandoffAsync(p, ct);
    return Results.Ok(new { path = handoff.ResolveHandoffPath(p), content });
});

app.MapPut("/api/handoff/{projectId:long}", async (long projectId, HandoffDto dto, AppDb db, HandoffService handoff, CancellationToken ct) =>
{
    var p = db.GetProject(projectId);
    if (p == null) return Results.NotFound();
    await handoff.WriteHandoffAsync(p, dto.Content, ct);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/git/rollback", async (RollbackDto dto, AppDb db, GitService git, EventBus bus, CancellationToken ct) =>
{
    var p = db.GetProject(dto.ProjectId);
    if (p == null) return Results.NotFound();
    var (ok, output) = await git.RollbackToCommitAsync(p.WorkspacePath, dto.CommitHash, ct);
    bus.Publish("state_changed");
    return Results.Ok(new { ok, output });
});

// --- Export ---
app.MapGet("/api/export/markdown", (long? batchId, AppDb db) =>
{
    var tasks = db.GetTasks(batchId);
    var sb = new StringBuilder();
    sb.AppendLine("# AI Orchestrator — Test & Execution Report");
    sb.AppendLine();
    sb.AppendLine("| ID | Title | Agent | Model | Status | Verify | Retries | Duration (ms) | Error |");
    sb.AppendLine("|---:|---|---|---|---|---|---:|---:|---|");
    foreach (var t in tasks)
    {
        var err = (t.LastError ?? "").Replace("\n", " ").Replace("|", "/");
        if (err.Length > 80) err = err[..80] + "...";
        sb.AppendLine($"| {t.Id} | {t.Title.Replace("|", "/")} | {t.ActiveAgent ?? t.PreferredAgent} | {t.Model} | {t.Status} | {t.VerifyStatus} | {t.RetryCount} | {t.DurationMs} | {err} |");
    }
    return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/markdown", "orchestrator-report.md");
});

app.MapGet("/api/export/csv", (long? batchId, AppDb db) =>
{
    var tasks = db.GetTasks(batchId);
    var sb = new StringBuilder();
    sb.AppendLine("ID,Title,Agent,Model,Status,VerifyStatus,Retries,DurationMs,LastGitCommit,LastError");
    foreach (var t in tasks)
    {
        static string Esc(string? s) => $"\"{(s ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ")}\"";
        sb.AppendLine($"{t.Id},{Esc(t.Title)},{Esc(t.ActiveAgent ?? t.PreferredAgent)},{Esc(t.Model)},{Esc(t.Status)},{Esc(t.VerifyStatus)},{t.RetryCount},{t.DurationMs},{Esc(t.LastGitCommit)},{Esc(t.LastError)}");
    }
    return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "orchestrator-report.csv");
});

        var bus = app.Services.GetRequiredService<EventBus>();
        app.Lifetime.ApplicationStopping.Register(() => bus.CompleteAll());

        app.StartAsync().GetAwaiter().GetResult();

        if (args.Contains("--web", StringComparer.OrdinalIgnoreCase))
        {
            app.WaitForShutdownAsync().GetAwaiter().GetResult();
            return;
        }

        ApplicationConfiguration.Initialize();
        var form = new Form
        {
            Text = "AeroFlow AI Orchestrator",
            Width = 1380,
            Height = 880,
            StartPosition = FormStartPosition.CenterScreen
        };
        mainForm = form;

        var webView = new WebView2 { Dock = DockStyle.Fill };
        form.Controls.Add(webView);
        form.Load += async (_, _) =>
        {
            try
            {
                var userDataDir = Path.Combine(AppContext.BaseDirectory, "data", "webview2");
                Directory.CreateDirectory(userDataDir);
                var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, userDataDir);
                await webView.EnsureCoreWebView2Async(env);
                webView.Source = new Uri(url);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Không thể khởi tạo WebView2 ({ex.Message}).\nBạn vẫn có thể mở trình duyệt tại: {url}",
                    "AeroFlow AI Orchestrator",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        };
        form.FormClosing += (_, _) =>
        {
            form.Hide();
            bus.CompleteAll();
        };
        form.FormClosed += (_, _) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await app.StopAsync(cts.Token).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    Environment.Exit(0);
                }
            });
        };

        Application.Run(form);
    }

    private static IResult ServeEmbedded(System.Reflection.Assembly asm, string resourceName, string contentType)
    {
        var stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null) return Results.NotFound($"Missing embedded resource: {resourceName}");
        return Results.Stream(stream, contentType);
    }

    private static int GetAvailablePort(int preferred)
    {
        try
        {
            using var l = new TcpListener(IPAddress.Loopback, preferred);
            l.Start();
            l.Stop();
            return preferred;
        }
        catch
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }
    }
}

record BulkImportDto(long BatchId, string RawText, string? Separator, string? PreferredAgent, string? Model, string? VerifyCmd, bool RequireApproval);
record BatchControlDto(string? FailoverChain, int? QuotaWaitMinutes);
record ReorderDto(List<long> TaskIds);
record SwitchAgentDto(string AgentKey);
record FetchModelsDto(string Endpoint, string ApiKey);
record HandoffDto(string Content);
record RollbackDto(long ProjectId, string CommitHash);
