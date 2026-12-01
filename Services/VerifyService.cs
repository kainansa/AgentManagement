using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ChatManagement.Services;

public record VerifyResult(bool Passed, int ExitCode, string Output);

public class VerifyService
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    public async Task<VerifyResult> RunVerifyAsync(string workspacePath, string command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new VerifyResult(true, 0, "No verify command configured.");

        if (!Directory.Exists(workspacePath))
            return new VerifyResult(false, -1, $"Workspace directory not found: {workspacePath}");

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            Arguments = isWindows ? $"/c {command}" : $"-c \"{command.Replace("\"", "\\\"")}\"",
            WorkingDirectory = workspacePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
                return new VerifyResult(false, -1, "Failed to start shell process for verification.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultTimeout);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
                var combined = $"{await stdoutTask}\n{await stderrTask}".Trim();
                return new VerifyResult(proc.ExitCode == 0, proc.ExitCode, combined);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new VerifyResult(false, -1, $"Verify command timed out after {DefaultTimeout.TotalMinutes} minutes and was terminated.");
            }
        }
        catch (Exception ex)
        {
            return new VerifyResult(false, -1, ex.Message);
        }
    }
}
