using System.Diagnostics;
using ChatManagement.Data;
using ChatManagement.Models;
using ChatManagement.Services.Agents;

namespace ChatManagement.Services;

public class OrchestratorService : BackgroundService
{
    private readonly AppDb _db;
    private readonly GitService _git;
    private readonly HandoffService _handoff;
    private readonly VerifyService _verify;
    private readonly EventBus _events;
    private readonly IEnumerable<IAgentAdapter> _adapters;
    private readonly ILogger<OrchestratorService> _logger;

    public Func<string, long?, bool, Task>? OnRemoteNotify { get; set; }

    public OrchestratorService(
        AppDb db,
        GitService git,
        HandoffService handoff,
        VerifyService verify,
        EventBus events,
        IEnumerable<IAgentAdapter> adapters,
        ILogger<OrchestratorService> logger)
    {
        _db = db;
        _git = git;
        _handoff = handoff;
        _verify = verify;
        _events = events;
        _adapters = adapters;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Reset any stale Running/Verifying tasks from a previous unclean exit
        foreach (var t in _db.GetTasks().Where(x => x.Status is TaskStatuses.Running or TaskStatuses.Verifying))
        {
            t.Status = TaskStatuses.Queued;
            _db.UpdateTask(t);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Orchestrator tick error");
            }

            await Task.Delay(1500, stoppingToken);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var batches = _db.GetBatches();

        // 1. Check Waiting_Quota batches for 5h auto-resume
        foreach (var b in batches.Where(x => x.Status == "Waiting_Quota" && !string.IsNullOrWhiteSpace(x.QuotaResumeAt)))
        {
            if (DateTime.TryParse(b.QuotaResumeAt, out var resumeAt) && DateTime.UtcNow >= resumeAt.ToUniversalTime())
            {
                var tasks = _db.GetTasks(b.Id);
                foreach (var t in tasks.Where(x => x.Status == TaskStatuses.WaitingQuota))
                {
                    t.Status = TaskStatuses.Queued;
                    _db.UpdateTask(t);
                }
                _db.UpdateBatchStatus(b.Id, "Running", null);
                _events.Publish("quota_resumed", new { batchId = b.Id });
                await NotifyRemoteAsync($"✅ Hết thời gian chờ Quota 5h! Batch #{b.Id} ({b.Title}) đã tự động chạy tiếp.", null, false);
            }
        }

        // 2. Process Running batches
        var activeBatch = batches.FirstOrDefault(b => b.Status == "Running");
        if (activeBatch == null) return;

        var project = _db.GetProject(activeBatch.ProjectId);
        if (project == null) return;

        var allTasks = _db.GetTasks(activeBatch.Id);
        var nextTask = PickNextRunnableTask(allTasks);

        if (nextTask == null)
        {
            // Check if any are still waiting approval/manual/quota
            var hasWaiting = allTasks.Any(t => t.Status is TaskStatuses.WaitingApproval or TaskStatuses.WaitingManual or TaskStatuses.WaitingQuota or TaskStatuses.Queued);
            if (!hasWaiting)
            {
                _db.UpdateBatchStatus(activeBatch.Id, "Completed");
                _events.Publish("batch_completed", new { batchId = activeBatch.Id });
                var doneCount = allTasks.Count(t => t.Status == TaskStatuses.Done);
                var failCount = allTasks.Count(t => t.Status is TaskStatuses.Failed or TaskStatuses.Blocked);
                await NotifyRemoteAsync($"🎉 Hoàn thành Batch #{activeBatch.Id}: {doneCount} Done, {failCount} Failed/Blocked.", null, false);
            }
            return;
        }

        // Check approval gate
        if (nextTask.RequireApproval && nextTask.Status == TaskStatuses.Queued)
        {
            nextTask.Status = TaskStatuses.WaitingApproval;
            _db.UpdateTask(nextTask);
            _events.Publish("task_updated", nextTask);
            await NotifyRemoteAsync($"⏸️ Task #{nextTask.Id} \"{nextTask.Title}\" đang chờ bạn duyệt (Approval Gate).", nextTask.Id, true);
            return;
        }

        await ExecuteTaskAsync(project, activeBatch, nextTask, ct);
    }

    private TaskItem? PickNextRunnableTask(List<TaskItem> tasks)
    {
        var byId = tasks.ToDictionary(t => t.Id);
        foreach (var t in tasks.Where(t => t.Status == TaskStatuses.Queued))
        {
            if (t.DependsOnTaskId.HasValue && byId.TryGetValue(t.DependsOnTaskId.Value, out var parent))
            {
                if (parent.Status is TaskStatuses.Failed or TaskStatuses.Blocked or TaskStatuses.Skipped)
                {
                    t.Status = TaskStatuses.Skipped;
                    t.LastError = $"Skipped because dependency Task #{parent.Id} is {parent.Status}.";
                    _db.UpdateTask(t);
                    _events.Publish("task_updated", t);
                    continue;
                }
                if (parent.Status != TaskStatuses.Done)
                {
                    continue; // wait for dependency
                }
            }
            return t;
        }
        return null;
    }

