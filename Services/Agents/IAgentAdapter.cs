using ChatManagement.Models;

namespace ChatManagement.Services.Agents;

public record AgentExecutionResult(
    bool Success,
    bool QuotaExceeded = false,
    bool RequiresManualCompletion = false,
    string? OutputText = null,
    string? ConversationId = null,
    string? ErrorType = null,
    string? ErrorMessage = null
);

public interface IAgentAdapter
{
    string Kind { get; }
    Task<AgentExecutionResult> ExecuteAsync(
        AgentConfigItem config,
        ProjectItem project,
        TaskItem task,
        string composedPrompt,
        CancellationToken ct);

    Task<(bool Ok, string Message)> TestConnectionAsync(AgentConfigItem config, CancellationToken ct);
}

public static class QuotaDetector
{
    private static readonly string[] QuotaMarkers =
    [
        "rate_limit_exceeded",
        "rate limit exceeded",
        "too many requests",
        "insufficient_quota",
        "quota exceeded",
        "usage limit reached",
        "5-hour limit",
        "credit balance is too low",
        "resource_exhausted",
        "http 429",
        "http_429",
        "\"code\": 429"
    ];

    public static bool IsQuotaError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lower = text.ToLowerInvariant();
        return QuotaMarkers.Any(m => lower.Contains(m));
    }
}
