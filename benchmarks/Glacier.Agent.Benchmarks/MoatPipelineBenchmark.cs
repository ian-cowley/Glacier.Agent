namespace Glacier.Agent.Benchmarks;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Glacier.Agent.Llm;
using Glacier.Agent.Workflows;

[MemoryDiagnoser]
public class MoatPipelineBenchmark
{
    private float[] _reference = null!;
    private float[] _candidate = null!;
    private NumericalParityThresholds _thresholds = null!;
    private string _samplePatch = null!;
    private DiffHygienePolicy _diffPolicy = null!;
    private InMemoryMoatSkillStore _skillStore = null!;
    private HardwareGatedMigrationPipeline _pipeline = null!;
    private MoatMigrationRequest _request = null!;
    private BenchLlmService _llm = null!;

    private sealed class BenchAgent(string name, string fixedOutput) : IAgent
    {
        public string Name => name;
        public string Description => name;

        public Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null)
            => Task.FromResult(fixedOutput);

        public async IAsyncEnumerable<string> RunStreamingAsync(string prompt, ILlmService llmService, string? sessionId = null)
        {
            yield return fixedOutput;
            await Task.CompletedTask;
        }
    }

    private sealed class BenchLlmService : ILlmService
    {
        public Task<LlmResponse> GenerateContentAsync(LlmRequest request)
            => Task.FromResult(new LlmResponse { Content = "ok" });

        public async IAsyncEnumerable<LlmResponse> StreamGenerateContentAsync(LlmRequest request)
        {
            yield return new LlmResponse { Content = "ok" };
            await Task.CompletedTask;
        }
    }

    [GlobalSetup]
    public void Setup()
    {
        const int n = 4096;
        _reference = new float[n];
        _candidate = new float[n];
        var rng = new Random(17);
        for (int i = 0; i < n; i++)
        {
            float v = (float)(rng.NextDouble() * 4.0 - 2.0);
            _reference[i] = v;
            _candidate[i] = v + 1e-5f;
        }

        _thresholds = new NumericalParityThresholds(MaxAbsoluteError: 1e-2, MaxRelativeError: 1e-3, MinCosineSimilarity: 0.9995);

        _samplePatch = """
            --- a/Glacier.Inference/Gpu/Kernels/common.cuh
            +++ b/Glacier.Inference/Gpu/Kernels/common.cuh
            @@ -134,3 +134,5 @@
            +#ifdef __HIP_PLATFORM_AMD__
            +#include "hip_compat.cuh"
            +#endif
             __device__ __forceinline__ float warp_reduce_sum(float val) {
            -    for (int offset = 16; offset > 0; offset /= 2) val += __shfl_down_sync(0xffffffff, val, offset);
            +    for (int offset = warpSize >> 1; offset > 0; offset >>= 1) val += __shfl_down_sync(0xffffffff, val, offset);
                 return val;
             }
            """;

        _diffPolicy = new DiffHygienePolicy(
            AllowedPathPrefixes: new List<string> { "Glacier.Inference/" });

        var seeds = new List<MoatSkillLesson>(50);
        for (int i = 0; i < 50; i++)
        {
            seeds.Add(new MoatSkillLesson(
                LessonId: $"seed-{i}",
                Title: $"Lesson {i}: Wave64 warpSize guard",
                Category: MoatFailureCategory.WavefrontMismatch,
                GateName: "target_arch",
                TriggerPattern: i == 0 ? "__shfl" : $"pattern_{i}",
                RootCause: "Hardcoded 32-lane shuffle",
                RemediationRule: "Use warpSize and hip_compat.cuh",
                TargetArchitectures: new List<string> { "gfx1150", "gfx942" }));
        }
        _skillStore = new InMemoryMoatSkillStore(seeds);
        _llm = new BenchLlmService();

        _pipeline = new HardwareGatedMigrationPipeline(
            "moat-bench",
            "MOAT benchmark pipeline",
            new BenchAgent("intake", "intake-ok"),
            new BenchAgent("planner", "plan-ok"),
            new BenchAgent("porter", _samplePatch),
            new BenchAgent("reviewer", _samplePatch),
            new IHardwareValidationGate[]
            {
                new MinimalDiffHygieneGate(_diffPolicy),
                NumericalParityGate.FromArraySampler((_, _) => ValueTask.FromResult((_candidate, _reference)), _thresholds)
            },
            new MoatPipelineOptions { MaxRepairTurns = 2 },
            _skillStore);

        _request = new MoatMigrationRequest(
            TaskId: "bench-task",
            SourceSummary: "Port common.cuh __shfl warp reduction to gfx1150 and gfx942.",
            TargetRepository: "Glacier.Inference",
            SourceFiles: new List<string> { "Glacier.Inference/Gpu/Kernels/common.cuh" },
            Targets: new List<HardwareTargetSpec>
            {
                new("evo-w32", "gfx1150", 32, HardwareTargetPlatform.LinuxRocm),
                new("cdna-w64", "gfx942", 64, HardwareTargetPlatform.LinuxRocm)
            },
            ParityThresholds: _thresholds,
            DiffPolicy: _diffPolicy);
    }

    [Benchmark]
    public NumericalParityMetrics NumericalParityGate_ComputeMetrics_4096()
        => NumericalParityGate.ComputeMetrics(_candidate, _reference, _thresholds);

    [Benchmark]
    public DiffHygieneReport MinimalDiffHygieneGate_AnalyzePatch()
        => MinimalDiffHygieneGate.AnalyzePatch(_samplePatch, _diffPolicy);

    [Benchmark]
    public ValueTask<IReadOnlyList<MoatSkillLesson>> MoatSkillStore_QueryRelevant_50()
        => _skillStore.QueryRelevantAsync("common.cuh __shfl gfx942 warpSize", 5);

    [Benchmark]
    public Task<MoatMigrationResult> HardwareGatedMigrationPipeline_ExecuteAsync()
        => _pipeline.ExecuteAsync(_request, _llm);
}
