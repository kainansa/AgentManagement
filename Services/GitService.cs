using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ChatManagement.Services;

public record GitCheckpointResult(bool Success, string? CommitHash, string Output);

public partial class GitService
{
    [GeneratedRegex("^[0-9a-fA-F]{4,40}$")]
    private static partial Regex CommitHashRegex();

    public async Task<string?> GetCurrentCommitAsync(string workspacePath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(workspacePath, ["rev-parse", "--short", "HEAD"], ct);
        return code == 0 ? stdout.Trim() : null;
    }

    public async Task<string> GetWorkingDiffAsync(string workspacePath, string? fromCommit = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(fromCommit) && CommitHashRegex().IsMatch(fromCommit.Trim()))
        {
            var (c1, out1, _) = await RunGitAsync(workspacePath, ["diff", fromCommit.Trim(), "HEAD"], ct);
            if (c1 == 0 && !string.IsNullOrWhiteSpace(out1)) return out1;
        }
        var (code, stdout, _) = await RunGitAsync(workspacePath, ["diff"], ct);
        return code == 0 ? stdout : string.Empty;
    }

    public async Task<string> GetStatusSummaryAsync(string workspacePath, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(workspacePath, ["status", "--short"], ct);
        return code == 0 ? stdout.Trim() : string.Empty;
    }

    public async Task<GitCheckpointResult> CreateCheckpointAsync(string workspacePath, string message, CancellationToken ct = default)
    {
        var status = await GetStatusSummaryAsync(workspacePath, ct);
        if (string.IsNullOrWhiteSpace(status))
        {
            var head = await GetCurrentCommitAsync(workspacePath, ct);
            return new GitCheckpointResult(true, head, "Working tree clean; no new commit needed.");
        }

        await RunGitAsync(workspacePath, ["add", "-A"], ct);
        var safeMsg = message.Replace("\r", " ").Replace("\n", " ");
        var (code, stdout, stderr) = await RunGitAsync(workspacePath, ["commit", "-m", safeMsg], ct);
        if (code != 0)
        {
            return new GitCheckpointResult(false, null, $"{stdout}\n{stderr}".Trim());
        }
        var newHash = await GetCurrentCommitAsync(workspacePath, ct);
        return new GitCheckpointResult(true, newHash, stdout.Trim());
    }

    public async Task<(bool Success, string Output)> RollbackToCommitAsync(string workspacePath, string commitHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commitHash) || !CommitHashRegex().IsMatch(commitHash.Trim()))
            return (false, "Invalid commit hash format.");

        var (code, stdout, stderr) = await RunGitAsync(workspacePath, ["reset", "--hard", commitHash.Trim()], ct);
        return (code == 0, $"{stdout}\n{stderr}".Trim());
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(string workspacePath, string[] args, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return (-1, string.Empty, "Workspace directory does not exist.");

        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workspacePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, string.Empty, "Failed to start git process.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }
}
