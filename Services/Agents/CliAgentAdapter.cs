using System.Diagnostics;
using System.Runtime.InteropServices;
using ChatManagement.Models;

namespace ChatManagement.Services.Agents;

public class CliAgentAdapter : IAgentAdapter
{
    public string Kind => "Cli";

    public async Task<AgentExecutionResult> ExecuteAsync(
        AgentConfigItem config,
        ProjectItem project,
        TaskItem task,
        string composedPrompt,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.EndpointOrCommand))
            return new AgentExecutionResult(false, ErrorType: "ConfigError", ErrorMessage: "CLI command template is empty.");

        var workDir = Directory.Exists(project.WorkspacePath) ? project.WorkspacePath : Directory.GetCurrentDirectory();
        var promptFile = Path.Combine(Path.GetTempPath(), $"agy_prompt_{task.Id}_{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(promptFile, composedPrompt, ct);

        try
        {
            var tokens = SplitCommandLine(config.EndpointOrCommand);
            if (tokens.Count == 0)
                return new AgentExecutionResult(false, ErrorType: "ConfigError", ErrorMessage: "Invalid CLI command.");

            var modelVal = string.IsNullOrWhiteSpace(task.Model) ? config.DefaultModel : task.Model;
            var hasPromptPlaceholder = tokens.Any(t => t.Contains("{prompt}", StringComparison.Ordinal));

            var psi = new ProcessStartInfo
            {
                FileName = tokens[0],
                WorkingDirectory = workDir,
                RedirectStandardInput = !hasPromptPlaceholder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            for (var i = 1; i < tokens.Count; i++)
            {
                var arg = tokens[i]
                    .Replace("{prompt}", composedPrompt)
                    .Replace("{prompt_file}", promptFile)
                    .Replace("{model}", modelVal);
                psi.ArgumentList.Add(arg);
            }

            if (!string.IsNullOrWhiteSpace(config.ApiKeyOrToken))
            {
                psi.Environment["ANTHROPIC_API_KEY"] = config.ApiKeyOrToken;
                psi.Environment["GEMINI_API_KEY"] = config.ApiKeyOrToken;
                psi.Environment["OPENAI_API_KEY"] = config.ApiKeyOrToken;
            }

            using var proc = Process.Start(psi);
            if (proc == null)
                return new AgentExecutionResult(false, ErrorType: "ProcessError", ErrorMessage: "Could not start CLI process.");

            if (!hasPromptPlaceholder)
            {
                await proc.StandardInput.WriteAsync(composedPrompt);
                proc.StandardInput.Close();
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var combined = $"{stdout}\n{stderr}".Trim();

            if (QuotaDetector.IsQuotaError(combined))
            {
                return new AgentExecutionResult(false, QuotaExceeded: true, OutputText: stdout, ErrorType: "QuotaLimit", ErrorMessage: combined);
            }

            if (proc.ExitCode != 0)
            {
                return new AgentExecutionResult(false, OutputText: stdout, ErrorType: $"ExitCode_{proc.ExitCode}", ErrorMessage: combined);
            }

            return new AgentExecutionResult(true, OutputText: stdout);
        }
        catch (Exception ex)
        {
            return new AgentExecutionResult(false, ErrorType: "CliException", ErrorMessage: ex.Message);
        }
        finally
        {
            try { if (File.Exists(promptFile)) File.Delete(promptFile); } catch { /* ignore */ }
        }
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(AgentConfigItem config, CancellationToken ct)
    {
        var tokens = SplitCommandLine(config.EndpointOrCommand);
        var binary = tokens.FirstOrDefault() ?? "";
        if (string.IsNullOrWhiteSpace(binary)) return (false, "Chưa cấu hình lệnh CLI.");

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var psiWhere = new ProcessStartInfo
        {
            FileName = isWindows ? "where" : "which",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psiWhere.ArgumentList.Add(binary);

        try
        {
            using var p = Process.Start(psiWhere);
            if (p == null) return (false, "Cannot check CLI binary.");
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
                return (false, $"Không tìm thấy CLI '{binary}' trong PATH. Hãy cài đặt CLI trước.");

            // Also test --version to verify binary runs
            var psiVer = new ProcessStartInfo
            {
                FileName = binary,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psiVer.ArgumentList.Add("--version");
            using var pv = Process.Start(psiVer);
            string verOut = "";
            if (pv != null)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    verOut = (await pv.StandardOutput.ReadToEndAsync(cts.Token)).Trim();
                    await pv.WaitForExitAsync(cts.Token);
                }
                catch { try { pv.Kill(true); } catch { } }
            }

            var authNote = string.IsNullOrWhiteSpace(config.ApiKeyOrToken)
                ? "Đang dùng OAuth/đăng nhập sẵn của CLI (chưa điền API Key riêng)."
                : "Đã cấu hình API Key.";
            return (true, $"CLI sẵn sàng: {output.Split('\n')[0].Trim()} ({verOut}). {authNote}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static List<string> SplitCommandLine(string cmd)
    {
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var ch in cmd.Trim())
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0) { list.Add(current.ToString()); current.Clear(); }
            }
            else current.Append(ch);
        }
        if (current.Length > 0) list.Add(current.ToString());
        return list;
    }
}
