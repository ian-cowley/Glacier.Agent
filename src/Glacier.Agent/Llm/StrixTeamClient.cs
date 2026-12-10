using System;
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
/// NativeAOT-compatible HTTP client for the Glacier.Strix Team / Swarm coordinator API
/// (<c>/v1/team</c>, <c>/v1/team/reload</c>, <c>/v1/team/dispatch</c>).
/// </summary>
public sealed class StrixTeamClient : IDisposable
{
    public const string DefaultBaseUrl = "http://192.168.1.200:8085";

    private sealed record EndpointConfig(string BaseUrl, string? ApiKey);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private EndpointConfig _endpoint;
    private int _disposed;

    public string BaseUrl => Volatile.Read(ref _endpoint).BaseUrl;

    public StrixTeamClient(
        HttpClient? httpClient = null,
        string baseUrl = DefaultBaseUrl,
        string? apiKey = null,
        TimeSpan? timeout = null)
    {
        _endpoint = new EndpointConfig(NormalizeRootUrl(baseUrl), NormalizeApiKey(apiKey));
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(5)
        };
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
