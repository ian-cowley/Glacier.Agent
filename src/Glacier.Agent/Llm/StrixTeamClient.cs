using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Serialization;

namespace Glacier.Agent.Llm;

/// <summary>
/// NativeAOT-compatible HTTP client for the Glacier.Engine Team / Swarm coordinator API
/// (<c>/v1/team</c>, <c>/v1/team/reload</c>, <c>/v1/team/dispatch</c>).
/// </summary>
public sealed class StrixTeamClient : IDisposable
{
    public const string DefaultBaseUrl = "http://127.0.0.1:8085";

    private sealed record EndpointConfig(string BaseUrl, string? ApiKey);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private EndpointConfig _endpoint;
    private int _disposed;

    public string BaseUrl => Volatile.Read(ref _endpoint).BaseUrl;

    public StrixTeamClient(
        HttpClient? httpClient = null,
        string? baseUrl = null,
        string? apiKey = null,
        TimeSpan? timeout = null)
    {
        string resolvedBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? ResolveDefaultBaseUrl() : baseUrl;
        _endpoint = new EndpointConfig(NormalizeRootUrl(resolvedBaseUrl), NormalizeApiKey(apiKey));
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? GlacierAgentHttpClientFactory.CreateClient(timeout ?? TimeSpan.FromMinutes(5));
    }

    public static string ResolveDefaultBaseUrl()
    {
        string? envUrl = Environment.GetEnvironmentVariable("GLACIER_STRIX_TEAM_URL");
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            return envUrl;
        }

        envUrl = Environment.GetEnvironmentVariable("STRIX_TEAM_URL");
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            return envUrl;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string localCfgPath = Path.Combine(userProfile, ".glacier", "strix-team.json");
            if (File.Exists(localCfgPath))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(localCfgPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("base_url", out JsonElement baseUrlEl) &&
                            baseUrlEl.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(baseUrlEl.GetString()))
                        {
                            return baseUrlEl.GetString()!;
                        }

