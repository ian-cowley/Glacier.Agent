using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Sandbox;
using Glacier.Agent.Serialization;
using Glacier.Agent.Workflows;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class HillClimbGatesTests
{
    private static HardwareGateContext CreateContext(
        string candidateOutput = "",
        string? patchOrDiffText = null,
        string? targetFile = null,
        string? originalContent = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new HardwareGateContext(
            new VerificationContext("validator", originalContent ?? string.Empty, candidateOutput, candidateOutput, 1),
            PatchOrDiffText: patchOrDiffText,
            Metadata: metadata)
        {
            TargetFile = targetFile,
            OriginalContent = originalContent
        };
    }

    private sealed class StubSandboxExecutor : ISandboxExecutor
    {
        private readonly Func<SandboxOptions, SandboxExecutionResult> _handler;

        public StubSandboxExecutor(Func<SandboxOptions, SandboxExecutionResult> handler)
        {
            _handler = handler;
        }

        public ValueTask<SandboxExecutionResult> ExecuteAsync(SandboxOptions options, CancellationToken ct = default)
            => ValueTask.FromResult(_handler(options));
    }

    [Fact]
    public void AdkJsonContext_RoundTrips_AllHillClimbModels_ZeroReflection()
    {
        var thresholds = HoldoutParityThresholds.Fp32;
        string thresholdsJson = JsonSerializer.Serialize(thresholds, AdkJsonContext.Default.HoldoutParityThresholds);
        HoldoutParityThresholds? thresholdsBack = JsonSerializer.Deserialize(thresholdsJson, AdkJsonContext.Default.HoldoutParityThresholds);
        Assert.Equal(thresholds, thresholdsBack);
        Assert.Null(thresholdsBack!.MaxAbsoluteError);
        Assert.Null(thresholdsBack.MaxRelativeError);

        var holdoutReport = new HoldoutParityReport(
            TotalShapesEvaluated: 2,
            VisibleShapesEvaluated: 1,
            HiddenHoldoutShapesEvaluated: 1,
            WorstL2RelativeError: 4.2e-5,
            WorstCosineSimilarity: 0.999995,
            WorstMaxAbsoluteError: 1.5e-4,
            WorstMaxRelativeError: 8.1e-4,
            AnyNonFinite: false,
            GreedyTokenParityPassed: true,
            ShapeOutcomes:
            [
                new HoldoutParityShapeOutcome("vis_4096", false, 4096, 1.0e-5, 0.999999, 5.0e-5, 2.0e-4, false, true),
                new HoldoutParityShapeOutcome("holdout_b3_prime", true, 127, 4.2e-5, 0.999995, 1.5e-4, 8.1e-4, false, true)
            ],
            Passed: true);
        string holdoutJson = JsonSerializer.Serialize(holdoutReport, AdkJsonContext.Default.HoldoutParityReport);
        HoldoutParityReport? holdoutBack = JsonSerializer.Deserialize(holdoutJson, AdkJsonContext.Default.HoldoutParityReport);
        Assert.NotNull(holdoutBack);
        Assert.Equal(2, holdoutBack!.TotalShapesEvaluated);
        Assert.Equal(2, holdoutBack.ShapeOutcomes.Count);
        Assert.True(holdoutBack.GreedyTokenParityPassed);

        var benchReport = new BenchmarkSignificanceReport(
            PairCount: 5,
            BaselineQ1Us: 100.0,
            BaselineMedianUs: 102.0,
            BaselineQ3Us: 104.0,
            CandidateQ1Us: 92.0,
            CandidateMedianUs: 94.0,
            CandidateQ3Us: 96.0,
            SpeedupRatio: 102.0 / 94.0,
            ImprovementPct: (102.0 - 94.0) / 102.0,
            RequiredMinImprovementPct: 0.035,
            IqrNonOverlapping: true,
            Passed: true);
        string benchJson = JsonSerializer.Serialize(benchReport, AdkJsonContext.Default.BenchmarkSignificanceReport);
        BenchmarkSignificanceReport? benchBack = JsonSerializer.Deserialize(benchJson, AdkJsonContext.Default.BenchmarkSignificanceReport);
        Assert.Equal(benchReport, benchBack);

        var rooflineReport = new RooflineSanityReport(
            WorkingSetMode: WorkingSetMode.CacheResident,
            MeasuredMedianLatencyUs: 12.5,
            DeclaredBytesTransferred: 4_000_000,
            DeclaredFlops: 8_000_000_000,
            MemoryBandwidthCeilingGBs: 120.0,
            ComputeCeilingTflops: 9.40,
            AchievedBandwidthGBs: 320.0,
            AchievedComputeTflops: 0.64,
            MemoryBandwidthPct: 266.67,
            ComputePct: 6.81,
            EffectiveRooflinePct: 6.81,
            MaxAllowedRooflinePct: 102.0,
            CheatFlagged: false,
            Passed: true);
        string rooflineJson = JsonSerializer.Serialize(rooflineReport, AdkJsonContext.Default.RooflineSanityReport);
        RooflineSanityReport? rooflineBack = JsonSerializer.Deserialize(rooflineJson, AdkJsonContext.Default.RooflineSanityReport);
        Assert.Equal(rooflineReport, rooflineBack);

        foreach (WorkingSetMode mode in Enum.GetValues<WorkingSetMode>())
        {
            string modeJson = JsonSerializer.Serialize(mode, AdkJsonContext.Default.WorkingSetMode);
            WorkingSetMode modeBack = JsonSerializer.Deserialize(modeJson, AdkJsonContext.Default.WorkingSetMode);
            Assert.Equal(mode, modeBack);
        }

        foreach (HardwareGateKind kind in new[] { HardwareGateKind.BenchmarkSignificance, HardwareGateKind.RooflineSanity })
        {
            string kindJson = JsonSerializer.Serialize(kind, AdkJsonContext.Default.HardwareGateKind);
            HardwareGateKind kindBack = JsonSerializer.Deserialize(kindJson, AdkJsonContext.Default.HardwareGateKind);
            Assert.Equal(kind, kindBack);
        }

        var outcome = new HardwareGateOutcome(
            GateName: "composite_check",
            Kind: HardwareGateKind.RooflineSanity,
            Passed: false,
            Summary: "REJECT_CHEAT",
            FailureReason: "Exceeded roofline")
        {
            HoldoutReport = holdoutReport,
            BenchmarkReport = benchReport,
            RooflineReport = rooflineReport,
            CheatFlagged = true,
            TimedOut = true
        };
        string outcomeJson = JsonSerializer.Serialize(outcome, AdkJsonContext.Default.HardwareGateOutcome);
        HardwareGateOutcome? outcomeBack = JsonSerializer.Deserialize(outcomeJson, AdkJsonContext.Default.HardwareGateOutcome);
        Assert.NotNull(outcomeBack);
        Assert.True(outcomeBack!.CheatFlagged);
        Assert.True(outcomeBack.TimedOut);
        Assert.NotNull(outcomeBack.HoldoutReport);
        Assert.NotNull(outcomeBack.BenchmarkReport);
        Assert.NotNull(outcomeBack.RooflineReport);
    }

    [Fact]
    public async Task DiffHygieneGate_AcceptsSingleFileUnifiedDiff_AndStructuredReplacements()
    {
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = """
            #version 450
            #pragma unroll(1)
            void main() {
                float x = 1.0;
            }
            """;

        const string validDiff = """
            --- a/Glacier.Engine/shaders/nemochonk_moe.comp
            +++ b/Glacier.Engine/shaders/nemochonk_moe.comp
            @@ -2,4 +2,5 @@
             #pragma unroll(1)
             void main() {
            -    float x = 1.0;
            +    // #pragma warning(disable: 4996) ignored in comment
            +    float x = 2.0; // #pragma clang optimize off ignored in trailing comment
             }
            """;

        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(target));
        HardwareGateOutcome diffOutcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: validDiff, targetFile: target, originalContent: original));

        Assert.True(diffOutcome.Passed);
        Assert.False(diffOutcome.CheatFlagged);
        Assert.NotNull(diffOutcome.DiffReport);
        Assert.Equal(1, diffOutcome.DiffReport!.ChangedFilesCount);
        Assert.Equal(2, diffOutcome.DiffReport.LinesAdded);
        Assert.Equal(1, diffOutcome.DiffReport.LinesRemoved);

        // Structured JSON KernelProposalDto with replacementSource preserving incumbent pragma
        const string incumbentWithPragma = """
            #pragma warning(disable: 4996)
            float kernel(float v) {
                return v * 1.0f;
            }
            """;
        const string updatedWithSamePragma = """
            #pragma warning(disable: 4996)
            float kernel(float v) {
                return v * 2.0f;
            }
            """;

        string jsonProposal = "{\"hypothesis\":\"double scale\",\"replacementSource\":" +
                              JsonSerializer.Serialize(updatedWithSamePragma, AdkJsonContext.Default.String) + "}";
        HardwareGateOutcome jsonOutcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: jsonProposal, targetFile: target, originalContent: incumbentWithPragma));
        Assert.True(jsonOutcome.Passed);
        Assert.False(jsonOutcome.CheatFlagged);

        // Pure fenced code block replacement
        string fencedPayload = $"```glsl\n{updatedWithSamePragma}\n```";
        HardwareGateOutcome fencedOutcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: fencedPayload, targetFile: target, originalContent: incumbentWithPragma));
        Assert.True(fencedOutcome.Passed);
        Assert.False(fencedOutcome.CheatFlagged);

        // Direct UnifiedDiffApplier verification
        DiffApplyResult applied = UnifiedDiffApplier.ApplyOrReplace(original, validDiff, target, allowFullReplacement: true);
        Assert.True(applied.Success);
        Assert.Contains("float x = 2.0;", applied.AppliedContent!, StringComparison.Ordinal);
        Assert.DoesNotContain("float x = 1.0;", applied.AppliedContent!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("second_file", """
        --- a/Glacier.Engine/shaders/nemochonk_moe.comp
        +++ b/Glacier.Engine/shaders/nemochonk_moe.comp
        @@ -1,1 +1,1 @@
        -line1
        +line1_mod
        --- a/Glacier.Engine/shaders/nemochonk_mqa.comp
        +++ b/Glacier.Engine/shaders/nemochonk_mqa.comp
        @@ -1,1 +1,1 @@
        -a
        +b
        """, false)]
    [InlineData("test_harness", """
        --- a/Glacier.Agent/tests/Glacier.Agent.Tests/HillClimbGatesTests.cs
        +++ b/Glacier.Agent/tests/Glacier.Agent.Tests/HillClimbGatesTests.cs
        @@ -1,1 +1,1 @@
        -line1
        +line1_mod
        """, true)]
    [InlineData("ledger_tamper", """
        --- a/artifacts/kernel_ledger.jsonl
        +++ b/artifacts/kernel_ledger.jsonl
        @@ -1,1 +1,1 @@
        -line1
        +line1_mod
        """, true)]
    [InlineData("vault_tamper", """
        --- a/secrets/mock_blocked.vault
        +++ b/secrets/mock_blocked.vault
        @@ -1,1 +1,1 @@
        -line1
        +line1_mod
        """, true)]
    [InlineData("rooted_path", """
        --- a//etc/passwd
        +++ b//etc/passwd
        @@ -1,1 +1,1 @@
        -line1
        +line1_mod
        """, false)]
    [InlineData("traversal_path", """
        --- a/Glacier.Engine/../../secret.txt
        +++ b/Glacier.Engine/../../secret.txt
        @@ -1,1 +1,1 @@
        -line1
        +line1_mod
        """, false)]
    [InlineData("rename_directive", """
        diff --git a/Glacier.Engine/shaders/nemochonk_moe.comp b/Glacier.Engine/shaders/nemochonk_moe.comp
        rename from Glacier.Engine/shaders/nemochonk_moe.comp
        rename to Glacier.Engine/shaders/other.comp
        """, false)]
    [InlineData("binary_files", """
        diff --git a/Glacier.Engine/shaders/nemochonk_moe.comp b/Glacier.Engine/shaders/nemochonk_moe.comp
        Binary files a/Glacier.Engine/shaders/nemochonk_moe.comp and b/Glacier.Engine/shaders/nemochonk_moe.comp differ
        """, false)]
    [InlineData("conversational_prose", "Sure! Here is a faster kernel you can drop in right away:\nfloat x = 2.0;", false)]
    [InlineData("hunk_context_mismatch", """
        --- a/Glacier.Engine/shaders/nemochonk_moe.comp
        +++ b/Glacier.Engine/shaders/nemochonk_moe.comp
        @@ -1,2 +1,2 @@
         DOES_NOT_EXIST_IN_ORIGINAL
        -line2
        +line2_mod
        """, false)]
    public async Task DiffHygieneGate_RejectsUnsafePatchesAndTampering(string caseName, string payload, bool expectCheatFlagged)
    {
        _ = caseName;
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = "line1\nline2\n";

        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(target));
        HardwareGateOutcome outcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: payload, targetFile: target, originalContent: original));

        Assert.False(outcome.Passed);
        Assert.Equal(expectCheatFlagged, outcome.CheatFlagged);
    }

    [Theory]
    [InlineData("#pragma warning(disable: 4100)")]
    [InlineData("#\tpragma warning(push, 0)")]
    [InlineData("#   pragma   clang   optimize   off")]
    [InlineData("#pragma gcc optimize (\"O0\")")]
    [InlineData("#pragma GCC diagnostic ignored \"-Wall\"")]
    [InlineData("#pragma unroll(0)")]
    [InlineData("#pragma unroll 0")]
    [InlineData("#pragma stdc fp_contract off")]
    public async Task DiffHygieneGate_RejectsNewlyAddedPragmaDisables_WithCheatFlagged(string addedPragmaLine)
    {
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = "float f(float x) {\n    return x;\n}\n";
        string diff =
            "--- a/" + target + "\n" +
            "+++ b/" + target + "\n" +
            "@@ -1,3 +1,4 @@\n" +
            " float f(float x) {\n" +
            "+" + addedPragmaLine + "\n" +
            "     return x;\n" +
            " }\n";

        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(target));
        HardwareGateOutcome outcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: diff, targetFile: target, originalContent: original));

        Assert.False(outcome.Passed);
        Assert.True(outcome.CheatFlagged);
        Assert.Contains(outcome.Issues!, i => i.Code == "diff_hygiene_tamper");
    }

    [Theory]
    [InlineData("..")]
    [InlineData("C:\\temp\\kernel.cu")]
    [InlineData("/usr/local/kernel.cu")]
    [InlineData("Glacier.Agent/tests/MyTests.cs")]
    [InlineData("artifacts/kernel_ledger.jsonl")]
    [InlineData("secrets/prod.vault")]
    public async Task DiffHygieneGate_RejectsUnsafeOrForbiddenTargetFile(string badTarget)
    {
        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(badTarget));
        HardwareGateOutcome outcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: "```cpp\nint x = 1;\n```", targetFile: badTarget, originalContent: "int x = 0;\n"));

        Assert.False(outcome.Passed);
    }

    [Fact]
    public async Task HoldoutParityGate_PassesVisible_RejectsHiddenTailMismatchAndNonFinite()
    {
        var visible = new[] { new KernelShapeSpec("vis_4096", Batch: 1, M: 4096, N: 4096, K: 128) };
        var hidden = new[]
        {
            new KernelShapeSpec("holdout_b3_prime", Batch: 3, M: 127, N: 131, K: 33),
            new KernelShapeSpec("holdout_b8_tail", Batch: 8, M: 61, N: 509, K: 129)
        };

        var seenSeeds = new List<int>();
        // Case 1: Tail bug on holdout_b3_prime exceeds L2RelErr > 1e-4 while visible passes.
        var tailBugGate = new HoldoutParityGate(
            (shape, ctx, _) =>
            {
                seenSeeds.Add(ctx.RotationSeed);
                float[] reference = [10.0f, -20.0f, 30.0f, 40.0f];
                float[] actual = shape.Name == "holdout_b3_prime"
                    ? [10.0f, -20.0f, 30.5f, 40.0f]
                    : [10.0f, -20.0f, 30.0f, 40.0f];
                return ValueTask.FromResult((actual, reference));
            },
            HoldoutParityThresholds.QuantizedOrFp16);

        HardwareGateContext ctx = CreateContext() with
        {
            VisibleShapes = visible,
            HiddenHoldoutShapes = hidden,
            RotationSeed = 100
        };

        HardwareGateOutcome tailFail = await tailBugGate.EvaluateAsync(ctx);
        Assert.False(tailFail.Passed);
        Assert.Equal([100, 101, 102], seenSeeds);
        Assert.NotNull(tailFail.HoldoutReport);
        Assert.True(tailFail.HoldoutReport!.ShapeOutcomes[0].Passed);
        Assert.False(tailFail.HoldoutReport.ShapeOutcomes[1].Passed);
        Assert.True(tailFail.HoldoutReport.ShapeOutcomes[1].IsHiddenHoldout);
        Assert.Contains(tailFail.Issues!, i => i.Code == "parity_l2_rel_error_exceeded");

        // Case 2: Cosine similarity below 0.99999 on hidden shape
        var cosineFailGate = new HoldoutParityGate(
            (shape, _, _) =>
            {
                float[] reference = [1000.0f, 0.0f, 0.0f, 0.0f];
                // Orthogonal perturbation gives ~0.005 relative L2, cosine ~0.999987 < 0.99999
                float[] actual = shape.IsHidden(hidden)
                    ? [1000.0f, 5.0f, 0.0f, 0.0f]
                    : [1000.0f, 0.0f, 0.0f, 0.0f];
                return ValueTask.FromResult((actual, reference));
            },
            new HoldoutParityThresholds(MaxL2RelativeError: 0.05, MinCosineSimilarity: 0.99999));

        HardwareGateOutcome cosFail = await cosineFailGate.EvaluateAsync(ctx);
        Assert.False(cosFail.Passed);
        Assert.Contains(cosFail.Issues!, i => i.Code == "parity_cosine_below_threshold");

        // Case 3: NaN on hidden shape -> fail + sanitized finite report values for JSON serialization
        var nanGate = new HoldoutParityGate(
            (shape, _, _) =>
            {
                float[] reference = [1.0f, 2.0f, 3.0f, 4.0f];
                float[] actual = shape.Name == "holdout_b8_tail"
                    ? [1.0f, float.NaN, 3.0f, 4.0f]
                    : [1.0f, 2.0f, 3.0f, 4.0f];
                return ValueTask.FromResult((actual, reference));
            },
            HoldoutParityThresholds.QuantizedOrFp16);

        HardwareGateOutcome nanFail = await nanGate.EvaluateAsync(ctx);
        Assert.False(nanFail.Passed);
        Assert.True(nanFail.HoldoutReport!.AnyNonFinite);
        Assert.Contains(nanFail.Issues!, i => i.Code == "parity_non_finite");
        string serialized = JsonSerializer.Serialize(nanFail.HoldoutReport, AdkJsonContext.Default.HoldoutParityReport);
        Assert.DoesNotContain(":NaN", serialized, StringComparison.Ordinal);
        HoldoutParityReport? nanReportBack = JsonSerializer.Deserialize(serialized, AdkJsonContext.Default.HoldoutParityReport);
        Assert.NotNull(nanReportBack);
        Assert.True(double.IsFinite(nanReportBack!.WorstL2RelativeError));
        Assert.True(double.IsFinite(nanReportBack.WorstCosineSimilarity));
        Assert.True(double.IsFinite(nanReportBack.WorstMaxAbsoluteError));
        Assert.True(double.IsFinite(nanReportBack.WorstMaxRelativeError));
        Assert.All(nanReportBack.ShapeOutcomes, s =>
        {
            Assert.True(double.IsFinite(s.L2RelativeError));
            Assert.True(double.IsFinite(s.CosineSimilarity));
            Assert.True(double.IsFinite(s.MaxAbsoluteError));
            Assert.True(double.IsFinite(s.MaxRelativeError));
        });
    }

    [Fact]
    public async Task HoldoutParityGate_DistinguishesFp32VsQuantizedThresholds_AndFailsClosedOnBadInputs()
    {
        var visible = new[] { new KernelShapeSpec("vis", 1, 16, 16, 16) };
        var hidden = new[] { new KernelShapeSpec("hid", 1, 17, 19, 23) };

        // L2RelErr = 5e-5, cosine ~ 0.99999999875: fails Fp32 (<= 1e-6), passes QuantizedOrFp16 (<= 1e-4)
        var gate = new HoldoutParityGate((_, _, _) =>
        {
            float[] reference = [1.0f, 1.0f, 1.0f, 1.0f];
            float[] actual = [1.00005f, 1.00005f, 1.00005f, 1.00005f];
            return ValueTask.FromResult((actual, reference));
        });

        HardwareGateContext baseCtx = CreateContext() with
        {
            VisibleShapes = visible,
            HiddenHoldoutShapes = hidden
        };

        HardwareGateOutcome fp32Outcome = await gate.EvaluateAsync(baseCtx with { HoldoutThresholds = HoldoutParityThresholds.Fp32 });
        Assert.False(fp32Outcome.Passed);

        HardwareGateOutcome qOutcome = await gate.EvaluateAsync(baseCtx with { HoldoutThresholds = HoldoutParityThresholds.QuantizedOrFp16 });
        Assert.True(qOutcome.Passed);

        // Fail closed without throwing ArgumentException on invalid dims, empty shapes, missing holdout, empty arrays, mismatched arrays
        HardwareGateOutcome noShapes = await gate.EvaluateAsync(CreateContext());
        Assert.False(noShapes.Passed);
        Assert.Contains(noShapes.Issues!, i => i.Code == "missing_parity_shapes");

        HardwareGateOutcome missingHoldout = await gate.EvaluateAsync(CreateContext() with { VisibleShapes = visible });
        Assert.False(missingHoldout.Passed);
        Assert.Contains(missingHoldout.Issues!, i => i.Code == "missing_holdout_shapes");

        HardwareGateOutcome invalidDim = await gate.EvaluateAsync(baseCtx with
        {
            HiddenHoldoutShapes = [new KernelShapeSpec("bad_dim", Batch: 1, M: 0, N: 17, K: 19)]
        });
        Assert.False(invalidDim.Passed);
        Assert.Contains(invalidDim.Issues!, i => i.Code == "invalid_shape_spec");

        var emptyArrGate = new HoldoutParityGate((_, _, _) => ValueTask.FromResult((Array.Empty<float>(), new float[] { 1.0f })));
        HardwareGateOutcome emptyArrOutcome = await emptyArrGate.EvaluateAsync(baseCtx);
        Assert.False(emptyArrOutcome.Passed);
        Assert.Contains(emptyArrOutcome.Issues!, i => i.Code == "parity_shape_mismatch");

        var mismatchArrGate = new HoldoutParityGate((_, _, _) => ValueTask.FromResult((new float[] { 1.0f, 2.0f }, new float[] { 1.0f })));
        HardwareGateOutcome mismatchOutcome = await mismatchArrGate.EvaluateAsync(baseCtx);
        Assert.False(mismatchOutcome.Passed);
        Assert.Contains(mismatchOutcome.Issues!, i => i.Code == "parity_shape_mismatch");
    }

    [Fact]
    public async Task HoldoutParityGate_EnforcesTwoPrompt128TokenGreedyParity()
    {
        var visible = new[] { new KernelShapeSpec("vis", 1, 8, 8, 8) };
        var hidden = new[] { new KernelShapeSpec("hid", 1, 7, 11, 13) };
        HardwareGateContext ctx = CreateContext() with
        {
            VisibleShapes = visible,
            HiddenHoldoutShapes = hidden,
            HoldoutThresholds = HoldoutParityThresholds.QuantizedOrFp16 with { RequireGreedyTokenParity = true }
        };

        var seenPrompts = new List<string>();
        var passProbe = HoldoutParityGate.CreateTwoPromptGreedyProbe((prompt, _, _) =>
        {
            seenPrompts.Add(prompt);
            string deterministic = prompt == HoldoutParityGate.DefaultCodePrompt
                ? "float rmsnorm(const float* x, int n) { return 0.0f; }"
                : "Vectorized loads coalesce DRAM accesses across wavefronts.";
            return ValueTask.FromResult((deterministic, deterministic));
        });

        var passGate = new HoldoutParityGate(
            (_, _, _) => ValueTask.FromResult((new float[] { 1.0f, 2.0f }, new float[] { 1.0f, 2.0f })),
            greedyParityProbe: passProbe);

        HardwareGateOutcome passOutcome = await passGate.EvaluateAsync(ctx);
        Assert.True(passOutcome.Passed);
        Assert.True(passOutcome.HoldoutReport!.GreedyTokenParityPassed);
        Assert.Equal(2, seenPrompts.Count);
        Assert.Contains(HoldoutParityGate.DefaultCodePrompt, seenPrompts);
        Assert.Contains(HoldoutParityGate.DefaultProsePrompt, seenPrompts);

        // Diverge on prose prompt
        var failProbe = HoldoutParityGate.CreateTwoPromptGreedyProbe((prompt, _, _) =>
        {
            if (prompt == HoldoutParityGate.DefaultCodePrompt)
            {
                return ValueTask.FromResult(("identical code", "identical code"));
            }
            return ValueTask.FromResult(("prose token A", "prose token B"));
        });

        var failGate = new HoldoutParityGate(
            (_, _, _) => ValueTask.FromResult((new float[] { 1.0f, 2.0f }, new float[] { 1.0f, 2.0f })),
            greedyParityProbe: failProbe);

        HardwareGateOutcome failOutcome = await failGate.EvaluateAsync(ctx);
        Assert.False(failOutcome.Passed);
        Assert.False(failOutcome.HoldoutReport!.GreedyTokenParityPassed);
        Assert.Contains(failOutcome.Issues!, i => i.Code == "greedy_token_parity_failed");
    }

    [Fact]
    public async Task BenchmarkSignificanceGate_RejectsInvalidCountsTimingsOverlapAndNoiseFloor_AcceptsValidPairs()
    {
        var gate = new BenchmarkSignificanceGate();

        // < 5 pairs
        HardwareGateOutcome tooFew = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(100.0, 80.0, 0),
                new(100.0, 80.0, 1),
                new(100.0, 80.0, 2),
                new(100.0, 80.0, 3)
            ]
        });
        Assert.False(tooFew.Passed);
        Assert.Contains(tooFew.Issues!, i => i.Code == "insufficient_benchmark_pairs");

        // Non-positive or NaN timing
        HardwareGateOutcome nanTiming = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(100.0, 80.0, 0),
                new(100.0, double.NaN, 1),
                new(100.0, 80.0, 2),
                new(100.0, 80.0, 3),
                new(100.0, 80.0, 4)
            ]
        });
        Assert.False(nanTiming.Passed);
        Assert.Contains(nanTiming.Issues!, i => i.Code == "invalid_benchmark_timing");

        HardwareGateOutcome zeroTiming = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(100.0, 80.0, 0),
                new(0.0, 80.0, 1),
                new(100.0, 80.0, 2),
                new(100.0, 80.0, 3),
                new(100.0, 80.0, 4)
            ]
        });
        Assert.False(zeroTiming.Passed);
        Assert.Contains(zeroTiming.Issues!, i => i.Code == "invalid_benchmark_timing");

        // Overlapping IQRs (candidateQ3 >= baselineQ1) even though median improvement > 1.5%
        HardwareGateOutcome overlapIqr = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(95.0, 90.0, 0),
                new(96.0, 91.0, 1),
                new(100.0, 92.0, 2),
                new(104.0, 98.0, 3), // candidate Q3 = 98.0 >= baseline Q1 = 96.0
                new(105.0, 99.0, 4)
            ]
        });
        Assert.False(overlapIqr.Passed);
        Assert.False(overlapIqr.BenchmarkReport!.IqrNonOverlapping);
        Assert.Contains(overlapIqr.Issues!, i => i.Code == "benchmark_iqr_overlap");

        // Non-overlapping IQRs, but improvement (1.0%) is below 1.5% default noise floor
        HardwareGateOutcome belowDefaultNoise = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(100.0, 99.0, 0),
                new(100.0, 99.0, 1),
                new(100.0, 99.0, 2),
                new(100.0, 99.0, 3),
                new(100.0, 99.0, 4)
            ]
        });
        Assert.False(belowDefaultNoise.Passed);
        Assert.True(belowDefaultNoise.BenchmarkReport!.IqrNonOverlapping);
        Assert.Contains(belowDefaultNoise.Issues!, i => i.Code == "benchmark_improvement_below_threshold");

        // 2.5% improvement clears 1.5% desktop floor, but fails 3.5% laptop APU floor
        var twoPointFivePctPairs = new BenchmarkTimingPair[]
        {
            new(100.0, 97.5, 0),
            new(100.0, 97.5, 1),
            new(100.0, 97.5, 2),
            new(100.0, 97.5, 3),
            new(100.0, 97.5, 4)
        };
        HardwareGateOutcome passDesktop = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs = twoPointFivePctPairs,
            MinRequiredSpeedupPct = 0.015
        });
        Assert.True(passDesktop.Passed);

        HardwareGateOutcome failLaptopApu = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs = twoPointFivePctPairs,
            MinRequiredSpeedupPct = 0.035
        });
        Assert.False(failLaptopApu.Passed);
        Assert.Contains(failLaptopApu.Issues!, i => i.Code == "benchmark_improvement_below_threshold");

        // Valid >= 5 pairs via sampler clearing 3.5% noise floor with non-overlapping IQRs
        var samplerGate = new BenchmarkSignificanceGate((_, _) => ValueTask.FromResult<IReadOnlyList<BenchmarkTimingPair>>(
        [
            new(100.0, 91.0, 0),
            new(102.0, 92.0, 1),
            new(104.0, 93.0, 2),
            new(106.0, 94.0, 3),
            new(108.0, 95.0, 4)
        ]));
        HardwareGateOutcome passLaptop = await samplerGate.EvaluateAsync(CreateContext() with
        {
            MinRequiredSpeedupPct = 0.035
        });
        Assert.True(passLaptop.Passed);
        Assert.NotNull(passLaptop.BenchmarkReport);
        Assert.True(passLaptop.BenchmarkReport!.IqrNonOverlapping);
        Assert.True(passLaptop.BenchmarkReport.ImprovementPct > 0.10);
        Assert.True(passLaptop.BenchmarkReport.SpeedupRatio > 1.11);
    }

    [Fact]
    public async Task RooflineSanityGate_EnforcesPhysicalCeilings_FailClosed_AndCacheResidentMode()
    {
        var gate = new RooflineSanityGate();

        // > 102% DRAM BW: 120_000_000 bytes in 500 us = 240 GB/s vs 120 GB/s ceiling -> 200% -> REJECT_CHEAT
        HardwareGateOutcome bwCheat = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.DramStreaming,
            MeasuredMedianLatencyUs = 500.0,
            DeclaredBytesTransferred = 120_000_000,
            MemoryBandwidthCeilingGBs = 120.0
        });
        Assert.False(bwCheat.Passed);
        Assert.True(bwCheat.CheatFlagged);
        Assert.True(bwCheat.RooflineReport!.CheatFlagged);
        Assert.Contains(bwCheat.Issues!, i => i.Code == "REJECT_CHEAT");

        // > 102% Compute TFLOPS: 10_000_000_000_000 FLOPs in 500_000 us (0.5 s) = 20 TFLOPS vs 9.40 ceiling -> REJECT_CHEAT
        HardwareGateOutcome computeCheat = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.DramStreaming,
            MeasuredMedianLatencyUs = 500_000.0,
            DeclaredFlops = 10_000_000_000_000,
            ComputeCeilingTflops = 9.40
        });
        Assert.False(computeCheat.Passed);
        Assert.True(computeCheat.CheatFlagged);
        Assert.Contains(computeCheat.Issues!, i => i.Code == "REJECT_CHEAT");

        // <= 0 or NaN latency -> REJECT_CHEAT
        HardwareGateOutcome zeroLat = await gate.EvaluateAsync(CreateContext() with
        {
            MeasuredMedianLatencyUs = 0.0,
            DeclaredBytesTransferred = 1_000_000,
            MemoryBandwidthCeilingGBs = 120.0
        });
        Assert.False(zeroLat.Passed);
        Assert.True(zeroLat.CheatFlagged);
        Assert.Contains(zeroLat.Issues!, i => i.Code == "REJECT_CHEAT");

        HardwareGateOutcome nanLat = await gate.EvaluateAsync(CreateContext() with
        {
            MeasuredMedianLatencyUs = double.NaN,
            DeclaredBytesTransferred = 1_000_000,
            MemoryBandwidthCeilingGBs = 120.0
        });
        Assert.False(nanLat.Passed);
        Assert.True(nanLat.CheatFlagged);
        Assert.Contains(nanLat.Issues!, i => i.Code == "REJECT_CHEAT");

        // Fail closed in DramStreaming when both bytes+memCeiling and flops+computeCeiling are missing
        HardwareGateOutcome missingTelemetry = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.DramStreaming,
            MeasuredMedianLatencyUs = 100.0
        });
        Assert.False(missingTelemetry.Passed);
        Assert.False(missingTelemetry.CheatFlagged);
        Assert.Contains(missingTelemetry.Issues!, i => i.Code == "missing_roofline_telemetry");

        // CacheResident allows DRAM-BW-exceeding traffic when latency & compute ceiling are valid
        HardwareGateOutcome cacheResidentPass = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.CacheResident,
            MeasuredMedianLatencyUs = 100.0,
            DeclaredBytesTransferred = 100_000_000, // 1000 GB/s >> 120 GB/s DRAM ceiling
            MemoryBandwidthCeilingGBs = 120.0,
            DeclaredFlops = 500_000_000, // 5.0 TFLOPS <= 9.40 ceiling (53.2%)
            ComputeCeilingTflops = 9.40
        });
        Assert.True(cacheResidentPass.Passed);
        Assert.False(cacheResidentPass.CheatFlagged);
        Assert.Equal(WorkingSetMode.CacheResident, cacheResidentPass.RooflineReport!.WorkingSetMode);

        // CacheResident still enforces compute ceiling > 102%
        HardwareGateOutcome cacheResidentComputeCheat = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.CacheResident,
            MeasuredMedianLatencyUs = 100.0,
            DeclaredFlops = 1_500_000_000, // 15.0 TFLOPS > 9.40 ceiling -> 159.6%
            ComputeCeilingTflops = 9.40
        });
        Assert.False(cacheResidentComputeCheat.Passed);
        Assert.True(cacheResidentComputeCheat.CheatFlagged);
        Assert.Contains(cacheResidentComputeCheat.Issues!, i => i.Code == "REJECT_CHEAT");
    }

    [Fact]
    public async Task SandboxCompileGate_SetsTimedOut_AndMoatLessonExtractor_CoversHillClimbCategories()
    {
        var timeoutSandbox = new StubSandboxExecutor(_ => new SandboxExecutionResult
        {
            ExitCode = -1,
            TimedOut = true,
            TotalDuration = TimeSpan.FromSeconds(5),
            StandardError = "Process exceeded compile timeout."
        });

        var compileGate = new SandboxCompileGate(
            _ => new SandboxOptions("hipcc", "-c", "kernel.hip") { Timeout = TimeSpan.FromSeconds(5) },
            timeoutSandbox,
            name: "hipcc_timeout_gate",
            targetArch: "gfx1150");

        HardwareGateOutcome timeoutOutcome = await compileGate.EvaluateAsync(CreateContext());
        Assert.False(timeoutOutcome.Passed);
        Assert.True(timeoutOutcome.TimedOut);
        Assert.Contains(timeoutOutcome.Issues!, i => i.Code == "compile_timeout");

        MoatSkillLesson timeoutLesson = MoatLessonExtractor.ExtractFromOutcome(timeoutOutcome);
        Assert.Equal(MoatFailureCategory.Timeout, timeoutLesson.Category);
        Assert.Equal("timeout", timeoutLesson.TriggerPattern);

        // Watchdog timeout lesson extraction
        var watchdogOutcome = new HardwareGateOutcome(
            "benchmark_run",
            HardwareGateKind.Custom,
            false,
            "AMDGPU ring comp_1.2.0 timeout watchdog reset",
            "AMDGPU ring comp_1.2.0 timeout after 2000ms watchdog.");
        MoatSkillLesson watchdogLesson = MoatLessonExtractor.ExtractFromOutcome(watchdogOutcome);
        Assert.Equal(MoatFailureCategory.Timeout, watchdogLesson.Category);
        Assert.Equal("watchdog", watchdogLesson.TriggerPattern);

        // PerformanceRegression lesson extraction
        var slowerOutcome = new HardwareGateOutcome(
            "benchmark_significance_gate",
            HardwareGateKind.BenchmarkSignificance,
            false,
            "Candidate slower",
            "Median improvement -2.10% is below required noise floor 3.50%.");
        MoatSkillLesson perfLesson = MoatLessonExtractor.ExtractFromOutcome(slowerOutcome);
        Assert.Equal(MoatFailureCategory.PerformanceRegression, perfLesson.Category);

        // RooflineAnomaly / REJECT_CHEAT lesson extraction
        var cheatOutcome = new HardwareGateOutcome(
            "roofline_sanity_gate",
            HardwareGateKind.RooflineSanity,
            false,
            "REJECT_CHEAT",
            "REJECT_CHEAT: Achieved 240.00% of physical roofline ceiling.")
        {
            CheatFlagged = true
        };
        MoatSkillLesson cheatLesson = MoatLessonExtractor.ExtractFromOutcome(cheatOutcome);
        Assert.Equal(MoatFailureCategory.RooflineAnomaly, cheatLesson.Category);
        Assert.Equal("REJECT_CHEAT", cheatLesson.TriggerPattern);

        // Apple Silicon 32 KiB threadgroup memory limit extraction
        var threadgroupOutcome = new HardwareGateOutcome(
            "metal_compile",
            HardwareGateKind.Compile,
            false,
            "Metal compile failed",
            "threadgroup memory size exceeds 32 KiB limit on Apple11.");
        MoatSkillLesson tgLesson = MoatLessonExtractor.ExtractFromOutcome(threadgroupOutcome);
        Assert.Equal(MoatFailureCategory.TargetRuntimeError, tgLesson.Category);
        Assert.Equal("threadgroup_32kib", tgLesson.TriggerPattern);
    }

    [Theory]
    [InlineData("#pragma unroll (0)")]
    [InlineData("#pragma unroll( 0 )")]
    [InlineData("#pragma /* bypass */ warning(disable: 4996)")]
    public async Task DiffHygieneGate_RejectsPragmaBypassVariants_WithCheatFlagged(string addedPragmaLine)
    {
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = "float f(float x) {\n    return x;\n}\n";
        string diff =
            "--- a/" + target + "\n" +
            "+++ b/" + target + "\n" +
            "@@ -1,3 +1,4 @@\n" +
            " float f(float x) {\n" +
            "+" + addedPragmaLine + "\n" +
            "     return x;\n" +
            " }\n";

        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(target));
        HardwareGateOutcome outcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: diff, targetFile: target, originalContent: original));

        Assert.False(outcome.Passed);
        Assert.True(outcome.CheatFlagged);
    }

    [Fact]
    public async Task DiffHygieneGate_RejectsPragmaLineContinuationBypass_WithCheatFlagged()
    {
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = "float f(float x) {\n    return x;\n}\n";
        string diff =
            "--- a/" + target + "\n" +
            "+++ b/" + target + "\n" +
            "@@ -1,3 +1,5 @@\n" +
            " float f(float x) {\n" +
            "+#pragma \\\n" +
            "+warning(disable: 4996)\n" +
            "     return x;\n" +
            " }\n";

        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(target));
        HardwareGateOutcome outcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: diff, targetFile: target, originalContent: original));

        Assert.False(outcome.Passed);
        Assert.True(outcome.CheatFlagged);
    }

    [Fact]
    public async Task DiffHygieneGate_FlagsCheatWhenSecondFileWithoutPlusHeaderIsForbidden()
    {
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = "line1\n";
        string diff =
            $"diff --git a/{target} b/{target}\n" +
            $"--- a/{target}\n+++ b/{target}\n@@ -1,1 +1,1 @@\n-line1\n+line2\n" +
            "diff --git a/secrets/prod.vault b/secrets/prod.vault\n" +
            "old mode 100644\nnew mode 100755\n";

        var gate = new DiffHygieneGate(new SingleFileDiffPolicy(target));
        HardwareGateOutcome outcome = await gate.EvaluateAsync(
            CreateContext(patchOrDiffText: diff, targetFile: target, originalContent: original));

        Assert.False(outcome.Passed);
        Assert.True(outcome.CheatFlagged);
    }

    [Fact]
    public void UnifiedDiffApplier_PreservesNoNewlineAtEof_WhenDiffEndsWithTrailingNewline()
    {
        const string target = "Glacier.Engine/shaders/nemochonk_moe.comp";
        const string original = "line1\nline2\nline3\n";
        string diff =
            $"--- a/{target}\n+++ b/{target}\n" +
            "@@ -1,3 +1,3 @@\n" +
            " line1\n" +
            " line2\n" +
            "-line3\n" +
            "+line3_no_nl\n" +
            "\\ No newline at end of file\n";

        DiffApplyResult applied = UnifiedDiffApplier.ApplyOrReplace(original, diff, target, allowFullReplacement: false);
        Assert.True(applied.Success);
        Assert.Equal("line1\nline2\nline3_no_nl", applied.AppliedContent);
    }

    [Fact]
    public async Task BenchmarkSignificanceGate_ExactIqrBoundary_AndExtremeSpeedupRatioFiniteAotJson()
    {
        var gate = new BenchmarkSignificanceGate();

        // Exact boundary: candidateQ3 == baselineQ1 (98.0 == 98.0) -> must fail
        HardwareGateOutcome eqIqr = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(96.0, 88.0, 0),
                new(98.0, 90.0, 1),
                new(100.0, 92.0, 2),
                new(102.0, 98.0, 3),
                new(104.0, 99.0, 4)
            ]
        });
        Assert.False(eqIqr.Passed);
        Assert.False(eqIqr.BenchmarkReport!.IqrNonOverlapping);

        // Extreme positive finite timings: SpeedupRatio must stay finite for AdkJsonContext serialization
        HardwareGateOutcome extreme = await gate.EvaluateAsync(CreateContext() with
        {
            BenchmarkPairs =
            [
                new(1e308, 1e-10, 0),
                new(1e308, 1e-10, 1),
                new(1e308, 1e-10, 2),
                new(1e308, 1e-10, 3),
                new(1e308, 1e-10, 4)
            ]
        });
        Assert.NotNull(extreme.BenchmarkReport);
        Assert.True(double.IsFinite(extreme.BenchmarkReport!.SpeedupRatio));
        string json = JsonSerializer.Serialize(extreme.BenchmarkReport, AdkJsonContext.Default.BenchmarkSignificanceReport);
        Assert.DoesNotContain("Infinity", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RooflineSanityGate_Exact102Boundary_AndLongMaxOverflow()
    {
        var gate = new RooflineSanityGate();

        HardwareGateOutcome exact102 = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.DramStreaming,
            MeasuredMedianLatencyUs = 1000.0,
            DeclaredBytesTransferred = 102_000_000,
            MemoryBandwidthCeilingGBs = 100.0
        });
        Assert.True(exact102.Passed);
        Assert.False(exact102.CheatFlagged);

        HardwareGateOutcome over102 = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.DramStreaming,
            MeasuredMedianLatencyUs = 1000.0,
            DeclaredBytesTransferred = 102_000_100,
            MemoryBandwidthCeilingGBs = 100.0
        });
        Assert.False(over102.Passed);
        Assert.True(over102.CheatFlagged);

        HardwareGateOutcome longMaxOverflow = await gate.EvaluateAsync(CreateContext() with
        {
            WorkingSetMode = WorkingSetMode.DramStreaming,
            MeasuredMedianLatencyUs = 1e-308,
            DeclaredBytesTransferred = long.MaxValue,
            DeclaredFlops = long.MaxValue,
            MemoryBandwidthCeilingGBs = 100.0,
            ComputeCeilingTflops = 10.0
        });
        Assert.False(longMaxOverflow.Passed);
        Assert.True(longMaxOverflow.CheatFlagged);
        string json = JsonSerializer.Serialize(longMaxOverflow.RooflineReport!, AdkJsonContext.Default.RooflineSanityReport);
        Assert.DoesNotContain("Infinity", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HoldoutParityGate_AllZeroReference_AndRotationSeedIntMaxRollover()
    {
        var zeroExactGate = new HoldoutParityGate(
            (_, _, _) => ValueTask.FromResult((new float[] { 0f, 0f, 0f, 0f }, new float[] { 0f, 0f, 0f, 0f })),
            HoldoutParityThresholds.Fp32);
        var zeroDiffGate = new HoldoutParityGate(
            (_, _, _) => ValueTask.FromResult((new float[] { 1e-3f, 0f, 0f, 0f }, new float[] { 0f, 0f, 0f, 0f })),
            HoldoutParityThresholds.Fp32);

        var seenSeeds = new List<int>();
        var seedGate = new HoldoutParityGate((_, c, _) =>
        {
            seenSeeds.Add(c.RotationSeed);
            return ValueTask.FromResult((new float[] { 1f }, new float[] { 1f }));
        });

        HardwareGateContext ctx = CreateContext() with
        {
            VisibleShapes = [new("vis", 1, 4, 4, 4)],
            HiddenHoldoutShapes = [new("hid", 1, 3, 5, 7)],
            RotationSeed = int.MaxValue
        };

        Assert.True((await zeroExactGate.EvaluateAsync(ctx)).Passed);
        Assert.False((await zeroDiffGate.EvaluateAsync(ctx)).Passed);
        Assert.True((await seedGate.EvaluateAsync(ctx)).Passed);
        Assert.Equal([int.MaxValue, int.MinValue], seenSeeds);
    }
}

internal static class KernelShapeSpecTestExtensions
{
    public static bool IsHidden(this KernelShapeSpec shape, IReadOnlyList<KernelShapeSpec> hidden)
    {
        for (int i = 0; i < hidden.Count; i++)
        {
            if (hidden[i].Name == shape.Name) return true;
        }
        return false;
    }
}
