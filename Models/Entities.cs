namespace ChatManagement.Models;

public static class TaskStatuses
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Verifying = "Verifying";
    public const string WaitingQuota = "Waiting_Quota";
    public const string WaitingApproval = "Waiting_Approval";
    public const string WaitingManual = "Waiting_Manual";
    public const string Done = "Done";
    public const string Failed = "Failed";
    public const string Blocked = "Blocked";
    public const string Skipped = "Skipped";
}

public class ProjectItem
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string WorkspacePath { get; set; } = string.Empty;
    public string VerifyCmdDefault { get; set; } = string.Empty;
    public string HandoffMdPath { get; set; } = "handoff.md";
    public bool GitAutoCheckpoint { get; set; } = true;
    public string AntigravityProjectId { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}

public class BatchItem
{
    public long Id { get; set; }
    public long ProjectId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "Idle"; // Idle, Running, Paused, Waiting_Quota, Completed
    public string FailoverChain { get; set; } = "antigravity,claude-cli,direct-api";
    public int QuotaWaitMinutes { get; set; } = 300; // Default 5h = 300m
    public string? QuotaResumeAt { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public class TaskItem
{
    public long Id { get; set; }
    public long BatchId { get; set; }
    public int OrderIndex { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string PreferredAgent { get; set; } = "antigravity";
    public string Model { get; set; } = "flash";
    public long? DependsOnTaskId { get; set; }
    public bool RequireApproval { get; set; }
    public string VerifyCmd { get; set; } = string.Empty;
    public string Status { get; set; } = TaskStatuses.Queued;
    public string VerifyStatus { get; set; } = "None"; // None, Passed, Failed
    public int RetryCount { get; set; }
    public int MaxRetries { get; set; } = 2;
    public string? ActiveAgent { get; set; }
    public string? LastError { get; set; }
    public string? LastSummary { get; set; }
    public string? LastGitCommit { get; set; }
    public long DurationMs { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public class TaskRunItem
{
    public long Id { get; set; }
    public long TaskId { get; set; }
    public string AgentName { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? ConversationId { get; set; }
    public string StartedAt { get; set; } = string.Empty;
    public string? FinishedAt { get; set; }
    public string? GitCommitBefore { get; set; }
    public string? GitCommitAfter { get; set; }
    public string? GitDiff { get; set; }
    public string? OutputText { get; set; }
    public string? VerifyOutput { get; set; }
    public string? ErrorType { get; set; }
    public string? ErrorLog { get; set; }
    public bool Success { get; set; }
}

public class QuotaEventItem
{
    public long Id { get; set; }
    public string AgentName { get; set; } = string.Empty;
    public long? AffectedTaskId { get; set; }
    public string TriggeredAt { get; set; } = string.Empty;
    public string ResumeAt { get; set; } = string.Empty;
    public string? ResumedAt { get; set; }
    public string ActionTaken { get; set; } = string.Empty;
}

public class PromptTemplateItem
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public string Content { get; set; } = string.Empty;
    public string DefaultVerifyCmd { get; set; } = string.Empty;
}

public class AgentConfigItem
{
    public string Key { get; set; } = string.Empty; // antigravity, claude-cli, gemini-cli, direct-api, manual-bridge
    public string DisplayName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // Antigravity, Cli, Api, Manual
    public bool Enabled { get; set; } = true;
    public string EndpointOrCommand { get; set; } = string.Empty;
    public string ApiKeyOrToken { get; set; } = string.Empty;
    public string DefaultModel { get; set; } = string.Empty;
    public string ExtraJson { get; set; } = "{}";
}

public class RemoteSettingsItem
{
    public bool TelegramEnabled { get; set; }
    public string TelegramBotToken { get; set; } = string.Empty;
    public string TelegramAllowedChatId { get; set; } = string.Empty;
    public bool DiscordEnabled { get; set; }
    public string DiscordBotToken { get; set; } = string.Empty;
    public string DiscordChannelId { get; set; } = string.Empty;
    public string DiscordAllowedUserId { get; set; } = string.Empty;
}