                        if (doc.RootElement.TryGetProperty("endpoint", out JsonElement endpointEl) &&
                            endpointEl.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(endpointEl.GetString()))
                        {
                            return endpointEl.GetString()!;
                        }
                    }
                }
                catch (Exception)
                {
                    // Ignore missing/unreadable/malformed local config and fall back to loopback.
                }
            }
        }

        return DefaultBaseUrl;
    }

    public void UpdateEndpoint(string baseUrl, string? apiKey = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Volatile.Write(ref _endpoint, new EndpointConfig(NormalizeRootUrl(baseUrl), NormalizeApiKey(apiKey)));
    }

    public static string NormalizeRootUrl(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);

        string trimmed = baseUrl.Trim();
        int suffixIdx = trimmed.IndexOfAny(['?', '#']);
        string pathPart = (suffixIdx >= 0 ? trimmed[..suffixIdx] : trimmed).TrimEnd('/');

        if (pathPart.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = pathPart[..^"/chat/completions".Length].TrimEnd('/');
        }

        if (pathPart.EndsWith("/v1/team/dispatch", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = pathPart[..^"/v1/team/dispatch".Length].TrimEnd('/');
        }
        else if (pathPart.EndsWith("/v1/team/reload", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = pathPart[..^"/v1/team/reload".Length].TrimEnd('/');
        }
        else if (pathPart.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = pathPart[..^"/v1/team".Length].TrimEnd('/');
        }
        else if (pathPart.EndsWith("/v1/swarm", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = pathPart[..^"/v1/swarm".Length].TrimEnd('/');
        }
        else if (pathPart.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            pathPart = pathPart[..^"/v1".Length].TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(pathPart))
        {
            throw new ArgumentException("Base URL cannot be empty after normalizing.", nameof(baseUrl));
        }

        return pathPart;
    }

    public async Task<StrixTeamStatus> GetTeamStatusAsync(bool probe = false, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        EndpointConfig ep = Volatile.Read(ref _endpoint);
        string url = probe ? $"{ep.BaseUrl}/v1/team?probe=1" : $"{ep.BaseUrl}/v1/team";

        try
        {
            using var req = CreateRequest(HttpMethod.Get, url, ep.ApiKey, jsonBody: null);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return new StrixTeamStatus
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = ExtractHttpErrorMessage(resp, body)
                };
            }

            var parsed = JsonSerializer.Deserialize(body, AdkJsonContext.Default.StrixTeamStatus);
            if (parsed is null)
            {
                return new StrixTeamStatus
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = "Empty team status response from Strix coordinator."
                };
            }

            return parsed with { StatusCode = (int)resp.StatusCode };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new StrixTeamStatus
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Request to {url} timed out."
            };
        }
        catch (HttpRequestException ex)
        {
            return new StrixTeamStatus
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Network error contacting {url}: {ex.Message}"
            };
        }
        catch (JsonException ex)
        {
            return new StrixTeamStatus
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Malformed JSON from {url}: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            return new StrixTeamStatus
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Error contacting {url}: {ex.Message}"
            };
        }
    }

    public Task<StrixTeamReloadResponse> ReloadTeamAsync(CancellationToken ct = default)
        => ReloadTeamAsync(configPath: null, ct);

    public async Task<StrixTeamReloadResponse> ReloadTeamAsync(string? configPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        EndpointConfig ep = Volatile.Read(ref _endpoint);
        string url = $"{ep.BaseUrl}/v1/team/reload";
        string json = string.IsNullOrWhiteSpace(configPath)
            ? "{}"
            : JsonSerializer.Serialize(new StrixTeamReloadRequest { Path = configPath.Trim() }, AdkJsonContext.Default.StrixTeamReloadRequest);

        try
        {
            using var req = CreateRequest(HttpMethod.Post, url, ep.ApiKey, json);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            StrixTeamReloadResponse? parsed = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    parsed = JsonSerializer.Deserialize(body, AdkJsonContext.Default.StrixTeamReloadResponse);
                }
                catch (JsonException)
                {
                    parsed = null;
                }
            }

            if (!resp.IsSuccessStatusCode)
            {
                string error = !string.IsNullOrWhiteSpace(parsed?.Error)
                    ? parsed.Error!
                    : ExtractHttpErrorMessage(resp, body);

                return new StrixTeamReloadResponse
                {
                    Ok = false,
                    TeamName = parsed?.TeamName,
                    Members = parsed?.Members ?? 0,
                    StatusCode = (int)resp.StatusCode,
                    Error = error
                };
            }

            if (parsed is null)
            {
                return new StrixTeamReloadResponse
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = "Empty or malformed reload response from Strix coordinator."
                };
            }

            return parsed with { StatusCode = (int)resp.StatusCode };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new StrixTeamReloadResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Reload request to {url} timed out."
            };
        }
        catch (HttpRequestException ex)
        {
            return new StrixTeamReloadResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Network error contacting {url}: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            return new StrixTeamReloadResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Error reloading team at {url}: {ex.Message}"
            };
        }
    }

    public async Task<StrixTeamDispatchResponse> DispatchAsync(
        StrixTeamDispatchRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        if (request.Tasks is null || request.Tasks.Count == 0)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 400,
                Error = "Dispatch request must contain at least one task."
            };
        }

        EndpointConfig ep = Volatile.Read(ref _endpoint);
        string url = $"{ep.BaseUrl}/v1/team/dispatch";
        string json = JsonSerializer.Serialize(request, AdkJsonContext.Default.StrixTeamDispatchRequest);

        try
        {
            using var req = CreateRequest(HttpMethod.Post, url, ep.ApiKey, json);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return new StrixTeamDispatchResponse
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = ExtractHttpErrorMessage(resp, body)
                };
            }

            var parsed = JsonSerializer.Deserialize(body, AdkJsonContext.Default.StrixTeamDispatchResponse);
            if (parsed is null)
            {
                return new StrixTeamDispatchResponse
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = "Empty dispatch response from Strix coordinator."
                };
            }

            return parsed with { StatusCode = (int)resp.StatusCode };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Dispatch request to {url} timed out."
            };
        }
        catch (HttpRequestException ex)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Network error contacting {url}: {ex.Message}"
            };
        }
        catch (JsonException ex)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Malformed JSON from {url}: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Error dispatching team tasks to {url}: {ex.Message}"
            };
        }
    }

    public async Task<StrixTeamDispatchResponse> DispatchStreamAsync(
        StrixTeamDispatchRequest request,
        Action<StrixTeamStreamEvent>? onEvent = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        if (request.Tasks is null || request.Tasks.Count == 0)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 400,
                Error = "Dispatch request must contain at least one task."
            };
        }

        EndpointConfig ep = Volatile.Read(ref _endpoint);
        string url = $"{ep.BaseUrl}/v1/team/dispatch";
        StrixTeamDispatchRequest streamReq = request with { Stream = true };
        string json = JsonSerializer.Serialize(streamReq, AdkJsonContext.Default.StrixTeamDispatchRequest);

        try
        {
            using var req = CreateRequest(HttpMethod.Post, url, ep.ApiKey, json);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string errMsg = ExtractHttpErrorMessage(resp, errBody);
                SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(StrixTeamStreamEventKind.Error, "error", Ok: false, Error: errMsg));
                return new StrixTeamDispatchResponse
                {
                    Ok = false,
                    StatusCode = (int)resp.StatusCode,
                    Error = errMsg
                };
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            bool isSse = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);

            if (!isSse)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var directParsed = JsonSerializer.Deserialize(body, AdkJsonContext.Default.StrixTeamDispatchResponse);
                if (directParsed is null)
                {
                    return new StrixTeamDispatchResponse
                    {
                        Ok = false,
                        StatusCode = (int)resp.StatusCode,
                        Error = "Empty dispatch response from Strix coordinator."
                    };
                }

                StrixTeamDispatchResponse finalDirect = directParsed with { StatusCode = (int)resp.StatusCode };
                foreach (var task in finalDirect.Tasks)
                {
                    SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(
                        StrixTeamStreamEventKind.WorkerDone,
                        "worker_done",
                        TaskId: task.Id,
                        Member: task.Member,
                        Ok: task.Ok,
                        Hedged: task.Hedged,
                        LatencyMs: task.LatencyMs,
                        Content: task.Content,
                        Error: task.Error));
                }
                SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(
                    StrixTeamStreamEventKind.Complete,
                    "complete",
                    Ok: finalDirect.Ok,
                    FinalResponse: finalDirect,
                    RawJson: body));
                return finalDirect;
            }

            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string currentEventName = "message";
            var dataBuilder = new StringBuilder();
            StrixTeamDispatchResponse? completeResponse = null;
            var partialTasks = new List<StrixTeamDispatchTaskResult>();

            void FlushSseEvent()
            {
                if (dataBuilder.Length == 0)
                {
                    currentEventName = "message";
                    return;
                }

                string payload = dataBuilder.ToString().Trim();
                dataBuilder.Clear();
                string evName = currentEventName;
                currentEventName = "message";

                if (string.IsNullOrEmpty(payload) || payload == "[DONE]")
                {
                    return;
                }

                switch (evName)
                {
                    case "dispatch_start":
                    {
                        var parsed = JsonSerializer.Deserialize(payload, AdkJsonContext.Default.StrixTeamStreamStartPayload);
                        SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(
                            StrixTeamStreamEventKind.DispatchStart,
                            evName,
                            TaskCount: parsed?.TaskCount ?? 0,
                            Tasks: parsed?.Tasks,
                            RawJson: payload));
                        break;
                    }
                    case "worker_done":
                    {
                        var parsed = JsonSerializer.Deserialize(payload, AdkJsonContext.Default.StrixTeamStreamWorkerDonePayload);
                        if (parsed is not null)
                        {
                            partialTasks.Add(new StrixTeamDispatchTaskResult
                            {
                                Id = parsed.Id,
                                Member = parsed.Member,
                                Ok = parsed.Ok,
                                Hedged = parsed.Hedged,
                                LatencyMs = parsed.LatencyMs,
                                Content = parsed.Content,
                                Error = parsed.Error
                            });
                        }
                        SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(
                            StrixTeamStreamEventKind.WorkerDone,
                            evName,
                            TaskId: parsed?.Id,
                            Member: parsed?.Member,
                            Ok: parsed?.Ok ?? false,
                            Hedged: parsed?.Hedged ?? false,
                            LatencyMs: parsed?.LatencyMs ?? 0.0,
                            Content: parsed?.Content,
                            Error: parsed?.Error,
                            RawJson: payload));
                        break;
                    }
                    case "synthesis_start":
                    {
                        var parsed = JsonSerializer.Deserialize(payload, AdkJsonContext.Default.StrixTeamStreamSynthesisStartPayload);
                        SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(
                            StrixTeamStreamEventKind.SynthesisStart,
                            evName,
                            Member: parsed?.Member,
                            RawJson: payload));
                        break;
                    }
                    case "complete":
                    {
                        var parsed = JsonSerializer.Deserialize(payload, AdkJsonContext.Default.StrixTeamDispatchResponse);
                        if (parsed is not null)
                        {
                            completeResponse = parsed with { StatusCode = (int)resp.StatusCode };
                        }
                        SafeInvokeStreamEvent(onEvent, new StrixTeamStreamEvent(
                            StrixTeamStreamEventKind.Complete,
                            evName,
                            Ok: completeResponse?.Ok ?? false,
                            FinalResponse: completeResponse,
                            RawJson: payload));
                        break;
                    }
                }
            }

            while (true)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    FlushSseEvent();
                    break;
                }

                if (line.Length == 0)
                {
                    FlushSseEvent();
                    continue;
                }

                if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                {
                    currentEventName = line.Substring(6).Trim();
                }
                else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    if (dataBuilder.Length > 0) dataBuilder.Append('\n');
                    dataBuilder.Append(line.Substring(5).TrimStart());
                }
            }

            if (completeResponse is not null)
            {
                return completeResponse;
            }

            return new StrixTeamDispatchResponse
            {
                Ok = partialTasks.Count > 0 && partialTasks.TrueForAll(static t => t.Ok),
                StatusCode = (int)resp.StatusCode,
                Tasks = partialTasks,
                Error = partialTasks.Count == 0 ? "SSE stream closed before receiving complete dispatch response." : null
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Streaming dispatch request to {url} timed out."
            };
        }
        catch (HttpRequestException ex)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Network error contacting {url}: {ex.Message}"
            };
        }
        catch (JsonException ex)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Malformed JSON in dispatch stream from {url}: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            return new StrixTeamDispatchResponse
            {
                Ok = false,
                StatusCode = 0,
                Error = $"Error streaming team dispatch from {url}: {ex.Message}"
            };
        }
    }

    private static void SafeInvokeStreamEvent(Action<StrixTeamStreamEvent>? onEvent, StrixTeamStreamEvent evt)
    {
        if (onEvent is null) return;
        try
        {
            onEvent(evt);
        }
        catch
        {
            // Never let UI listener errors abort an active dispatch stream.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static string? NormalizeApiKey(string? apiKey)
        => string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        string? apiKey,
        string? jsonBody)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    private static string ExtractHttpErrorMessage(HttpResponseMessage resp, string body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var node = JsonNode.Parse(body);
                if (node is JsonObject obj)
                {
                    if (obj["error"] is JsonObject errObj &&
                        errObj["message"] is JsonValue msgVal &&
                        msgVal.TryGetValue<string>(out string? nestedMsg) &&
                        !string.IsNullOrWhiteSpace(nestedMsg))
                    {
                        return $"HTTP {(int)resp.StatusCode}: {nestedMsg}";
                    }

                    if (obj["error"] is JsonValue errVal &&
                        errVal.TryGetValue<string>(out string? flatMsg) &&
                        !string.IsNullOrWhiteSpace(flatMsg))
                    {
                        return $"HTTP {(int)resp.StatusCode}: {flatMsg}";
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to truncated plain body below.
            }

            string snippet = body.Trim();
            if (snippet.Length > 200)
            {
                snippet = string.Concat(snippet.AsSpan(0, 200), "...");
            }

            return $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {snippet}";
        }

        return $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})";
    }
}
