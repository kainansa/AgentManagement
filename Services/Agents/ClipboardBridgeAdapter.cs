using ChatManagement.Models;

namespace ChatManagement.Services.Agents;

public class ClipboardBridgeAdapter : IAgentAdapter
{
    public string Kind => "Manual";

    public async Task<AgentExecutionResult> ExecuteAsync(
        AgentConfigItem config,
        ProjectItem project,
        TaskItem task,
        string composedPrompt,
        CancellationToken ct)
    {
        if (Directory.Exists(project.WorkspacePath))
        {
            var bridgeFile = Path.Combine(project.WorkspacePath, ".cursor-bridge-prompt.md");
            await File.WriteAllTextAsync(bridgeFile, composedPrompt, ct);
        }

        var copiedToClipboard = TryCopyToClipboard(composedPrompt);
        var msg = copiedToClipboard
            ? "Prompt đã được copy vào Windows Clipboard và lưu tại .cursor-bridge-prompt.md. Hãy Ctrl+V vào Cursor/IDE rồi bấm 'Đã xong (IDE)'."
            : "Prompt đã được lưu tại .cursor-bridge-prompt.md trong thư mục dự án. Hãy copy từ file hoặc Task Inspector để dán vào Cursor/IDE rồi bấm 'Đã xong (IDE)'.";

        return new AgentExecutionResult(
            Success: false,
            RequiresManualCompletion: true,
            OutputText: msg
        );
    }

    private static bool TryCopyToClipboard(string text)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(text)) return false;
        try
        {
            var ok = false;
            var t = new Thread(() =>
            {
                try
                {
                    Clipboard.SetText(text);
                    ok = true;
                }
                catch { }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(1500);
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public Task<(bool Ok, string Message)> TestConnectionAsync(AgentConfigItem config, CancellationToken ct)
        => Task.FromResult((true, "Clipboard / Manual Bridge sẵn sàng (tự copy vào Windows Clipboard + ghi .cursor-bridge-prompt.md)."));
}
