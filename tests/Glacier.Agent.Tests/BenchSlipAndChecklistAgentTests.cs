using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;
using Glacier.Agent.Verification;
using Glacier.Agent.Workflows;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class BenchSlipAndChecklistAgentTests
{
    [Fact]
    public async Task BenchSlipHarness_DetectsBloatAndAccuracyGains_AndSerializesAot()
    {
        var tasks = new[] { new BenchSlipTask("t1", "Fix bug"), new BenchSlipTask("t2", "Add test") };

        // Same 100% pass rate, candidate uses 2.4x tokens -> PruneBloat
        BenchSlipComparisonReport bloat = await BenchSlipHarness.CompareAsync(
            "lean-2-rules",
            (_, _, _) => Task.FromResult(new BenchSlipExecutionOutcome(true, 100, 20)),
            "132-skills",
            (_, _, _) => Task.FromResult(new BenchSlipExecutionOutcome(true, 260, 28)),
            tasks,
            repetitions: 2);

        Assert.Equal(BenchSlipVerdict.PruneBloat, bloat.Verdict);
        Assert.Equal(1.0, bloat.Baseline.PassRate);
        Assert.Equal(1.0, bloat.Candidate.PassRate);
        Assert.Equal(2.4, bloat.TokenOverheadRatio);
        Assert.Equal(8, bloat.Samples.Count);

        string json = JsonSerializer.Serialize(bloat, AdkJsonContext.Default.BenchSlipComparisonReport);
        BenchSlipComparisonReport roundtrip = JsonSerializer.Deserialize(json, AdkJsonContext.Default.BenchSlipComparisonReport)!;
        Assert.Equal(BenchSlipVerdict.PruneBloat, roundtrip.Verdict);

        // Candidate boosts accuracy 0.5 -> 1.0 with modest 1.1x tokens -> AdoptCandidate
        int baseCall = 0;
        BenchSlipComparisonReport gain = await BenchSlipHarness.CompareAsync(
            "baseline",
            (_, _, _) => Task.FromResult(new BenchSlipExecutionOutcome((++baseCall % 2) == 0, 100, 20)),
            "checklist-first",
            (_, _, _) => Task.FromResult(new BenchSlipExecutionOutcome(true, 110, 22)),
            tasks,
            repetitions: 2);

        Assert.Equal(BenchSlipVerdict.AdoptCandidate, gain.Verdict);
        Assert.Equal(0.5, gain.PassRateDelta);
    }

    [Fact]
    public async Task ChecklistFirstAgent_GeneratesChecklist_InjectsIntoWorker_AndRemediates()
    {
        var seenPrompts = new List<string>();
        int workerAttempt = 0;
        var worker = new StubAgent("coder", (prompt, _) =>
        {
            seenPrompts.Add(prompt);
            workerAttempt++;
            return Task.FromResult(workerAttempt == 1 ? "Draft without tests." : "Implemented with passing unit tests.");
        });

        var plannerSvc = new StubLlmService("""
            1. Implement the feature
            2. Add unit tests
            3. Keep build warning-free
            """);

        var agent = new ChecklistFirstAgent(
            worker,
            "planner-model",
            verifier: (output, _) =>
            {
                bool ok = output.Contains("passing unit tests");
                return Task.FromResult(new ChecklistVerificationOutcome(ok, ok ? [] : ["Add unit tests"]));
            },
            maxRemediationRounds: 2);

        string result = await agent.RunAsync("Add retry backoff", plannerSvc);

        Assert.Equal("Implemented with passing unit tests.", result);
        Assert.NotNull(agent.LastReport);
        Assert.Equal(3, agent.LastReport!.ChecklistItems.Count);
        Assert.Equal(1, agent.LastReport.RemediationRounds);
        Assert.True(agent.LastReport.AllCriteriaPassed);
        Assert.Empty(agent.LastReport.FailedCriteria);
        Assert.Contains("1. [ ] Implement the feature", seenPrompts[0]);
        Assert.Contains("Add unit tests", seenPrompts[1]);
    }

    private sealed class StubAgent(string name, System.Func<string, ILlmService, Task<string>> run) : IAgent
    {
        public string Name => name;
        public string Description => "stub";
        public Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null) => run(prompt, llmService);
        public async IAsyncEnumerable<string> RunStreamingAsync(string prompt, ILlmService llmService, string? sessionId = null)
        {
            yield return await run(prompt, llmService);
        }
    }

    private sealed class StubLlmService(string reply) : ILlmService
    {
        public Task<LlmResponse> GenerateContentAsync(LlmRequest request)
            => Task.FromResult(new LlmResponse { Content = reply });

        public async IAsyncEnumerable<LlmResponse> StreamGenerateContentAsync(LlmRequest request)
        {
            yield return new LlmResponse { Content = reply };
            await Task.CompletedTask;
        }
    }
}
