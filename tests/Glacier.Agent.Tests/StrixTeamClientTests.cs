using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;
using Glacier.Agent.Tools;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class StrixTeamClientTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> _responder;

        public List<(Uri Uri, HttpMethod Method, string Body, AuthenticationHeaderValue? Auth, string? AgentId)> Requests { get; } = [];

        public StubHttpHandler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;

            string? agentId = request.Headers.TryGetValues("X-Agent-Id", out var vals)
                ? string.Join(",", vals)
                : null;

            Requests.Add((request.RequestUri!, request.Method, body, request.Headers.Authorization, agentId));
            return await _responder(request, body, cancellationToken).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData("http://192.168.1.200:8085", "http://192.168.1.200:8085")]
    [InlineData("http://192.168.1.200:8085/", "http://192.168.1.200:8085")]
    [InlineData("http://192.168.1.200:8085/v1", "http://192.168.1.200:8085")]
    [InlineData("http://192.168.1.200:8085/v1/", "http://192.168.1.200:8085")]
    [InlineData("http://192.168.1.200:8085/v1/team", "http://192.168.1.200:8085")]
    [InlineData("http://192.168.1.200:8085/v1/chat/completions", "http://192.168.1.200:8085")]
    public void NormalizeRootUrl_StripsKnownApiSuffixes(string input, string expected)
    {
        Assert.Equal(expected, StrixTeamClient.NormalizeRootUrl(input));
    }

    [Fact]
    public async Task GetTeamStatusAsync_ParsesFourNodePqCluster_AndSupportsProbeAndUpdateEndpoint()
    {
        const string teamJson = """
            {
              "enabled": true,
              "team_name": "glacier-strix-swarm",
              "config_path": "/etc/strix/team.json",
              "default_strategy": "fastest",
              "default_neuralese": "shorthand",
              "unhealthy_cooldown_sec": 15,
              "secure_cluster_psk": true,
              "wire_bytes_saved_pct": 8.03,
              "members": [
                {
                  "id": "lead",
                  "role": "lead",
                  "aliases": ["coordinator"],
                  "backend": "local",
                  "transport": "local",
                  "base_url": "http://127.0.0.1:8085",
                  "model": "qwen4-35b-a3b",
                  "description": "Ryzen AI Max+ 395 lead",
                  "enabled": true,
                  "priority": 1,
                  "healthy": true,
                  "in_flight": 1,
                  "max_concurrency": 1,
                  "timeout_sec": 300,
                  "total_requests": 11,
                  "errors": 0,
                  "last_latency_ms": 420.5,
                  "avg_latency_ms": 450.0,
                  "ewma_latency_ms": 430.2,
                  "ewma_tok_s": 54.8,
                  "raw_bytes_tx": 1000,
                  "wire_bytes_tx": 1000,
                  "raw_bytes_rx": 2000,
                  "wire_bytes_rx": 2000,
                  "wire_bytes_saved_pct": 0.0,
                  "cooldown_rem_ms": 0,
                  "last_error": ""
                },
                {
                  "id": "beast-108",
                  "role": "worker",
                  "aliases": ["108"],
                  "backend": "strixs",
                  "transport": "strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)",
                  "base_url": "strixs://192.168.1.108:8086",
                  "model": "qwen4-35b-a3b",
                  "description": "GPU worker 108",
                  "enabled": true,
                  "priority": 2,
                  "healthy": true,
                  "in_flight": 0,
                  "max_concurrency": 1,
                  "timeout_sec": 300,
                  "total_requests": 9,
                  "errors": 0,
                  "last_latency_ms": 310.0,
                  "avg_latency_ms": 325.0,
                  "ewma_latency_ms": 315.0,
                  "ewma_tok_s": 78.2,
                  "raw_bytes_tx": 5000,
                  "wire_bytes_tx": 4500,
                  "raw_bytes_rx": 8000,
                  "wire_bytes_rx": 7100,
                  "wire_bytes_saved_pct": 10.77,
                  "cooldown_rem_ms": 0,
                  "last_error": ""
                },
                {
                  "id": "a7-177",
                  "role": "worker",
                  "aliases": [],
                  "backend": "strixs",
                  "transport": "strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)",
                  "base_url": "strixs://192.168.1.177:8086",
                  "model": "qwen4-35b-a3b",
                  "description": "Worker 177",
                  "enabled": true,
                  "priority": 3,
                  "healthy": true,
                  "in_flight": 0,
                  "max_concurrency": 1,
                  "timeout_sec": 300,
                  "total_requests": 5,
                  "errors": 0,
                  "last_latency_ms": 500.0,
                  "avg_latency_ms": 510.0,
                  "ewma_latency_ms": 505.0,
                  "ewma_tok_s": 42.0,
                  "wire_bytes_saved_pct": 9.5,
                  "cooldown_rem_ms": 0,
                  "last_error": ""
                },
                {
                  "id": "worker-101",
                  "role": "worker",
                  "aliases": [],
                  "backend": "strixs",
                  "transport": "strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)",
                  "base_url": "strixs://192.168.1.101:8086",
                  "model": "qwen4-35b-a3b",
                  "description": "Worker 101",
                  "enabled": true,
                  "priority": 4,
                  "healthy": false,
                  "in_flight": 0,
                  "max_concurrency": 1,
                  "timeout_sec": 300,
                  "total_requests": 2,
                  "errors": 1,
                  "cooldown_rem_ms": 4200,
                  "last_error": "probe failed: connect timeout"
                }
              ]
            }
            """;

        using var handler = new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(teamJson, Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new StrixTeamClient(httpClient, "http://192.168.1.200:8085/v1");

        StrixTeamStatus status = await client.GetTeamStatusAsync(probe: false);
        Assert.True(status.Ok, status.Error);
        Assert.True(status.Enabled);
        Assert.Equal("glacier-strix-swarm", status.TeamName);
        Assert.Equal("fastest", status.DefaultStrategy);
        Assert.Equal("shorthand", status.DefaultNeuralese);
        Assert.Equal(8.03, status.WireBytesSavedPct, precision: 2);
        Assert.True(status.SecureClusterPsk);
        Assert.Equal(4, status.Members.Count);
        Assert.Equal(4, status.EnabledCount);
        Assert.Equal(3, status.HealthyCount);
        Assert.Equal(1, status.TotalInFlight);
        Assert.True(status.HasPostQuantumTransport);
        Assert.False(status.Members[0].IsPostQuantum);
        Assert.True(status.Members[1].IsPostQuantum);
        Assert.Equal(78.2, status.Members[1].EwmaTokS, precision: 1);
        Assert.Equal("probe failed: connect timeout", status.Members[3].LastError);
        Assert.Equal("http://192.168.1.200:8085/v1/team", handler.Requests[0].Uri.ToString());

        client.UpdateEndpoint("http://192.168.1.201:8085/", "test-token-123");
        _ = await client.GetTeamStatusAsync(probe: true);

        Assert.Equal("http://192.168.1.201:8085/v1/team?probe=1", handler.Requests[1].Uri.ToString());
        Assert.Equal("Bearer", handler.Requests[1].Auth?.Scheme);
        Assert.Equal("test-token-123", handler.Requests[1].Auth?.Parameter);
    }

    [Fact]
    public async Task ReloadTeamAsync_HandlesSuccessAndErrorResponses()
    {
        int call = 0;
        using var handler = new StubHttpHandler((_, _, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"team_name":"glacier-strix-swarm","members":4}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"ok":false,"error":"team.json not found"}""", Encoding.UTF8, "application/json")
            });
        });
        using var httpClient = new HttpClient(handler);
        using var client = new StrixTeamClient(httpClient, "http://127.0.0.1:8085");

        StrixTeamReloadResponse okResp = await client.ReloadTeamAsync();
        Assert.True(okResp.Ok);
        Assert.Equal("glacier-strix-swarm", okResp.TeamName);
        Assert.Equal(4, okResp.Members);
        Assert.Equal("http://127.0.0.1:8085/v1/team/reload", handler.Requests[0].Uri.ToString());

        StrixTeamReloadResponse errResp = await client.ReloadTeamAsync("/missing/team.json");
        Assert.False(errResp.Ok);
        Assert.Equal(400, errResp.StatusCode);
        Assert.Equal("team.json not found", errResp.Error);
        using var reqDoc = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.Equal("/missing/team.json", reqDoc.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public async Task DispatchAsync_SerializesRequest_AndParsesStrixResponseWithNeuraleseMetrics()
    {
        const string dispatchResponseJson = """
            {
              "team": "glacier-strix-swarm",
              "tasks": [
                {
                  "id": "arch",
                  "member": "lead",
                  "ok": true,
                  "hedged": false,
                  "latency_ms": 620.5,
                  "content": "ARCH: clean separation",
                  "compact_content": "ARCH:sep",
                  "usage": { "prompt_tokens": 40, "completion_tokens": 22, "total_tokens": 62 },
                  "error": ""
                },
                {
                  "id": "perf",
                  "member": "beast-108",
                  "ok": true,
                  "hedged": false,
                  "latency_ms": 510.0,
                  "content": "PERF: SIMD hot path",
                  "compact_content": "PERF:simd",
                  "usage": { "prompt_tokens": 38, "completion_tokens": 18, "total_tokens": 56 },
                  "error": ""
                }
              ],
              "synthesize": true,
              "synthesis": {
                "member": "beast-108",
                "ok": true,
                "latency_ms": 410.0,
                "content": "Combined architecture and SIMD performance verdict.",
                "usage": { "prompt_tokens": 90, "completion_tokens": 35, "total_tokens": 125 },
                "error": ""
              },
              "neuralese": {
                "mode": "shorthand",
                "active": true,
                "task_count": 2,
                "raw_worker_chars": 400,
                "compact_worker_chars": 140,
                "est_raw_tokens": 100,
                "est_compact_tokens": 35,
                "char_saved_pct": 65.0,
                "est_tokens_saved_pct": 65.0,
                "worker_completion_tokens": 40,
                "worker_prompt_tokens": 78,
                "raw_bytes_tx": 1200,
                "wire_bytes_tx": 960,
                "raw_bytes_rx": 1600,
                "wire_bytes_rx": 1200,
                "wire_compression_ratio": 1.296,
                "per_task": [
                  {
                    "id": "arch",
                    "raw_chars": 210,
                    "compact_chars": 72,
                    "est_raw_tokens": 53,
                    "est_compact_tokens": 18,
                    "char_reduction_pct": 65.71,
                    "completion_tokens": 22
                  }
                ]
              },
              "worker_wall_ms": 625.0,
              "worker_sum_ms": 1130.5,
              "total_wall_ms": 1035.0,
              "sum_task_ms": 1540.5,
              "speedup": 1.49
            }
            """;

        using var handler = new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(dispatchResponseJson, Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new StrixTeamClient(httpClient, "http://127.0.0.1:8085");

        var req = new StrixTeamDispatchRequest
        {
            Tasks =
            [
                new StrixTeamDispatchTask
                {
                    Id = "arch",
                    Member = "auto",
                    MaxTokens = 180,
                    Temperature = 0.2f,
                    Messages = [StrixTeamMessage.System("Be concise."), StrixTeamMessage.User("Review architecture.")]
                },
                new StrixTeamDispatchTask
                {
                    Id = "perf",
                    Member = "beast-108",
                    MaxTokens = 180,
                    Temperature = 0.2f,
                    Messages = [StrixTeamMessage.User("Review performance.")]
                }
            ],
            Synthesize = true,
            Synthesizer = "fastest",
            SynthesisPrompt = "Merge into 3 bullets.",
            Neuralese = "shorthand",
            HedgeMs = 0
        };

        StrixTeamDispatchResponse resp = await client.DispatchAsync(req);

        Assert.True(resp.Ok, resp.Error);
        Assert.True(resp.AllTasksSucceeded);
        Assert.Equal("glacier-strix-swarm", resp.Team);
        Assert.Equal(2, resp.Tasks.Count);
        Assert.Equal("lead", resp.Tasks[0].Member);
        Assert.Equal("beast-108", resp.Tasks[1].Member);
        Assert.NotNull(resp.Synthesis);
        Assert.True(resp.Synthesis!.Ok);
        Assert.Equal("Combined architecture and SIMD performance verdict.", resp.EffectiveContent);
        Assert.NotNull(resp.Neuralese);
        Assert.True(resp.Neuralese!.Active);
        Assert.Equal("shorthand", resp.Neuralese.Mode);
        Assert.Equal(65.0, resp.Neuralese.CharSavedPct, precision: 2);
        Assert.Equal(1.296, resp.Neuralese.WireCompressionRatio, precision: 3);
        Assert.Single(resp.Neuralese.PerTask);
        Assert.Equal(1.49, resp.Speedup, precision: 2);

        using var sentDoc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("shorthand", sentDoc.RootElement.GetProperty("neuralese").GetString());
        Assert.Equal("fastest", sentDoc.RootElement.GetProperty("synthesizer").GetString());
        Assert.True(sentDoc.RootElement.GetProperty("synthesize").GetBoolean());
        Assert.Equal(2, sentDoc.RootElement.GetProperty("tasks").GetArrayLength());
    }

    [Fact]
    public async Task StrixTeamClient_HandlesTimeoutNetworkAndHttpErrorsWithoutThrowing()
    {
        using var timeoutHandler = new StubHttpHandler(async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var timeoutHttp = new HttpClient(timeoutHandler) { Timeout = TimeSpan.FromMilliseconds(40) };
        using var timeoutClient = new StrixTeamClient(timeoutHttp, "http://192.168.1.200:8085");

        StrixTeamStatus timedOutStatus = await timeoutClient.GetTeamStatusAsync();
        Assert.False(timedOutStatus.Ok);
        Assert.Contains("timed out", timedOutStatus.Error, StringComparison.OrdinalIgnoreCase);

        StrixTeamReloadResponse timedOutReload = await timeoutClient.ReloadTeamAsync();
        Assert.False(timedOutReload.Ok);
        Assert.Contains("timed out", timedOutReload.Error, StringComparison.OrdinalIgnoreCase);

        StrixTeamDispatchResponse timedOutDispatch = await timeoutClient.DispatchAsync(new StrixTeamDispatchRequest
        {
            Tasks = [new StrixTeamDispatchTask { Id = "t1", Messages = [StrixTeamMessage.User("hi")] }]
        });
        Assert.False(timedOutDispatch.Ok);
        Assert.Contains("timed out", timedOutDispatch.Error, StringComparison.OrdinalIgnoreCase);

        using var netErrHandler = new StubHttpHandler((_, _, _) =>
            throw new HttpRequestException("Connection refused"));
        using var netErrHttp = new HttpClient(netErrHandler);
        using var netErrClient = new StrixTeamClient(netErrHttp, "http://192.168.1.200:8085");

        StrixTeamStatus netErrStatus = await netErrClient.GetTeamStatusAsync();
        Assert.False(netErrStatus.Ok);
        Assert.Contains("Connection refused", netErrStatus.Error, StringComparison.OrdinalIgnoreCase);

        using var httpErrHandler = new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Team router is not enabled"}}""", Encoding.UTF8, "application/json")
            }));
        using var httpErrHttp = new HttpClient(httpErrHandler);
        using var httpErrClient = new StrixTeamClient(httpErrHttp, "http://192.168.1.200:8085");

        StrixTeamDispatchResponse badResp = await httpErrClient.DispatchAsync(new StrixTeamDispatchRequest
        {
            Tasks = [new StrixTeamDispatchTask { Id = "t1", Messages = [StrixTeamMessage.User("hi")] }]
        });
        Assert.False(badResp.Ok);
        Assert.Equal(400, badResp.StatusCode);
        Assert.Contains("Team router is not enabled", badResp.Error, StringComparison.Ordinal);

        StrixTeamDispatchResponse emptyTasksResp = await httpErrClient.DispatchAsync(new StrixTeamDispatchRequest());
        Assert.False(emptyTasksResp.Ok);
        Assert.Equal(400, emptyTasksResp.StatusCode);
    }

    [Fact]
    public async Task StrixTeamDispatchTool_ExecutesDispatch_FiresActivityEvents_AndValidatesArgs()
    {
        const string okDispatchJson = """
            {
              "team": "glacier-strix-swarm",
              "tasks": [
                { "id": "a", "member": "lead", "ok": true, "latency_ms": 120.0, "content": "alpha" },
                { "id": "b", "member": "beast-108", "ok": true, "latency_ms": 110.0, "content": "beta" }
              ],
              "synthesize": true,
              "synthesis": { "member": "beast-108", "ok": true, "latency_ms": 95.0, "content": "alpha + beta" },
              "neuralese": { "mode": "shorthand", "active": true, "char_saved_pct": 52.0, "est_tokens_saved_pct": 48.0 },
              "worker_wall_ms": 125.0,
              "total_wall_ms": 220.0,
              "speedup": 1.48
            }
            """;

        using var handler = new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okDispatchJson, Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new StrixTeamClient(httpClient, "http://127.0.0.1:8085");

        var events = new List<StrixTeamDispatchEvent>();
        var tool = new StrixTeamDispatchTool(
            client,
            new StrixTeamDispatchToolOptions
            {
                DefaultNeuralese = "shorthand",
                DefaultSynthesizer = "fastest",
                DefaultMaxTokens = 200
            },
            evt => events.Add(evt));

        Assert.Equal("team_dispatch", tool.Name);
        Assert.Contains("\"tasks\"", tool.ParameterJsonSchema, StringComparison.Ordinal);
        Assert.Contains("\"neuralese\"", tool.ParameterJsonSchema, StringComparison.Ordinal);

        string toolArgs = """
            {
              "tasks": [
                { "id": "a", "prompt": "Analyze module A", "system": "Be brief." },
                { "id": "b", "prompt": "Analyze module B", "member": "beast-108", "max_tokens": 150 }
              ]
            }
            """;

        IAgentTool agentTool = tool;
        string rawResult = await agentTool.ExecuteAsync(toolArgs, CancellationToken.None);

        var parsed = JsonSerializer.Deserialize(rawResult, AdkJsonContext.Default.StrixTeamDispatchResponse);
        Assert.NotNull(parsed);
        Assert.True(parsed!.Ok, parsed.Error);
        Assert.Equal("alpha + beta", parsed.EffectiveContent);
        Assert.Equal(2, events.Count);
        Assert.Equal(StrixTeamDispatchEventKind.Started, events[0].Kind);
        Assert.Equal(2, events[0].TaskCount);
        Assert.Equal(StrixTeamDispatchEventKind.Completed, events[1].Kind);
        Assert.NotNull(events[1].Response);
        Assert.Equal(52.0, events[1].Response!.Neuralese!.CharSavedPct, precision: 1);

        // Verify defaults were applied on the wire request
        using var sentDoc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.True(sentDoc.RootElement.GetProperty("synthesize").GetBoolean());
        Assert.Equal("fastest", sentDoc.RootElement.GetProperty("synthesizer").GetString());
        Assert.Equal("shorthand", sentDoc.RootElement.GetProperty("neuralese").GetString());
        Assert.Equal(200, sentDoc.RootElement.GetProperty("tasks")[0].GetProperty("max_tokens").GetInt32());
        Assert.Equal(150, sentDoc.RootElement.GetProperty("tasks")[1].GetProperty("max_tokens").GetInt32());

        // Invalid JSON produces clean error response + Failed event
        string badResult = await agentTool.ExecuteAsync("{bad json", CancellationToken.None);
        var badParsed = JsonSerializer.Deserialize(badResult, AdkJsonContext.Default.StrixTeamDispatchResponse);
        Assert.NotNull(badParsed);
        Assert.False(badParsed!.Ok);
        Assert.Equal(StrixTeamDispatchEventKind.Failed, events[^1].Kind);

        // Throwing callback never breaks execution
        tool.OnDispatchActivity = _ => throw new InvalidOperationException("UI callback error");
        string resilientResult = await agentTool.ExecuteAsync(toolArgs, CancellationToken.None);
        var resilientParsed = JsonSerializer.Deserialize(resilientResult, AdkJsonContext.Default.StrixTeamDispatchResponse);
        Assert.NotNull(resilientParsed);
        Assert.True(resilientParsed!.Ok);
    }

    [Fact]
    public async Task OpenAiService_SendsStickyAgentIdHeader_AndCapturesStrixMemberResponseHeader()
    {
        int callIndex = 0;
        using var handler = new StubHttpHandler((_, body, _) =>
        {
            callIndex++;
            using var doc = JsonDocument.Parse(body);
            bool stream = doc.RootElement.GetProperty("stream").GetBoolean();

            HttpResponseMessage resp;
            if (!stream)
            {
                const string payload = """
                    {
                      "id": "chatcmpl-strix-1",
                      "object": "chat.completion",
                      "choices": [ { "index": 0, "message": { "role": "assistant", "content": "pong" } } ],
                      "usage": { "prompt_tokens": 5, "completion_tokens": 2 }
                    }
                    """;
                resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                resp.Headers.TryAddWithoutValidation("X-Strix-Member", callIndex == 1 ? "lead" : "beast-108");
                return Task.FromResult(resp);
            }

            const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"stream-hi\"}}]}\n\ndata: [DONE]\n\n";
            resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
            resp.Headers.TryAddWithoutValidation("X-Strix-Member", "a7-177");
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        using var service = new OpenAiService(
            baseUrl: "http://192.168.1.200:8085/v1",
            httpClient: httpClient,
            agentId: "studio-default");

        // 1. Default service AgentId
        LlmResponse r1 = await service.GenerateContentAsync(new LlmRequest
        {
            Model = "auto",
            Contents = { LlmContent.User("ping") }
        });
        Assert.Equal("pong", r1.Content);
        Assert.Equal("lead", r1.StrixMember);
        Assert.Equal("lead", service.LastStrixMember);
        Assert.Equal("studio-default", handler.Requests[0].AgentId);

        // 2. Per-request LlmRequestOptions.AgentId overrides service default
        LlmResponse r2 = await service.GenerateContentAsync(new LlmRequest
        {
            Model = "auto",
            Options = new LlmRequestOptions { AgentId = "studio-session-42" },
            Contents = { LlmContent.User("ping 2") }
        });
        Assert.Equal("beast-108", r2.StrixMember);
        Assert.Equal("beast-108", service.LastStrixMember);
        Assert.Equal("studio-session-42", handler.Requests[1].AgentId);

        // 3. Streaming captures X-Strix-Member and respects direct LlmRequest.AgentId override
        string? streamedMember = null;
        string streamedText = string.Empty;
        await foreach (var chunk in service.StreamGenerateContentAsync(new LlmRequest
        {
            Model = "auto",
            AgentId = "studio-stream-99",
            Options = new LlmRequestOptions { AgentId = "ignored-lower-priority" },
            Contents = { LlmContent.User("stream please") }
        }))
        {
            streamedMember ??= chunk.StrixMember;
            streamedText += chunk.Content;
        }

        Assert.Equal("stream-hi", streamedText);
        Assert.Equal("a7-177", streamedMember);
        Assert.Equal("a7-177", service.LastStrixMember);
        Assert.Equal("studio-stream-99", handler.Requests[2].AgentId);

        // 4. Backwards compatibility: no AgentId sends no header
        service.AgentId = null;
        _ = await service.GenerateContentAsync(new LlmRequest
        {
            Model = "auto",
            Contents = { LlmContent.User("no agent header") }
        });
        Assert.Null(handler.Requests[3].AgentId);
    }

    [Fact]
    public void AdkJsonContext_PreservesDefaultsAndNullSafety_OnMinimalOrNullJsonPayloads()
    {
        var minimalStatus = JsonSerializer.Deserialize("{}", AdkJsonContext.Default.StrixTeamStatus);
        Assert.NotNull(minimalStatus);
        Assert.True(minimalStatus!.Ok);
        Assert.Empty(minimalStatus.Members);
        Assert.Equal(0, minimalStatus.HealthyCount);
        Assert.Equal(string.Empty, minimalStatus.TeamName);

        var nullMembersStatus = JsonSerializer.Deserialize(
            """{"ok":false,"members":null,"team_name":null}""",
            AdkJsonContext.Default.StrixTeamStatus);
        Assert.NotNull(nullMembersStatus);
        Assert.False(nullMembersStatus!.Ok);
        Assert.Empty(nullMembersStatus.Members);
        Assert.Equal(string.Empty, nullMembersStatus.TeamName);

        var minimalDispatch = JsonSerializer.Deserialize("{}", AdkJsonContext.Default.StrixTeamDispatchResponse);
        Assert.NotNull(minimalDispatch);
        Assert.True(minimalDispatch!.Ok);
        Assert.Empty(minimalDispatch.Tasks);
        Assert.False(minimalDispatch.AllTasksSucceeded);
        Assert.Null(minimalDispatch.EffectiveContent);

        var explicitFailDispatch = JsonSerializer.Deserialize(
            """{"ok":false,"tasks":null,"error":"failed"}""",
            AdkJsonContext.Default.StrixTeamDispatchResponse);
        Assert.NotNull(explicitFailDispatch);
        Assert.False(explicitFailDispatch!.Ok);
        Assert.Empty(explicitFailDispatch.Tasks);
        Assert.Equal("failed", explicitFailDispatch.Error);
    }

    [Fact]
    public async Task DispatchStreamAsync_ParsesSseEventsInOrder_AndReturnsCompleteResponse()
    {
        string sseBody =
            "event: dispatch_start\n" +
            """data: {"team":"glacier-strix-swarm","task_count":2,"tasks":[{"id":"arch","member":"lead"},{"id":"risks","member":"a7-177"}]}""" + "\n\n" +
            "event: worker_done\n" +
            """data: {"id":"arch","member":"lead","ok":true,"hedged":false,"latency_ms":120.5,"content":"Arch summary","error":""}""" + "\n\n" +
            "event: worker_done\n" +
            """data: {"id":"risks","member":"a7-177","ok":true,"hedged":false,"latency_ms":210.0,"content":"Risk summary","error":""}""" + "\n\n" +
            "event: synthesis_start\n" +
            """data: {"member":"lead"}""" + "\n\n" +
            "event: complete\n" +
            """data: {"team":"glacier-strix-swarm","synthesize":true,"worker_wall_ms":215.0,"total_wall_ms":340.0,"speedup":1.82,"tasks":[{"id":"arch","member":"lead","ok":true,"latency_ms":120.5,"content":"Arch summary"},{"id":"risks","member":"a7-177","ok":true,"latency_ms":210.0,"content":"Risk summary"}],"synthesis":{"member":"lead","ok":true,"latency_ms":120.0,"content":"Combined output"}}""" + "\n\n" +
            "data: [DONE]\n\n";

        using var handler = new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new StrixTeamClient(httpClient, "http://127.0.0.1:8085");

        var events = new List<StrixTeamStreamEvent>();
        var request = StrixTeamDispatchRequest.FromTaskInputs(
        [
            new StrixTeamToolTaskInput { Id = "arch", Member = "lead", Prompt = "Design" },
            new StrixTeamToolTaskInput { Id = "risks", Member = "auto", PreferMember = "a7-177", Prompt = "Risks" }
        ]);

        StrixTeamDispatchResponse response = await client.DispatchStreamAsync(request, events.Add);

        Assert.True(response.Ok);
        Assert.Equal("Combined output", response.EffectiveContent);
        Assert.Equal(5, events.Count);
        Assert.Equal(StrixTeamStreamEventKind.DispatchStart, events[0].Kind);
        Assert.Equal(2, events[0].TaskCount);
        Assert.Equal(StrixTeamStreamEventKind.WorkerDone, events[1].Kind);
        Assert.Equal("lead", events[1].Member);
        Assert.Equal(StrixTeamStreamEventKind.WorkerDone, events[2].Kind);
        Assert.Equal("a7-177", events[2].Member);
        Assert.Equal(StrixTeamStreamEventKind.SynthesisStart, events[3].Kind);
        Assert.Equal(StrixTeamStreamEventKind.Complete, events[4].Kind);

        using var sentDoc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.True(sentDoc.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("a7-177", sentDoc.RootElement.GetProperty("tasks")[1].GetProperty("prefer_member").GetString());
    }

    [Fact]
    public async Task StrixTeamDispatchTool_PrependsSharedContextUniformly_AndStreamsEvents()
    {
        const string completeJson = """{"team":"glacier-strix-swarm","synthesize":true,"tasks":[{"id":"t1","member":"lead","ok":true,"content":"ok"}],"synthesis":{"member":"lead","ok":true,"content":"final"}}""";
        using var handler = new StubHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(completeJson, Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler);
        using var client = new StrixTeamClient(httpClient, "http://127.0.0.1:8085");

        var seenEvents = new List<StrixTeamStreamEvent>();
        var tool = new StrixTeamDispatchTool(client, new StrixTeamDispatchToolOptions
        {
            SharedContextProvider = _ => "Workspace: PolarsPlus\nFiles: Glacier.Engine/src/team_router.cpp",
            OnStreamEvent = seenEvents.Add
        });

        StrixTeamDispatchResponse resp = await tool.DispatchFromJsonAsync("""{"tasks":[{"id":"t1","prompt":"Inspect router"}]}""");
        Assert.True(resp.Ok);
        Assert.Single(handler.Requests);
        using var doc = JsonDocument.Parse(handler.Requests[0].Body);
        string sentPrompt = doc.RootElement.GetProperty("tasks")[0].GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.StartsWith("[SHARED WORKSPACE CONTEXT]\nWorkspace: PolarsPlus", sentPrompt);
        Assert.Contains("[TASK]\nInspect router", sentPrompt);
        Assert.Contains(seenEvents, static e => e.Kind == StrixTeamStreamEventKind.Complete);
    }
}
