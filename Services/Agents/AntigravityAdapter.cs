using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ChatManagement.Models;

namespace ChatManagement.Services.Agents;

public class AntigravityAdapter : IAgentAdapter
{
    private readonly HttpClient _http;

    public AntigravityAdapter(IHttpClientFactory factory)
    {
        _http = factory.CreateClient("AgentHttp");
    }

    public string Kind => "Antigravity";

    public async Task<AgentExecutionResult> ExecuteAsync(
        AgentConfigItem config,
        ProjectItem project,
        TaskItem task,
        string composedPrompt,
        CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(config.EndpointOrCommand);
        var csrf = string.IsNullOrWhiteSpace(config.ApiKeyOrToken)
            ? Environment.GetEnvironmentVariable("ANTIGRAVITY_CSRF_TOKEN") ?? ""
            : config.ApiKeyOrToken;

        var model = string.IsNullOrWhiteSpace(task.Model) ? config.DefaultModel : task.Model;
        if (string.IsNullOrWhiteSpace(model)) model = "flash";

        var promptWithWorkspace = !string.IsNullOrWhiteSpace(project.WorkspacePath)
            ? $"[WORKSPACE DIRECTORY: {project.WorkspacePath}]\n\n{composedPrompt}"
            : composedPrompt;

        var agyProjId = !string.IsNullOrWhiteSpace(project.AntigravityProjectId)
            ? project.AntigravityProjectId.Trim()
            : Environment.GetEnvironmentVariable("ANTIGRAVITY_PROJECT_ID");

        object payload = !string.IsNullOrWhiteSpace(agyProjId)
            ? new
            {
                projectId = agyProjId,
                title = $"[Auto] #{task.Id}: {task.Title}",
                model,
                tags = new[] { "orchestrator" },
                prompt = new[] { new { text = promptWithWorkspace } }
            }
            : new
            {
                title = $"[Auto] #{task.Id}: {task.Title}",
                model,
                tags = new[] { "orchestrator" },
                prompt = new[] { new { text = promptWithWorkspace } }
            };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/product.v1.ConversationService/CreateConversation");
        req.Headers.Add("Connect-Protocol-Version", "1");
        if (!string.IsNullOrWhiteSpace(csrf))
            req.Headers.Add("x-antigravity-csrf-token", csrf);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if ((int)resp.StatusCode == 429 || QuotaDetector.IsQuotaError(body))
            {
                return new AgentExecutionResult(false, QuotaExceeded: true, ErrorType: "QuotaLimit", ErrorMessage: body);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new AgentExecutionResult(false, ErrorType: $"HTTP_{(int)resp.StatusCode}", ErrorMessage: body);
            }

            string? convId = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("conversation", out var conv) &&
                    conv.TryGetProperty("id", out var idEl))
                {
                    convId = idEl.GetString();
                }
            }
            catch { /* ignore parse failure */ }

            // Poll conversation state until IDLE or ERROR
            if (!string.IsNullOrWhiteSpace(convId))
            {
                var poll = await PollConversationCompletionAsync(baseUrl, csrf, convId, ct);
                if (!poll.Success)
                {
                    return new AgentExecutionResult(
                        false,
                        QuotaExceeded: QuotaDetector.IsQuotaError(poll.ErrorMessage),
                        ConversationId: convId,
                        ErrorType: poll.ErrorType ?? "AntigravityError",
                        ErrorMessage: poll.ErrorMessage);
                }
                return new AgentExecutionResult(true, OutputText: poll.OutputText, ConversationId: convId);
            }

            return new AgentExecutionResult(true, OutputText: body, ConversationId: convId);
        }
        catch (Exception ex)
        {
            return new AgentExecutionResult(false, QuotaExceeded: QuotaDetector.IsQuotaError(ex.Message), ErrorType: "ConnectionError", ErrorMessage: ex.Message);
        }
    }

    private async Task<(bool Success, string? OutputText, string? ErrorType, string? ErrorMessage)> PollConversationCompletionAsync(string baseUrl, string csrf, string convId, CancellationToken ct)
    {
        var sawRunning = false;
        for (var i = 0; i < 120; i++) // up to ~4 minutes
        {
            await Task.Delay(2000, ct);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/product.v1.ConversationService/GetConversation");
                req.Headers.Add("Connect-Protocol-Version", "1");
                if (!string.IsNullOrWhiteSpace(csrf))
                    req.Headers.Add("x-antigravity-csrf-token", csrf);
                req.Content = JsonContent.Create(new { conversationId = convId });

                using var resp = await _http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, null, $"GetConversation_HTTP_{(int)resp.StatusCode}", text);
                }

                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("conversation", out var wrapped)) root = wrapped;

                if (root.TryGetProperty("state", out var state))
                {
                    var runState = state.TryGetProperty("runState", out var rs) ? rs.GetString()
                                 : (state.TryGetProperty("status", out var st) ? st.GetString() : null);
                    var summary = state.TryGetProperty("summary", out var sm) ? sm.GetString() : null;

                    if (runState is not null && runState.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, null, "AntigravityRunError", summary ?? text);
                    }

                    if (runState is not null && runState.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                    {
                        sawRunning = true;
                        continue;
                    }

                    if (runState is not null &&
                        (runState.Contains("IDLE", StringComparison.OrdinalIgnoreCase) ||
                         runState.Contains("DONE", StringComparison.OrdinalIgnoreCase) ||
                         runState.Contains("COMPLETED", StringComparison.OrdinalIgnoreCase) ||
                         runState.Contains("CANCELLING", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (sawRunning || i >= 1)
                        {
                            var msg = !string.IsNullOrWhiteSpace(summary)
                                ? summary
                                : $"Completed in Antigravity ({convId}).";
                            return (true, msg, null, null);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                return (false, null, "PollException", ex.Message);
            }
        }
        return (false, null, "PollTimeout", $"Timed out waiting for Antigravity conversation {convId} to finish.");
    }

    public async Task<(bool Ok, List<object> Projects, string Message)> ListAntigravityProjectsAsync(AgentConfigItem config, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(config.EndpointOrCommand);
        var csrf = string.IsNullOrWhiteSpace(config.ApiKeyOrToken)
            ? Environment.GetEnvironmentVariable("ANTIGRAVITY_CSRF_TOKEN") ?? ""
            : config.ApiKeyOrToken;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/product.v1.ConversationService/ListConversations");
        req.Headers.Add("Connect-Protocol-Version", "1");
        if (!string.IsNullOrWhiteSpace(csrf))
            req.Headers.Add("x-antigravity-csrf-token", csrf);
        req.Content = new StringContent("{\"pageSize\":50,\"includeArchived\":false}", Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (false, new List<object>(), $"HTTP {(int)resp.StatusCode}: {body}");

            using var doc = JsonDocument.Parse(body);
            var map = new Dictionary<string, string>();
            if (doc.RootElement.TryGetProperty("conversations", out var convs))
            {
                foreach (var c in convs.EnumerateArray())
                {
                    var pid = c.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("projectId", out var pEl)
                        ? pEl.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(pid) || map.ContainsKey(pid)) continue;
                    var title = c.TryGetProperty("annotations", out var ann) && ann.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(title) && c.TryGetProperty("state", out var st) && st.TryGetProperty("summary", out var sEl))
                        title = sEl.GetString();
                    map[pid] = title ?? pid;
                }
            }
            var list = map.Select(kv => (object)new { projectId = kv.Key, sampleTitle = kv.Value }).ToList();
            return (true, list, $"Tìm thấy {list.Count} Antigravity Project.");
        }
        catch (Exception ex)
        {
            return (false, new List<object>(), ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(AgentConfigItem config, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(config.EndpointOrCommand);
        var csrf = string.IsNullOrWhiteSpace(config.ApiKeyOrToken)
            ? Environment.GetEnvironmentVariable("ANTIGRAVITY_CSRF_TOKEN") ?? ""
            : config.ApiKeyOrToken;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/product.v1.ConversationService/ListConversations");
        req.Headers.Add("Connect-Protocol-Version", "1");
        if (!string.IsNullOrWhiteSpace(csrf))
            req.Headers.Add("x-antigravity-csrf-token", csrf);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? (true, $"Connected to Antigravity at {baseUrl}")
                : (false, $"HTTP {(int)resp.StatusCode}: {body}");
        }
        catch (Exception ex)
        {
            return (false, $"Connection failed ({baseUrl}): {ex.Message}");
        }
    }

    private static string NormalizeBaseUrl(string endpoint)
    {
        var ep = string.IsNullOrWhiteSpace(endpoint) ? "127.0.0.1:42069" : endpoint.Trim();
        if (!ep.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !ep.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            ep = $"http://{ep}";
        }
        return ep.TrimEnd('/');
    }
}
