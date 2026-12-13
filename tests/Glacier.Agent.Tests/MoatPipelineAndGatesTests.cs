using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Sandbox;
using Glacier.Agent.Serialization;
using Glacier.Agent.Workflows;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class MoatPipelineAndGatesTests
{
    private sealed class RoleScriptedAgent : IAgent
    {
        private readonly Func<string, int, string> _handler;
        private int _calls;

        public string Name { get; }
        public string Description { get; }
        public List<string> ReceivedPrompts { get; } = new();

        public RoleScriptedAgent(string name, string description, Func<string, int, string> handler)
        {
            Name = name;
            Description = description;
            _handler = handler;
        }

        public Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null)
        {
            ReceivedPrompts.Add(prompt);
            int call = Interlocked.Increment(ref _calls);
            return Task.FromResult(_handler(prompt, call));
        }

        public async IAsyncEnumerable<string> RunStreamingAsync(string prompt, ILlmService llmService, string? sessionId = null)
        {
            string res = await RunAsync(prompt, llmService, sessionId).ConfigureAwait(false);
            yield return res;
        }
    }

    private sealed class DummyLlmService : ILlmService, IDisposable
    {
        public Task<LlmResponse> GenerateContentAsync(LlmRequest request)
            => Task.FromResult(new LlmResponse { Content = "ok" });

        public async IAsyncEnumerable<LlmResponse> StreamGenerateContentAsync(LlmRequest request)
        {
            yield return new LlmResponse { Content = "ok" };
            await Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task NumericalParityGate_ComputesExactMetrics_AndRejectsDivergenceAndNonFinite()
    {
        float[] reference = [1.0f, -2.5f, 4.0f, 8.0f, 0.25f, -0.5f];
        float[] closeCandidate = [1.0001f, -2.5002f, 4.0003f, 8.0001f, 0.25005f, -0.50002f];

        NumericalParityMetrics passMetrics = NumericalParityGate.ComputeMetrics(closeCandidate, reference);
        Assert.True(passMetrics.Passed);
        Assert.False(passMetrics.HasNonFinite);
        Assert.True(passMetrics.MaxRelativeError <= 1e-3);
        Assert.True(passMetrics.CosineSimilarity >= 0.9995);

        float[] badCandidate = [1.0f, -2.5f, 4.5f, 8.0f, 0.25f, -0.5f];
        var parityGate = NumericalParityGate.FromArraySampler((_, _) => ValueTask.FromResult((badCandidate, reference)));
        var ctx = new HardwareGateContext(
            new VerificationContext("validator", "orig", "curr", "", 1),
            ParityThresholds: new NumericalParityThresholds(MaxAbsoluteError: 0.1, MaxRelativeError: 1e-3, MinCosineSimilarity: 0.9995));

        HardwareGateOutcome failOutcome = await parityGate.EvaluateAsync(ctx);
        Assert.False(failOutcome.Passed);
        Assert.NotNull(failOutcome.ParityMetrics);
        Assert.False(failOutcome.ParityMetrics!.Passed);
        Assert.Contains(failOutcome.Issues!, i => i.Code == "parity_rel_error_exceeded");

        float[] nanCandidate = [1.0f, float.NaN, 4.0f, 8.0f, 0.25f, -0.5f];
        NumericalParityMetrics nanMetrics = NumericalParityGate.ComputeMetrics(nanCandidate, reference);
        Assert.True(nanMetrics.HasNonFinite);
        Assert.False(nanMetrics.Passed);
    }

    [Fact]
    public async Task MinimalDiffHygieneGate_EnforcesScope_AndDetectsWave32Hardcoding()
    {
        string cleanDiff = """
            --- a/Glacier.Tune/Gpu/Kernels/tune_bwd.cu
            +++ b/Glacier.Tune/Gpu/Kernels/tune_bwd.cu
            @@ -10,2 +10,5 @@
            +#ifdef __HIP_PLATFORM_AMD__
            +#include "hip_compat.cuh"
            +#endif
             __device__ float reduce(float v) {
            -    for (int off = 16; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffff, v, off);
            +    for (int off = warpSize >> 1; off > 0; off >>= 1) v += __shfl_down_sync(0xffffffff, v, off);
                 return v;
             }
            """;

        var policy = new DiffHygienePolicy(
            MaxChangedFiles: 4,
            MaxChangedLines: 50,
            MaxPatchExpansionRatio: 5.0,
            RequireWavefrontGuardForWarpShuffle: true,
            DisallowHardcodedWarpSize32: true,
            AllowedPathPrefixes: new List<string> { "Glacier.Tune/" },
            ForbiddenPathPrefixes: new List<string> { "Glacier.Predict/" });

        var gate = new MinimalDiffHygieneGate(policy);
        HardwareGateOutcome pass = await gate.EvaluateAsync(new HardwareGateContext(
            new VerificationContext("reviewer", "p", "p", cleanDiff, 1),
            PatchOrDiffText: cleanDiff));

        Assert.True(pass.Passed);
        Assert.NotNull(pass.DiffReport);
        Assert.Equal(1, pass.DiffReport!.ChangedFilesCount);
        Assert.Equal(4, pass.DiffReport.LinesAdded);
        Assert.Equal(1, pass.DiffReport.LinesRemoved);

        string badDiff = """
            --- a/Glacier.Predict/Secrets.cs
            +++ b/Glacier.Predict/Secrets.cs
            @@ -1,1 +1,2 @@
            +    val += __shfl_down(val, offset, 32);
            """;

        HardwareGateOutcome fail = await gate.EvaluateAsync(new HardwareGateContext(
            new VerificationContext("reviewer", "p", "p", badDiff, 1),
            PatchOrDiffText: badDiff));

        Assert.False(fail.Passed);
        Assert.NotNull(fail.DiffReport);
        Assert.True(fail.DiffReport!.Violations.Count >= 2);
    }

    [Fact]
    public async Task SandboxCompileGate_ExecutesRealSandboxedCommand_AndParsesCompilerErrors()
    {
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string exe = isWindows ? "cmd.exe" : "/bin/sh";

        var passGate = new SandboxCompileGate(
            _ => new SandboxOptions
            {
                ExecutablePath = exe,
                Arguments = isWindows ? new[] { "/c", "echo hipcc compile ok" } : new[] { "-c", "echo hipcc compile ok" },
                EnableNamespaceIsolation = false,
                Timeout = TimeSpan.FromSeconds(5)
            },
            new OsProcessSandbox(),
            name: "hipcc_pass_gate",
            targetArch: "gfx1150");

        HardwareGateOutcome passOutcome = await passGate.EvaluateAsync(
            new HardwareGateContext(new VerificationContext("validator", "p", "p", "ok", 1)));
        Assert.True(passOutcome.Passed);
        Assert.Equal("gfx1150", passOutcome.TargetArch);

        var failGate = new SandboxCompileGate(
            _ => new SandboxOptions
            {
                ExecutablePath = exe,
                Arguments = isWindows
                    ? new[] { "/c", "echo error: use of undeclared identifier '__builtin_amdgcn_sudot4' 1>&2 && exit /b 1" }
                    : new[] { "-c", "echo \"error: use of undeclared identifier '__builtin_amdgcn_sudot4'\" >&2; exit 1" },
                EnableNamespaceIsolation = false,
                Timeout = TimeSpan.FromSeconds(5)
            },
            new OsProcessSandbox(),
            name: "hipcc_fail_gate",
            targetArch: "gfx942");

        HardwareGateOutcome failOutcome = await failGate.EvaluateAsync(
            new HardwareGateContext(new VerificationContext("validator", "p", "p", "bad", 1)));
        Assert.False(failOutcome.Passed);
        Assert.Contains("__gfx11__", failOutcome.SuggestedFix!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TargetArchitectureGate_ValidatesWave32Wave64AndWindowsTargets_AndFailsClosed()
    {
        var emptyGate = new TargetArchitectureGate(
            Array.Empty<HardwareTargetSpec>(),
            (_, _, _) => ValueTask.FromResult(new HardwareGateOutcome("t", HardwareGateKind.TargetWave32, true, "ok")));
        HardwareGateOutcome emptyOutcome = await emptyGate.EvaluateAsync(
            new HardwareGateContext(new VerificationContext("validator", "p", "p", "out", 1)));
        Assert.False(emptyOutcome.Passed);
        Assert.Contains(emptyOutcome.Issues!, i => i.Code == "missing_targets");

        var targets = new List<HardwareTargetSpec>
        {
            new("rdna35-evo", "gfx1150", 32, HardwareTargetPlatform.LinuxRocm),
            new("rdna3", "gfx1100", 32, HardwareTargetPlatform.LinuxRocm),
            new("rdna4", "gfx1200", 32, HardwareTargetPlatform.LinuxRocm),
            new("cdna2", "gfx90a", 64, HardwareTargetPlatform.LinuxRocm),
            new("cdna3", "gfx942", 64, HardwareTargetPlatform.LinuxRocm),
            new("win-890m", "gfx1150", 32, HardwareTargetPlatform.WindowsHip)
        };

        var multiTargetGate = new TargetArchitectureGate(
            targets,
            (target, ctx, _) =>
            {
                bool wave64Safe = ctx.Verification.CandidateOutput.Contains("warpSize", StringComparison.Ordinal);
                if (target.WavefrontSize == 64 && !wave64Safe)
                {
                    return ValueTask.FromResult(new HardwareGateOutcome(
                        GateName: $"target:{target.TargetId}",
                        Kind: HardwareGateKind.TargetWave64,
                        Passed: false,
                        Summary: $"Wave64 failed on {target.Architecture}",
                        FailureReason: $"Hardcoded Wave32 shuffle broke {target.Architecture} Wave64.",
                        SuggestedFix: "Use warpSize / __AMDGCN_WAVEFRONT_SIZE.",
                        TargetArch: target.Architecture));
                }

                return ValueTask.FromResult(new HardwareGateOutcome(
                    GateName: $"target:{target.TargetId}",
                    Kind: target.Platform == HardwareTargetPlatform.WindowsHip ? HardwareGateKind.TargetWindowsRuntime : HardwareGateKind.TargetWave32,
                    Passed: true,
                    Summary: $"Passed {target.Architecture}",
                    TargetArch: target.Architecture));
            });

        HardwareGateOutcome failWave64 = await multiTargetGate.EvaluateAsync(
            new HardwareGateContext(new VerificationContext("validator", "p", "p", "__shfl_down(v, d, 32)", 1)));
        Assert.False(failWave64.Passed);
        Assert.Contains("gfx90a", failWave64.TargetArch!, StringComparison.Ordinal);
        Assert.Contains("gfx942", failWave64.TargetArch!, StringComparison.Ordinal);

        HardwareGateOutcome passAll = await multiTargetGate.EvaluateAsync(
            new HardwareGateContext(new VerificationContext("validator", "p", "p", "warpSize", 2)));
        Assert.True(passAll.Passed);
        Assert.Contains("gfx1150(w32)", passAll.Summary, StringComparison.Ordinal);
        Assert.Contains("gfx942(w64)", passAll.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HardwareGatedMigrationPipeline_RepairsFailure_AndCompoundsPersistedSkillLessons()
    {
        string tempSkillPath = Path.Combine(Path.GetTempPath(), $"glacier-moat-skills-{Guid.NewGuid():N}.json");
        try
        {
            using var skillStore = new FileMoatSkillStore(tempSkillPath);
            using var llm = new DummyLlmService();

            var targets = new List<HardwareTargetSpec>
            {
                new("rdna35-w32", "gfx1150", 32, HardwareTargetPlatform.LinuxRocm),
                new("cdna3-w64", "gfx942", 64, HardwareTargetPlatform.LinuxRocm),
                new("win-hip", "gfx1150", 32, HardwareTargetPlatform.WindowsHip)
            };

            var policy = new DiffHygienePolicy(
                MaxChangedFiles: 4,
                MaxChangedLines: 100,
                RequireWavefrontGuardForWarpShuffle: true,
                DisallowHardcodedWarpSize32: true,
                AllowedPathPrefixes: new List<string> { "Glacier.Tune/" });

            IHardwareValidationGate[] buildGates() =>
            [
                new MinimalDiffHygieneGate(policy),
                new TargetArchitectureGate(targets, (t, ctx, _) =>
                {
                    bool ok = ctx.PatchOrDiffText!.Contains("warpSize", StringComparison.Ordinal);
                    return ValueTask.FromResult(new HardwareGateOutcome(
                        $"arch:{t.Architecture}",
                        t.WavefrontSize == 64 ? HardwareGateKind.TargetWave64 : HardwareGateKind.TargetWave32,
                        ok,
                        ok ? $"{t.Architecture} ok" : $"{t.Architecture} failed",
                        ok ? null : $"Wavefront mismatch on {t.Architecture}: hardcoded 32 in __shfl_down.",
                        SuggestedFix: "Use warpSize / hip_compat.cuh.",
                        TargetArch: t.Architecture));
                }),
                NumericalParityGate.FromArraySampler((ctx, _) =>
                {
                    float[] reference = [1.0f, 2.0f, 3.0f, 4.0f];
                    float[] actual = ctx.PatchOrDiffText!.Contains("warpSize", StringComparison.Ordinal)
                        ? [1.0001f, 2.0001f, 3.0001f, 4.0001f]
                        : [1.0f, 2.0f, 0.0f, 0.0f];
                    return ValueTask.FromResult((actual, reference));
                })
            ];

            // Run 1: Porter initially emits hardcoded 32, fails Wave64 + hygiene + parity, then fixes on attempt 2.
            var intake1 = new RoleScriptedAgent("intake", "Intake", (p, _) => $"[INTAKE]\n{p}");
            var planner1 = new RoleScriptedAgent("planner", "Planner", (p, _) => $"[PLAN]\n{p}");
            var porter1 = new RoleScriptedAgent("porter", "Porter", (p, attempt) =>
            {
                if (attempt == 1)
                {
                    return """
                        --- a/Glacier.Tune/Kernels/bwd.cu
                        +++ b/Glacier.Tune/Kernels/bwd.cu
                        @@ -1,1 +1,1 @@
                        +val += __shfl_down(val, off, 32);
                        """;
                }
                return """
                    --- a/Glacier.Tune/Kernels/bwd.cu
                    +++ b/Glacier.Tune/Kernels/bwd.cu
                    @@ -1,1 +1,2 @@
                    +#include "hip_compat.cuh"
                    +for (int off = warpSize >> 1; off > 0; off >>= 1) val += __shfl_down(val, off, warpSize);
                    """;
            });
            var reviewer1 = new RoleScriptedAgent("reviewer", "Reviewer", (p, _) => p);

            var pipeline1 = new HardwareGatedMigrationPipeline(
                "moat-cuda-rocm",
                "MOAT 5-agent pipeline",
                intake1,
                planner1,
                porter1,
                reviewer1,
                buildGates(),
                new MoatPipelineOptions { MaxRepairTurns = 4 },
                skillStore);

            var request = new MoatMigrationRequest(
                TaskId: "port-tune-bwd",
                SourceSummary: "Port tune_bwd.cu warp reductions to Wave32+Wave64 HIP.",
                TargetRepository: "Glacier.Tune",
                SourceFiles: new List<string> { "Glacier.Tune/Kernels/bwd.cu" },
                Targets: targets,
                ParityThresholds: new NumericalParityThresholds(MaxAbsoluteError: 1e-2, MaxRelativeError: 1e-3, MinCosineSimilarity: 0.9995),
                DiffPolicy: policy);

            MoatMigrationResult res1 = await pipeline1.ExecuteAsync(request, llm);

            Assert.True(res1.Succeeded);
            Assert.False(res1.CircuitBreakerTripped);
            Assert.Equal(2, res1.RepairAttempts);
            Assert.NotEmpty(res1.ExtractedLessons);
            Assert.Contains(res1.ExtractedLessons, l => l.Category == MoatFailureCategory.WavefrontMismatch);
            Assert.True(File.Exists(tempSkillPath));

            // Run 2: Fresh store instance loads persisted lessons from disk; Intake receives them and Porter passes on Attempt 1.
            using var skillStoreReloaded = new FileMoatSkillStore(tempSkillPath);
            var intake2 = new RoleScriptedAgent("intake2", "Intake", (p, _) => p);
            var planner2 = new RoleScriptedAgent("planner2", "Planner", (p, _) => p);
            var porter2 = new RoleScriptedAgent("porter2", "Porter", (p, _) =>
                p.Contains("[COMPOUNDED SKILL LESSONS]", StringComparison.Ordinal)
                    ? """
                      --- a/Glacier.Tune/Kernels/bwd.cu
                      +++ b/Glacier.Tune/Kernels/bwd.cu
                      @@ -1,1 +1,2 @@
                      +#include "hip_compat.cuh"
                      +for (int off = warpSize >> 1; off > 0; off >>= 1) val += __shfl_down(val, off, warpSize);
                      """
                    : "missing lessons");
            var reviewer2 = new RoleScriptedAgent("reviewer2", "Reviewer", (p, _) => p);

            var pipeline2 = new HardwareGatedMigrationPipeline(
                "moat-cuda-rocm-2",
                "MOAT 5-agent pipeline with recalled lessons",
                intake2,
                planner2,
                porter2,
                reviewer2,
                buildGates(),
                new MoatPipelineOptions { MaxRepairTurns = 3 },
                skillStoreReloaded);

            MoatMigrationResult res2 = await pipeline2.ExecuteAsync(request with { TaskId = "port-tune-bwd-2" }, llm);

            Assert.True(res2.Succeeded);
            Assert.Equal(1, res2.RepairAttempts);
            Assert.NotEmpty(res2.AppliedLessons);
            Assert.Contains("[COMPOUNDED SKILL LESSONS]", intake2.ReceivedPrompts[0], StringComparison.Ordinal);

            // Verify AOT round-trip serialization of MoatMigrationResult
            string json = res2.ToJson();
            MoatMigrationResult? deserialized = JsonSerializer.Deserialize(json, AdkJsonContext.Default.MoatMigrationResult);
            Assert.NotNull(deserialized);
            Assert.Equal(res2.TaskId, deserialized!.TaskId);
            Assert.True(deserialized.Succeeded);
        }
        finally
        {
            if (File.Exists(tempSkillPath)) File.Delete(tempSkillPath);
        }
    }

    [Fact]
    public async Task HardwareGatedMigrationPipeline_ReviewerRejection_ShortCircuitsExpensiveHardwareGate()
    {
        using var llm = new DummyLlmService();
        int hardwareCalls = 0;

        var intake = new RoleScriptedAgent("intake", "Intake", (p, _) => p);
        var planner = new RoleScriptedAgent("planner", "Planner", (p, _) => p);
        var porter = new RoleScriptedAgent("porter", "Porter", (_, attempt) =>
            attempt == 1 ? "bad-unreviewed-patch" : "clean-reviewed-patch");
        var reviewer = new RoleScriptedAgent("reviewer", "Reviewer", (p, attempt) =>
            attempt == 1 ? "[REVIEW_REJECTED] Missing hip_compat.cuh include." : p);

        var hardwareGate = DelegateHardwareValidationGate.Create(
            "expensive_remote_hipcc",
            HardwareGateKind.Compile,
            ctx =>
            {
                Interlocked.Increment(ref hardwareCalls);
                return new HardwareGateOutcome("expensive_remote_hipcc", HardwareGateKind.Compile, true, "Compiled ok");
            });

        var pipeline = new HardwareGatedMigrationPipeline(
            "moat-review-gate",
            "Reviewer gate test",
            intake,
            planner,
            porter,
            reviewer,
            new[] { hardwareGate },
            new MoatPipelineOptions
            {
                MaxRepairTurns = 3,
                FailFastOnGateFailure = true,
                EnforceReviewerApprovalGate = true
            });

        MoatMigrationResult result = await pipeline.ExecuteAsync(
            new MoatMigrationRequest(
                "review-shortcircuit",
                "Verify reviewer rejection short-circuits hardware execution.",
                "Glacier.Compute",
                new List<string> { "HipEmitter.cs" },
                new List<HardwareTargetSpec>()),
            llm);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.RepairAttempts);
        Assert.Equal(1, hardwareCalls);
    }

    [Fact]
    public async Task HardwareGatedMigrationPipeline_TripsCircuitBreaker_WhenRepairsExhausted()
    {
        using var llm = new DummyLlmService();
        var events = new List<AgentEvent>();

        var intake = new RoleScriptedAgent("intake", "Intake", (p, _) => p);
        var planner = new RoleScriptedAgent("planner", "Planner", (p, _) => p);
        var porter = new RoleScriptedAgent("porter", "Porter", (_, attempt) => $"broken-patch-{attempt}");
        var reviewer = new RoleScriptedAgent("reviewer", "Reviewer", (p, _) => p);

        var failingGate = DelegateHardwareValidationGate.Create(
            "always_fail_parity",
            HardwareGateKind.NumericalParity,
            _ => new HardwareGateOutcome(
                "always_fail_parity",
                HardwareGateKind.NumericalParity,
                false,
                "Parity failed",
                "Max relative error 2.500E-01 exceeds threshold 1.000E-03."));

        var pipeline = new HardwareGatedMigrationPipeline(
            "moat-breaker",
            "Circuit breaker test",
            intake,
            planner,
            porter,
            reviewer,
            new[] { failingGate },
            new MoatPipelineOptions { MaxRepairTurns = 2, EnableCompoundingSkillLoop = false });

        pipeline.EventPublished += ev => events.Add(ev);

        MoatMigrationResult result = await pipeline.ExecuteAsync(
            new MoatMigrationRequest(
                "breaker-task",
                "Test circuit breaker",
                "Glacier.Inference",
                new List<string> { "gemm_mma.cuh" },
                new List<HardwareTargetSpec>()),
            llm);

        Assert.False(result.Succeeded);
        Assert.True(result.CircuitBreakerTripped);
        Assert.Equal(2, result.RepairAttempts);
        Assert.Contains(events, e => e.EventType == "VerificationCircuitBreakerTripped");
    }

    [Fact]
    public async Task HardwareGatedMigrationPipeline_ComposesInsideSequentialAgent_AndSerializesViaAotContext()
    {
        using var llm = new DummyLlmService();
        var pipeline = new HardwareGatedMigrationPipeline(
            "moat-seq-member",
            "Composable MOAT IAgent",
            new RoleScriptedAgent("intake", "Intake", (p, _) => p),
            new RoleScriptedAgent("planner", "Planner", (p, _) => p),
            new RoleScriptedAgent("porter", "Porter", (_, _) =>
                "--- a/Glacier.Compute/HipEmitter.cs\n+++ b/Glacier.Compute/HipEmitter.cs\n@@ -1,1 +1,1 @@\n+// warpSize ok"),
            new RoleScriptedAgent("reviewer", "Reviewer", (p, _) => p),
            new IHardwareValidationGate[]
            {
                new MinimalDiffHygieneGate(new DiffHygienePolicy(AllowedPathPrefixes: new List<string> { "Glacier.Compute/" }))
            },
            new MoatPipelineOptions { ReturnStructuredJsonFromRunAsync = true });

        var downstream = new RoleScriptedAgent("downstream", "Downstream", (p, _) => $"wrapped:{p.Length}");
        var seq = new SequentialAgent("outer-seq", "Outer workflow", new IAgent[] { pipeline, downstream });

        string final = await seq.RunAsync("Lower FFN kernel to HIP.", llm, "seq-session");
        Assert.StartsWith("wrapped:", final, StringComparison.Ordinal);
        Assert.NotNull(pipeline.LastResult);
        Assert.True(pipeline.LastResult!.Succeeded);

        string json = pipeline.LastResult.ToJson();
        MoatMigrationResult? roundTripped = JsonSerializer.Deserialize(json, AdkJsonContext.Default.MoatMigrationResult);
        Assert.NotNull(roundTripped);
        Assert.Equal("seq-session", roundTripped!.TaskId);
        Assert.Equal(2, roundTripped.FinalGateOutcomes.Count);
        Assert.NotNull(roundTripped.FinalGateOutcomes[1].DiffReport);

        var catalog = new MoatLessonCatalog(1, new List<MoatSkillLesson>
        {
            MoatLessonExtractor.ExtractFromOutcome(new HardwareGateOutcome("g1", HardwareGateKind.NumericalParity, false, "bad", "cos < 0.9995"))
        });
        string catJson = JsonSerializer.Serialize(catalog, AdkIndentedJsonContext.Default.MoatLessonCatalog);
        MoatLessonCatalog? catRoundTrip = JsonSerializer.Deserialize(catJson, AdkJsonContext.Default.MoatLessonCatalog);
        Assert.NotNull(catRoundTrip);
        Assert.Single(catRoundTrip!.Lessons);
        Assert.Equal(MoatFailureCategory.NumericalDivergence, catRoundTrip.Lessons[0].Category);
    }
}
