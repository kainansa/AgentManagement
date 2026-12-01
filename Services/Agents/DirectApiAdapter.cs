using System.Text;
using System.Text.Json;
using ChatManagement.Models;

namespace ChatManagement.Services.Agents;

public class DirectApiAdapter : IAgentAdapter
{
    private readonly HttpClient _http;

    public DirectApiAdapter(IHttpClientFactory factory)
    {
        _http = factory.CreateClient("AgentHttp");
    }

    public string Kind => "Api";

    public async Task<AgentExecutionResult> ExecuteAsync(
        AgentConfigItem config,
        ProjectItem project,
        TaskItem task,
        string composedPrompt,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKeyOrToken))
            return new AgentExecutionResult(false, ErrorType: "MissingApiKey", ErrorMessage: "API key is not configured.");

        var endpoint = string.IsNullOrWhiteSpace(config.EndpointOrCommand)
            ? "https://api.openai.com/v1/chat/completions"
            : config.EndpointOrCommand.Trim();
        var model = string.IsNullOrWhiteSpace(task.Model) ? config.DefaultModel : task.Model;
        if (string.IsNullOrWhiteSpace(model)) model = "gpt-4o";

        var isAnthropic = endpoint.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            string jsonBody;

            if (isAnthropic)
            {
                req.Headers.Add("x-api-key", config.ApiKeyOrToken);
                req.Headers.Add("anthropic-version", "2023-06-01");
                jsonBody = JsonSerializer.Serialize(new
                {
                    model,
                    max_tokens = 4096,
                    messages = new[] { new { role = "user", content = composedPrompt } }
                });
            }
            else
            {
                req.Headers.Add("Authorization", $"Bearer {config.ApiKeyOrToken}");
                jsonBody = JsonSerializer.Serialize(new
                {
                    model,
                    messages = new[]
                    {
                        new { role = "system", content = "You are a senior software engineer. Provide concise implementation steps and summary." },
                        new { role = "user", content = composedPrompt }
                    }
                });
            }

            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if ((int)resp.StatusCode == 429 || QuotaDetector.IsQuotaError(body))
                return new AgentExecutionResult(false, QuotaExceeded: true, ErrorType: "QuotaLimit", ErrorMessage: body);

            if (!resp.IsSuccessStatusCode)
                return new AgentExecutionResult(false, ErrorType: $"HTTP_{(int)resp.StatusCode}", ErrorMessage: body);

            var extracted = ExtractText(body, isAnthropic);
            return new AgentExecutionResult(true, OutputText: extracted);
        }
        catch (Exception ex)
        {
            return new AgentExecutionResult(false, QuotaExceeded: QuotaDetector.IsQuotaError(ex.Message), ErrorType: "ApiException", ErrorMessage: ex.Message);
        }
    }

    private static string ExtractText(string json, bool isAnthropic)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (isAnthropic && doc.RootElement.TryGetProperty("content", out var content) && content.GetArrayLength() > 0)
            {
                return content[0].GetProperty("text").GetString() ?? json;
            }
            if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            {
                return choices[0].GetProperty("message").GetProperty("content").GetString() ?? json;
            }
        }
        catch { /* fallback to raw json */ }
        return json;
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(AgentConfigItem config, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKeyOrToken))
            return (false, "API key is empty.");

        var pingTask = new TaskItem { Id = 0, Title = "Ping", Model = config.DefaultModel };
        var res = await ExecuteAsync(config, new ProjectItem(), pingTask, "Reply with just: OK", ct);
        return res.Success
            ? (true, $"Kết nối thành công! ({config.DefaultModel}) -> {res.OutputText?.Trim()}")
            : (false, $"Lỗi API ({res.ErrorType}): {res.ErrorMessage}");
    }

    public async Task<(bool Ok, List<string> Models, string Message)> FetchModelsAsync(string endpoint, string apiKey, CancellationToken ct)
    {
        try
        {
            if (endpoint.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(apiKey)}");
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) return (false, new List<string>(), $"HTTP {(int)resp.StatusCode}: {body}");

                using var doc = JsonDocument.Parse(body);
                var list = new List<string>();
                if (doc.RootElement.TryGetProperty("models", out var models))
                {
                    foreach (var m in models.EnumerateArray())
                    {
                        var name = m.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        var shortName = name.StartsWith("models/") ? name["models/".Length..] : name;
                        if (shortName.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                            list.Add(shortName);
                    }
                }
                return (true, list, $"Đã tải {list.Count} model Gemini.");
            }

            if (endpoint.Contains("openai.com", StringComparison.OrdinalIgnoreCase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");
                req.Headers.Add("Authorization", $"Bearer {apiKey}");
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) return (false, new List<string>(), $"HTTP {(int)resp.StatusCode}: {body}");

                using var doc = JsonDocument.Parse(body);
                var list = new List<string>();
                if (doc.RootElement.TryGetProperty("data", out var data))
                {
                    foreach (var m in data.EnumerateArray())
                    {
                        var id = m.TryGetProperty("id", out var i) ? i.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id) && (id.StartsWith("gpt-") || id.StartsWith("o")))
                            list.Add(id);
                    }
                }
                list.Sort();
                return (true, list, $"Đã tải {list.Count} model OpenAI.");
            }

            if (endpoint.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models");
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("anthropic-version", "2023-06-01");
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) return (false, new List<string>(), $"HTTP {(int)resp.StatusCode}: {body}");

                using var doc = JsonDocument.Parse(body);
                var list = new List<string>();
                if (doc.RootElement.TryGetProperty("data", out var data))
                {
                    foreach (var m in data.EnumerateArray())
                    {
                        var id = m.TryGetProperty("id", out var i) ? i.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id)) list.Add(id);
                    }
                }
                return (true, list, $"Đã tải {list.Count} model Anthropic.");
            }

            // Generic OpenAI-compatible or Ollama endpoint: probe <base>/models
            var uri = new Uri(endpoint);
            var baseUri = endpoint.Contains("/v1/", StringComparison.OrdinalIgnoreCase)
                ? endpoint[..(endpoint.IndexOf("/v1/", StringComparison.OrdinalIgnoreCase) + 3)] + "/models"
                : $"{uri.Scheme}://{uri.Authority}/v1/models";

            using var genReq = new HttpRequestMessage(HttpMethod.Get, baseUri);
            if (!string.IsNullOrWhiteSpace(apiKey))
                genReq.Headers.Add("Authorization", $"Bearer {apiKey}");
            using var genResp = await _http.SendAsync(genReq, ct);
            var genBody = await genResp.Content.ReadAsStringAsync(ct);
            if (!genResp.IsSuccessStatusCode) return (false, new List<string>(), $"HTTP {(int)genResp.StatusCode}: {genBody}");

            using var genDoc = JsonDocument.Parse(genBody);
            var genList = new List<string>();
            if (genDoc.RootElement.TryGetProperty("data", out var genData))
            {
                foreach (var m in genData.EnumerateArray())
                {
                    var id = m.TryGetProperty("id", out var i) ? i.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id)) genList.Add(id);
                }
            }
            return (true, genList, $"Đã tải {genList.Count} model từ {baseUri}.");
        }
        catch (Exception ex)
        {
            return (false, new List<string>(), ex.Message);
        }
    }
}
