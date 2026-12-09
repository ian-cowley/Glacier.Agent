namespace Glacier.Agent.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Runtime;
using Glacier.Bundle.Budgeting;
using Xunit;

public sealed class ToolOutputEntropyCompactionTests
{
    private static string BuildVerboseBuildAndTestLog()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 14; i++)
        {
            sb.AppendLine("[INFO] 2026-12-09T08:00:00Z BuildWorker status=OK target=net10.0 elapsed=12ms cache=HIT");
        }
        sb.AppendLine("ERROR CS0103: The name 'DenseOrderBook' does not exist in the current context (PipelineCoordinator.cs:418)");
        for (int i = 0; i < 12; i++)
        {
            sb.AppendLine("[INFO] 2026-12-09T08:00:00Z BuildWorker status=OK target=net10.0 elapsed=12ms cache=HIT");
        }
        sb.AppendLine("FAIL: Test_RangeEncoder_CarryChain expected 0x9F42A1 but got 0x9F42A0 at byte offset 1024.");
        for (int i = 0; i < 12; i++)
        {
            sb.AppendLine("[INFO] 2026-12-09T08:00:00Z BuildWorker status=OK target=net10.0 elapsed=12ms cache=HIT");
        }
        sb.AppendLine("FATAL: Unhandled InvalidDataException in ColdChunkArchiveCodec.RestoreChunk (BLAKE3 checksum mismatch).");
        for (int i = 0; i < 14; i++)
        {
            sb.AppendLine("[INFO] 2026-12-09T08:00:00Z BuildWorker status=OK target=net10.0 elapsed=12ms cache=HIT");
        }
        return sb.ToString();
    }

    [Fact]
    public void ToolOutputCompactor_DisabledByDefault_LeavesOutputUntouched()
    {
        string raw = BuildVerboseBuildAndTestLog();
        var options = new ToolOutputCompactionOptions(); // Enabled = false by default

        string result = ToolOutputCompactor.Compact(raw, options, out bool wasCompacted, out _, out _);

        Assert.False(wasCompacted);
        Assert.Equal(raw, result);
    }

    [Fact]
    public void ToolOutputCompactor_EntropyPrune_RetainsBuriedErrorsAndBeatsHeadTailTruncate()
    {
        string verbose = BuildVerboseBuildAndTestLog();
        string[] criticalTokens = ["CS0103", "PipelineCoordinator.cs:418", "0x9F42A1", "ColdChunkArchiveCodec"];

        var entropyOpts = new ToolOutputCompactionOptions
        {
            Enabled = true,
            MaxToolOutputTokens = 120,
            Strategy = CompactionStrategy.EntropyPrune
        };

        var headTailOpts = new ToolOutputCompactionOptions
        {
            Enabled = true,
            MaxToolOutputTokens = 120,
            Strategy = CompactionStrategy.HeadTailTruncate
        };

        string entropyOut = ToolOutputCompactor.Compact(verbose, entropyOpts, out bool entropyCompacted, out int origTok, out int compTok);
        string headTailOut = ToolOutputCompactor.Compact(verbose, headTailOpts, out bool headTailCompacted, out _, out _);

        Assert.True(entropyCompacted);
        Assert.True(headTailCompacted);
        Assert.True(compTok <= 120, $"Compacted tokens ({compTok}) exceeded budget 120.");
        Assert.True(origTok > 1000);

        int entropyHits = criticalTokens.Count(t => entropyOut.Contains(t, StringComparison.Ordinal));
        int headTailHits = criticalTokens.Count(t => headTailOut.Contains(t, StringComparison.Ordinal));

        Assert.Equal(criticalTokens.Length, entropyHits);
        Assert.True(entropyHits > headTailHits, $"Expected EntropyPrune ({entropyHits}) > HeadTailTruncate ({headTailHits}).");

        // Verify original reading order preserved
        int p1 = entropyOut.IndexOf("CS0103", StringComparison.Ordinal);
        int p2 = entropyOut.IndexOf("0x9F42A1", StringComparison.Ordinal);
        int p3 = entropyOut.IndexOf("ColdChunkArchiveCodec", StringComparison.Ordinal);
        Assert.True(p1 >= 0 && p1 < p2 && p2 < p3);
    }

    [Fact]
    public async Task AgentExecutionEngine_WithEntropyToolOutputCompaction_PrunesOversizedToolOutputInPromptLoop()
    {
        string verboseLog = BuildVerboseBuildAndTestLog();
        string? secondStepPrompt = null;
        var events = new List<string>();

        var engine = new AgentExecutionEngine("agent-entropy-test", (ctx, _, _) =>
        {
            if (ctx.StepCount == 1)
            {
                return ValueTask.FromResult(new AgentStepDecision(
                    Output: "Running build diagnostics",
                    IsCompleted: false,
                    ToolName: "run_diagnostics",
                    ToolArgumentsJson: "{}"));
            }

            secondStepPrompt = ctx.Prompt;
            return ValueTask.FromResult(new AgentStepDecision(
                Output: "Diagnosed CS0103, 0x9F42A1, and ColdChunkArchiveCodec.",
                IsCompleted: true));
        });

        engine.RegisterTool(new DelegateAgentTool(
            "run_diagnostics",
            "Returns verbose build and test logs",
            "{}",
            (_, _) => ValueTask.FromResult(verboseLog)));

        engine.ConfigureToolOutputCompaction(new ToolOutputCompactionOptions
        {
            Enabled = true,
            MaxToolOutputTokens = 120,
            Strategy = CompactionStrategy.EntropyPrune
        });

        engine.EventPublished += e => events.Add(e.EventType);

        AgentResponse response = await engine.ExecuteLoopAsync("sess-1", "Investigate build failure", maxSteps: 4);

        Assert.True(response.IsCompleted);
        Assert.NotNull(secondStepPrompt);
        Assert.Contains("ToolOutputCompacted", events);
        Assert.True(secondStepPrompt!.Length < verboseLog.Length / 2, "Expected prompt tool output to be significantly compacted.");
        Assert.Contains("CS0103", secondStepPrompt, StringComparison.Ordinal);
        Assert.Contains("0x9F42A1", secondStepPrompt, StringComparison.Ordinal);
        Assert.Contains("ColdChunkArchiveCodec", secondStepPrompt, StringComparison.Ordinal);
    }
}
