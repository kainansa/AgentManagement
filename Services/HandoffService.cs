using System.Text;
using ChatManagement.Models;

namespace ChatManagement.Services;

public class HandoffService
{
    public string ResolveHandoffPath(ProjectItem project)
    {
        if (Path.IsPathRooted(project.HandoffMdPath))
            return project.HandoffMdPath;
        return Path.Combine(project.WorkspacePath, project.HandoffMdPath);
    }

    public async Task<string> ReadHandoffAsync(ProjectItem project, CancellationToken ct = default)
    {
        var path = ResolveHandoffPath(project);
        if (!File.Exists(path)) return string.Empty;
        return await File.ReadAllTextAsync(path, ct);
    }

    public async Task WriteHandoffAsync(ProjectItem project, string content, CancellationToken ct = default)
    {
        var path = ResolveHandoffPath(project);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(path, content, Encoding.UTF8, ct);
    }

    public async Task AppendTaskUpdateAsync(
        ProjectItem project,
        TaskItem task,
        string agentName,
        string status,
        string summaryOrError,
        string? gitDiff,
        CancellationToken ct = default)
    {
        var existing = await ReadHandoffAsync(project, ct);
        var sb = new StringBuilder();
        if (string.IsNullOrWhiteSpace(existing))
        {
            sb.AppendLine($"# Project Handoff Log — {project.Name}");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine(existing.TrimEnd());
            sb.AppendLine();
        }

        sb.AppendLine($"## [{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Task #{task.Id}: {task.Title}");
        sb.AppendLine($"- **Agent:** `{agentName}` (`{task.Model}`)");
        sb.AppendLine($"- **Status:** `{status}` | **Verify:** `{task.VerifyStatus}`");
        if (!string.IsNullOrWhiteSpace(summaryOrError))
        {
            var trimmed = summaryOrError.Length > 1500 ? summaryOrError[..1500] + "\n... (truncated)" : summaryOrError;
            sb.AppendLine("- **Notes / Summary:**");
            sb.AppendLine("```");
            sb.AppendLine(trimmed);
            sb.AppendLine("```");
        }
        if (!string.IsNullOrWhiteSpace(gitDiff))
        {
            var diffLines = gitDiff.Split('\n').Take(40);
            sb.AppendLine("- **Recent Diff Preview:**");
            sb.AppendLine("```diff");
            sb.AppendLine(string.Join('\n', diffLines));
            sb.AppendLine("```");
        }

        await WriteHandoffAsync(project, sb.ToString(), ct);
    }

    public async Task<string> BuildCrossAgentPromptAsync(
        ProjectItem project,
        TaskItem task,
        string? recentDiff,
        CancellationToken ct = default)
    {
        var handoff = await ReadHandoffAsync(project, ct);
        if (string.IsNullOrWhiteSpace(handoff) && string.IsNullOrWhiteSpace(task.LastError) && string.IsNullOrWhiteSpace(recentDiff))
            return task.Prompt;

        var sb = new StringBuilder();
        sb.AppendLine("[CONTEXT HANDOFF FROM PREVIOUS SESSION / AGENT]");
        if (!string.IsNullOrWhiteSpace(handoff))
        {
            var tail = handoff.Length > 3000 ? "...\n" + handoff[^3000..] : handoff;
            sb.AppendLine("### Handoff Notes (`handoff.md`):");
            sb.AppendLine(tail);
        }
        if (!string.IsNullOrWhiteSpace(task.LastError))
        {
            sb.AppendLine("### Previous Error to Resolve:");
            sb.AppendLine(task.LastError);
        }
        if (!string.IsNullOrWhiteSpace(recentDiff))
        {
            var diffSnippet = recentDiff.Length > 1500 ? recentDiff[..1500] + "\n..." : recentDiff;
            sb.AppendLine("### Recent Git Diff:");
            sb.AppendLine(diffSnippet);
        }
        sb.AppendLine();
        sb.AppendLine("[CURRENT TASK]");
        sb.AppendLine(task.Prompt);
        return sb.ToString();
    }
}