    private async Task ExecuteTaskAsync(ProjectItem project, BatchItem batch, TaskItem task, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        task.Status = TaskStatuses.Running;
        _db.UpdateTask(task);
        _events.Publish("task_updated", task);

        var gitBefore = await _git.GetCurrentCommitAsync(project.WorkspacePath, ct);
        var recentDiff = await _git.GetWorkingDiffAsync(project.WorkspacePath, gitBefore, ct);
        var composedPrompt = await _handoff.BuildCrossAgentPromptAsync(project, task, recentDiff, ct);

        var agentChain = BuildAgentChain(task.PreferredAgent, batch.FailoverChain);
        var configs = _db.GetAgentConfigs().ToDictionary(c => c.Key, StringComparer.OrdinalIgnoreCase);

        AgentExecutionResult? finalResult = null;
        string usedAgentKey = task.PreferredAgent;
        bool allQuotaExceeded = false;

        foreach (var agentKey in agentChain)
        {
            if (!configs.TryGetValue(agentKey, out var cfg) || !cfg.Enabled) continue;
            var adapter = _adapters.FirstOrDefault(a => a.Kind.Equals(cfg.Kind, StringComparison.OrdinalIgnoreCase));
            if (adapter == null) continue;

            usedAgentKey = cfg.Key;
            task.ActiveAgent = cfg.Key;
            _db.UpdateTask(task);
            _events.Publish("task_updated", task);

            finalResult = await adapter.ExecuteAsync(cfg, project, task, composedPrompt, ct);

            if (finalResult.RequiresManualCompletion)
            {
                sw.Stop();
                task.Status = TaskStatuses.WaitingManual;
                task.LastSummary = finalResult.OutputText;
                task.DurationMs += sw.ElapsedMilliseconds;
                _db.UpdateTask(task);
                _events.Publish("task_updated", task);
                await NotifyRemoteAsync($"📋 Task #{task.Id} \"{task.Title}\" đã copy vào Clipboard Bridge (.cursor-bridge-prompt.md). Hãy chạy trên IDE rồi bấm Done.", task.Id, true);
                return;
            }

            if (finalResult.QuotaExceeded)
            {
                allQuotaExceeded = true;
                _logger.LogWarning("Agent {Agent} hit quota limit on Task #{Id}. Trying failover...", cfg.Key, task.Id);
                await NotifyRemoteAsync($"⚠️ Agent `{cfg.Key}` chạm giới hạn quota trên Task #{task.Id}. Đang thử chuyển sang Agent dự phòng...", task.Id, false);
                continue;
            }

            allQuotaExceeded = false;
            break;
        }

        if (finalResult == null && !allQuotaExceeded)
        {
            sw.Stop();
            task.Status = TaskStatuses.Blocked;
            task.LastError = "Không có Agent nào đang Bật (Enabled) trong chuỗi FailoverChain.";
            task.DurationMs += sw.ElapsedMilliseconds;
            _db.UpdateTask(task);
            _db.UpdateBatchStatus(batch.Id, "Paused");
            _events.Publish("task_updated", task);
            await NotifyRemoteAsync($"⚠️ Task #{task.Id} \"{task.Title}\" bị BLOCKED: Không có Agent nào đang Bật trong FailoverChain.", task.Id, true);
            return;
        }

        if (allQuotaExceeded)
        {
            // Trigger 5h Quota Watchdog
            var resumeAt = DateTime.UtcNow.AddMinutes(batch.QuotaWaitMinutes);
            task.Status = TaskStatuses.WaitingQuota;
            task.LastError = finalResult?.ErrorMessage ?? "All configured agents hit quota limit.";
            _db.UpdateTask(task);
            _db.UpdateBatchStatus(batch.Id, "Waiting_Quota", resumeAt.ToString("o"));
            _db.InsertQuotaEvent(new QuotaEventItem
            {
                AgentName = usedAgentKey,
                AffectedTaskId = task.Id,
                TriggeredAt = DateTime.UtcNow.ToString("o"),
                ResumeAt = resumeAt.ToString("o"),
                ActionTaken = $"Paused batch #{batch.Id} for {batch.QuotaWaitMinutes}m"
            });
            _events.Publish("quota_triggered", new { batchId = batch.Id, taskId = task.Id, resumeAt });
            await NotifyRemoteAsync($"⏳ Hết lưu lượng trên toàn bộ Agent! Đã tạm dừng Batch #{batch.Id} và đếm ngược tới {resumeAt.ToLocalTime():HH:mm dd/MM} để tự chạy tiếp.", task.Id, true);
            return;
        }

        // Run Verify Gate if agent succeeded
        string? verifyOut = null;
        bool overallSuccess = finalResult.Success;
        var verifyCmd = !string.IsNullOrWhiteSpace(task.VerifyCmd) ? task.VerifyCmd : project.VerifyCmdDefault;

        if (overallSuccess && !string.IsNullOrWhiteSpace(verifyCmd))
        {
            task.Status = TaskStatuses.Verifying;
            _db.UpdateTask(task);
            _events.Publish("task_updated", task);

            var vRes = await _verify.RunVerifyAsync(project.WorkspacePath, verifyCmd, ct);
            verifyOut = vRes.Output;
            task.VerifyStatus = vRes.Passed ? "Passed" : "Failed";
            if (!vRes.Passed)
            {
                overallSuccess = false;
                finalResult = finalResult with
                {
                    Success = false,
                    ErrorType = "VerifyFailed",
                    ErrorMessage = $"Verify command `{verifyCmd}` failed (exit {vRes.ExitCode}):\n{vRes.Output}"
                };
            }
        }
        else if (overallSuccess)
        {
            task.VerifyStatus = "Passed";
        }

        sw.Stop();
        var diff = await _git.GetWorkingDiffAsync(project.WorkspacePath, gitBefore, ct);
        string? gitAfter = gitBefore;

        if (overallSuccess)
        {
            if (project.GitAutoCheckpoint)
            {
                var cp = await _git.CreateCheckpointAsync(project.WorkspacePath, $"chore(auto): task #{task.Id} - {task.Title}", ct);
                if (cp.Success && !string.IsNullOrWhiteSpace(cp.CommitHash))
                {
                    gitAfter = cp.CommitHash;
                    task.LastGitCommit = cp.CommitHash;
                }
            }

            task.Status = TaskStatuses.Done;
            task.LastError = null;
            task.LastSummary = finalResult.OutputText;
            task.DurationMs += sw.ElapsedMilliseconds;
            _db.UpdateTask(task);
            await _handoff.AppendTaskUpdateAsync(project, task, usedAgentKey, task.Status, finalResult.OutputText ?? "", diff, ct);
        }
        else
        {
            task.LastError = finalResult.ErrorMessage;
            task.LastSummary = finalResult.OutputText;
            task.DurationMs += sw.ElapsedMilliseconds;

            if (task.RetryCount < task.MaxRetries)
            {
                task.RetryCount++;
                task.Status = TaskStatuses.Queued; // auto-retry on next tick
            }
            else
            {
                task.Status = TaskStatuses.Blocked;
                _db.UpdateBatchStatus(batch.Id, "Paused");
                await NotifyRemoteAsync($"❌ Task #{task.Id} \"{task.Title}\" bị BLOCKED sau {task.RetryCount} lần retry.\nLỗi: {Truncate(task.LastError, 300)}", task.Id, true);
            }
            _db.UpdateTask(task);
            await _handoff.AppendTaskUpdateAsync(project, task, usedAgentKey, task.Status, task.LastError ?? "", diff, ct);
        }

        _db.InsertTaskRun(new TaskRunItem
        {
            TaskId = task.Id,
            AgentName = usedAgentKey,
            Model = task.Model,
            ConversationId = finalResult.ConversationId,
            StartedAt = DateTime.UtcNow.AddMilliseconds(-sw.ElapsedMilliseconds).ToString("o"),
            FinishedAt = DateTime.UtcNow.ToString("o"),
            GitCommitBefore = gitBefore,
            GitCommitAfter = gitAfter,
            GitDiff = diff,
            OutputText = finalResult.OutputText,
            VerifyOutput = verifyOut,
            ErrorType = finalResult.ErrorType,
            ErrorLog = finalResult.ErrorMessage,
            Success = overallSuccess
        });

        _events.Publish("task_updated", task);
    }

