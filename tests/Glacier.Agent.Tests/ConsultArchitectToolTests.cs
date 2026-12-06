namespace Glacier.Agent.Tests;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;
using Glacier.Agent.Tools;
using Xunit;

public class ConsultArchitectToolTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset initialUtc)
        {
            _utcNow = initialUtc;
        }

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class ScriptedLlmService : ILlmService
    {
        private readonly Func<LlmRequest, CancellationToken, Task<LlmResponse>> _handler;
        public List<LlmRequest> CapturedRequests { get; } = new();

        public ScriptedLlmService(Func<LlmRequest, CancellationToken, Task<LlmResponse>> handler)
        {
            _handler = handler;
        }

        public Task<LlmResponse> GenerateContentAsync(LlmRequest request)
        {
            CapturedRequests.Add(request);
            return _handler(request, CancellationToken.None);
        }

        public async IAsyncEnumerable<LlmResponse> StreamGenerateContentAsync(LlmRequest request)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    [Fact]
    public async Task ConsultAsync_ReturnsVerdict_AndPreservesByteIdenticalSystemPrefix()
    {
        var llm = new ScriptedLlmService((req, _) => Task.FromResult(new LlmResponse
        {
            Content = "PASS: Use Span<float> and hoist invariant dot-product loop.",
            Usage = new LlmUsage { PromptTokens = 120, CompletionTokens = 18 }
        }));

        var tool = new ConsultArchitectTool(llm, new ConsultArchitectOptions
        {
            Model = "Qwen3.8-27B-NariQ",
            StaticSystemPrefix = "FIXED_PREFIX_V1"
        });

        string r1Json = await ((ITool)tool).ExecuteAsync("""{"question":"Review SIMD kernel?","reason":"simd"}""");
        string r2Json = await ((IAgentTool)tool).ExecuteAsync("""{"question":"Check lock-free queue?","reason":"concurrency"}""", CancellationToken.None);

        var r1 = JsonSerializer.Deserialize(r1Json, AdkJsonContext.Default.ConsultArchitectResult)!;
        var r2 = JsonSerializer.Deserialize(r2Json, AdkJsonContext.Default.ConsultArchitectResult)!;

        Assert.Equal("ok", r1.Status);
        Assert.Equal("PASS: Use Span<float> and hoist invariant dot-product loop.", r1.Verdict);
        Assert.Equal(120, r1.PromptTokens);
        Assert.Equal(18, r1.CompletionTokens);
        Assert.False(r1.FallbackRecommended);

        Assert.Equal(2, llm.CapturedRequests.Count);
        Assert.Same(llm.CapturedRequests[0].SystemInstruction, llm.CapturedRequests[1].SystemInstruction);
        Assert.Equal("FIXED_PREFIX_V1", llm.CapturedRequests[0].SystemInstruction!.Parts[0].Text);
        Assert.Equal("ok", r2.Status);
    }

    [Fact]
    public async Task ConsultAsync_EscalationGate_SkipsTrivialRequestsAndAllowsTriggeredOnes()
    {
        var llm = new ScriptedLlmService((_, _) => Task.FromResult(new LlmResponse { Content = "Verdict" }));
        var tool = new ConsultArchitectTool(llm, new ConsultArchitectOptions
        {
            Model = "Qwen3.8-Flash-Next",
            RequireEscalationTrigger = true,
            MinConsecutiveFailuresForDebuggingEscalation = 2
        });

        var skipped = await tool.ConsultAsync("""{"question":"Format a date","reason":"general","consecutiveFailures":0}""");
        Assert.Equal("skipped", skipped.Status);
        Assert.True(skipped.FallbackRecommended);
        Assert.Empty(llm.CapturedRequests);

        var byFailures = await tool.ConsultAsync("""{"question":"Build fails CS0246","reason":"general","consecutiveFailures":2}""");
        Assert.Equal("ok", byFailures.Status);
        Assert.Single(llm.CapturedRequests);

        var byReason = await tool.ConsultAsync("""{"question":"Check memory barrier","reason":"concurrency","consecutiveFailures":0}""");
        Assert.Equal("ok", byReason.Status);
        Assert.Equal(2, llm.CapturedRequests.Count);
    }

    [Fact]
    public async Task ConsultAsync_TimeoutAndCircuitBreaker_TripsAndRecoversAfterCooldown()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        bool shouldHang = true;

        var llm = new ScriptedLlmService(async (_, _) =>
        {
            if (shouldHang)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            return new LlmResponse { Content = "Recovered verdict" };
        });

        var tool = new ConsultArchitectTool(llm, new ConsultArchitectOptions
        {
            Model = "Qwen3.8-27B",
            Timeout = TimeSpan.FromMilliseconds(40),
            CircuitBreakerFailureThreshold = 2,
            CircuitBreakerCooldown = TimeSpan.FromSeconds(30)
        }, clock);

        var t1 = await tool.ConsultAsync("""{"question":"Q1"}""");
        Assert.Equal("timeout", t1.Status);
        Assert.True(t1.FallbackRecommended);
        Assert.Equal(1, tool.ConsecutiveFailures);
        Assert.False(tool.IsCircuitOpen);

        var t2 = await tool.ConsultAsync("""{"question":"Q2"}""");
        Assert.Equal("timeout", t2.Status);
        Assert.Equal(2, tool.ConsecutiveFailures);
        Assert.True(tool.IsCircuitOpen);

        // While circuit is open, remote service must NOT be invoked.
        int callsBeforeOpen = llm.CapturedRequests.Count;
        var openRes = await tool.ConsultAsync("""{"question":"Q3"}""");
        Assert.Equal("circuit_open", openRes.Status);
        Assert.True(openRes.FallbackRecommended);
        Assert.Equal(callsBeforeOpen, llm.CapturedRequests.Count);

        // Advance fake clock past cooldown -> half-open probe succeeds and resets circuit.
        shouldHang = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        var recovered = await tool.ConsultAsync("""{"question":"Q4"}""");
        Assert.Equal("ok", recovered.Status);
        Assert.Equal("Recovered verdict", recovered.Verdict);
        Assert.Equal(0, tool.ConsecutiveFailures);
        Assert.False(tool.IsCircuitOpen);
    }

    [Fact]
    public async Task ConsultAsync_InvalidJson_ReturnsErrorCleanly()
    {
        var llm = new ScriptedLlmService((_, _) => Task.FromResult(new LlmResponse { Content = "unused" }));
        var tool = new ConsultArchitectTool(llm, new ConsultArchitectOptions { Model = "Qwen3.8-27B" });

        var res = await tool.ConsultAsync("{not-valid-json");
        Assert.Equal("error", res.Status);
        Assert.True(res.FallbackRecommended);
        Assert.Empty(llm.CapturedRequests);
    }
}