    private static List<string> BuildAgentChain(string preferred, string failoverCsv)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferred)) list.Add(preferred.Trim());
        foreach (var part in failoverCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!list.Contains(part, StringComparer.OrdinalIgnoreCase))
                list.Add(part);
        }
        return list;
    }

    public async Task<bool> ApproveTaskAsync(long taskId)
    {
        var t = _db.GetTask(taskId);
        if (t == null) return false;
        t.RequireApproval = false;
        t.Status = TaskStatuses.Queued;
        _db.UpdateTask(t);
        _events.Publish("task_updated", t);
        return true;
    }

    public async Task<bool> MarkManualDoneAsync(long taskId)
    {
        var t = _db.GetTask(taskId);
        if (t == null) return false;
        var batch = _db.GetBatch(t.BatchId);
        var project = batch != null ? _db.GetProject(batch.ProjectId) : null;
        if (project != null && project.GitAutoCheckpoint)
        {
            var cp = await _git.CreateCheckpointAsync(project.WorkspacePath, $"chore(manual): task #{t.Id} - {t.Title}");
            if (cp.Success) t.LastGitCommit = cp.CommitHash;
        }
        t.Status = TaskStatuses.Done;
        t.VerifyStatus = "Passed";
        _db.UpdateTask(t);
        _events.Publish("task_updated", t);
        return true;
    }

    private async Task NotifyRemoteAsync(string text, long? taskId, bool withButtons)
    {
        if (OnRemoteNotify != null)
        {
            try { await OnRemoteNotify(text, taskId, withButtons); }
            catch (Exception ex) { _logger.LogWarning(ex, "Remote notify failed"); }
        }
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "...");
}
