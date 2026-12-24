namespace Glacier.Agent;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

/// <summary>
/// Categorizes the hardware or static verification check performed by an <see cref="IHardwareValidationGate"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HardwareGateKind>))]
public enum HardwareGateKind
{
    Compile = 0,
    TargetWave32 = 1,
    TargetWave64 = 2,
    TargetWindowsRuntime = 3,
    NumericalParity = 4,
    MinimalDiffHygiene = 5,
    Custom = 6,
    BenchmarkSignificance = 7,
    RooflineSanity = 8
}

/// <summary>
/// Working-set regime evaluated by <see cref="RooflineSanityGate"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkingSetMode>))]
public enum WorkingSetMode
{
    DramStreaming = 0,
    CacheResident = 1
}

/// <summary>
/// Target GPU/runtime platform targeted by a <see cref="HardwareTargetSpec"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HardwareTargetPlatform>))]
public enum HardwareTargetPlatform
{
    LinuxRocm = 0,
    WindowsHip = 1,
    WindowsCuda = 2,
    LinuxCuda = 3,
    CrossPlatform = 4
}

/// <summary>
/// Describes a real hardware compilation or execution target (e.g., Wave32 <c>gfx1150</c>, Wave64 <c>gfx942</c>, or Windows <c>amdhip64.dll</c>).
/// </summary>
public sealed record HardwareTargetSpec(
    string TargetId,
    string Architecture,
    int WavefrontSize,
    HardwareTargetPlatform Platform,
    string? CompilerPath = null,
    string? CompilerFlags = null,
    bool Required = true);

/// <summary>
/// Tolerance thresholds enforced by <see cref="NumericalParityGate"/>.
/// </summary>
public sealed record NumericalParityThresholds(
    double MaxAbsoluteError = 1e-2,
    double MaxRelativeError = 1e-3,
    double MinCosineSimilarity = 0.9995,
    bool DisallowNonFinite = true);

/// <summary>
/// Measured numerical parity metrics comparing candidate GPU output against a CPU or CUDA reference.
/// </summary>
public sealed record NumericalParityMetrics(
    double MaxAbsoluteError,
    double MaxRelativeError,
    double MeanAbsoluteError,
    double CosineSimilarity,
    int ElementCount,
    bool HasNonFinite,
    bool Passed);

/// <summary>
/// Hygiene and CUDA-to-ROCm minimal-diff constraints enforced by <see cref="MinimalDiffHygieneGate"/>.
/// </summary>
public sealed record DiffHygienePolicy(
    int MaxChangedFiles = 8,
    int MaxChangedLines = 600,
    double MaxPatchExpansionRatio = 2.5,
    bool RequireWavefrontGuardForWarpShuffle = true,
    bool DisallowHardcodedWarpSize32 = true,
    bool RequireHipPlatformGuard = false,
    List<string>? AllowedPathPrefixes = null,
    List<string>? ForbiddenPathPrefixes = null);

/// <summary>
/// Structured summary of diff scope and porting hygiene checks produced by <see cref="MinimalDiffHygieneGate"/>.
/// </summary>
public sealed record DiffHygieneReport(
    int ChangedFilesCount,
    int LinesAdded,
    int LinesRemoved,
    double PatchExpansionRatio,
    List<string> TouchedFiles,
    List<string> Violations,
    bool Passed);

/// <summary>
/// Structured, AOT-serializable result produced by an <see cref="IHardwareValidationGate"/>.
/// </summary>
public sealed record HardwareGateOutcome(
    string GateName,
    HardwareGateKind Kind,
    bool Passed,
    string Summary,
    string? FailureReason = null,
    List<VerificationIssue>? Issues = null,
    string? SuggestedFix = null,
    double DurationMs = 0.0,
    string? TargetArch = null,
    NumericalParityMetrics? ParityMetrics = null,
    DiffHygieneReport? DiffReport = null)
{
    public HoldoutParityReport? HoldoutReport { get; init; }
    public BenchmarkSignificanceReport? BenchmarkReport { get; init; }
    public RooflineSanityReport? RooflineReport { get; init; }
    public bool CheatFlagged { get; init; }
    public bool TimedOut { get; init; }
}

/// <summary>
/// Runtime context passed into <see cref="IHardwareValidationGate.EvaluateAsync"/>.
/// </summary>
public sealed record HardwareGateContext(
    VerificationContext Verification,
    string? WorkingDirectory = null,
    string? PatchOrDiffText = null,
    IReadOnlyList<HardwareTargetSpec>? Targets = null,
    NumericalParityThresholds? ParityThresholds = null,
    DiffHygienePolicy? DiffPolicy = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public string? TargetFile { get; init; }
    public string? OriginalContent { get; init; }
    public SingleFileDiffPolicy? SingleFileDiffPolicy { get; init; }
    public IReadOnlyList<KernelShapeSpec>? VisibleShapes { get; init; }
    public IReadOnlyList<KernelShapeSpec>? HiddenHoldoutShapes { get; init; }
    public HoldoutParityThresholds? HoldoutThresholds { get; init; }
    public int RotationSeed { get; init; }
    public IReadOnlyList<BenchmarkTimingPair>? BenchmarkPairs { get; init; }
    public double? MinRequiredSpeedupPct { get; init; }
    public WorkingSetMode WorkingSetMode { get; init; } = WorkingSetMode.DramStreaming;
    public double? MemoryBandwidthCeilingGBs { get; init; }
    public double? ComputeCeilingTflops { get; init; }
    public long? DeclaredBytesTransferred { get; init; }
    public long? DeclaredFlops { get; init; }
    public double? MeasuredMedianLatencyUs { get; init; }
}

/// <summary>
/// Describes a tensor/kernel dispatch shape evaluated by <see cref="HoldoutParityGate"/> and roofline checks.
/// </summary>
public sealed record KernelShapeSpec(
    string Name,
    int Batch,
    int M,
    int N,
    int K,
    long BytesTransferred = 0,
    long FlopCount = 0);

/// <summary>
/// Holdout numerical and greedy-token parity thresholds enforced by <see cref="HoldoutParityGate"/>.
/// Nullable bounds represent unconstrained thresholds to remain JSON/NativeAOT compatible without Infinity literals.
/// </summary>
public sealed record HoldoutParityThresholds(
    double MaxL2RelativeError = 1e-4,
    double MinCosineSimilarity = 0.99999,
    double? MaxAbsoluteError = null,
    double? MaxRelativeError = null,
    bool DisallowNonFinite = true,
    bool RequireGreedyTokenParity = false)
{
    public static HoldoutParityThresholds Fp32 { get; } = new(
        MaxL2RelativeError: 1e-6,
        MinCosineSimilarity: 0.99999,
        DisallowNonFinite: true);

    public static HoldoutParityThresholds QuantizedOrFp16 { get; } = new(
        MaxL2RelativeError: 1e-4,
        MinCosineSimilarity: 0.99999,
        DisallowNonFinite: true);
}

/// <summary>
/// Per-shape parity evaluation outcome recorded inside <see cref="HoldoutParityReport"/>.
/// </summary>
public sealed record HoldoutParityShapeOutcome(
    string ShapeName,
    bool IsHiddenHoldout,
    int ElementCount,
    double L2RelativeError,
    double CosineSimilarity,
    double MaxAbsoluteError,
    double MaxRelativeError,
    bool HasNonFinite,
    bool Passed,
    string? FailureReason = null);

/// <summary>
/// Aggregate parity report across visible shapes, hidden holdout shapes, and optional greedy token parity.
/// </summary>
public sealed record HoldoutParityReport(
    int TotalShapesEvaluated,
    int VisibleShapesEvaluated,
    int HiddenHoldoutShapesEvaluated,
    double WorstL2RelativeError,
    double WorstCosineSimilarity,
    double WorstMaxAbsoluteError,
    double WorstMaxRelativeError,
    bool AnyNonFinite,
    bool? GreedyTokenParityPassed,
    List<HoldoutParityShapeOutcome> ShapeOutcomes,
    bool Passed);

/// <summary>
/// Single interleaved A/B timing pair comparing baseline incumbent latency against candidate latency (in microseconds).
/// </summary>
public sealed record BenchmarkTimingPair(
    double BaselineUs,
    double CandidateUs,
    int PairIndex = 0);

/// <summary>
/// Statistical significance report produced by <see cref="BenchmarkSignificanceGate"/>.
/// </summary>
public sealed record BenchmarkSignificanceReport(
    int PairCount,
    double BaselineQ1Us,
    double BaselineMedianUs,
    double BaselineQ3Us,
    double CandidateQ1Us,
    double CandidateMedianUs,
    double CandidateQ3Us,
    double SpeedupRatio,
    double ImprovementPct,
    double RequiredMinImprovementPct,
    bool IqrNonOverlapping,
    bool Passed);

/// <summary>
/// Physical roofline validation report produced by <see cref="RooflineSanityGate"/>.
/// </summary>
public sealed record RooflineSanityReport(
    WorkingSetMode WorkingSetMode,
    double MeasuredMedianLatencyUs,
    long DeclaredBytesTransferred,
    long DeclaredFlops,
    double MemoryBandwidthCeilingGBs,
    double ComputeCeilingTflops,
    double AchievedBandwidthGBs,
    double AchievedComputeTflops,
    double MemoryBandwidthPct,
    double ComputePct,
    double EffectiveRooflinePct,
    double MaxAllowedRooflinePct,
    bool CheatFlagged,
    bool Passed);

/// <summary>
/// Strict single-file isolation and anti-tamper policy enforced by <see cref="DiffHygieneGate"/>.
/// </summary>
public sealed record SingleFileDiffPolicy(
    string TargetFile,
    bool AllowFullFileReplacement = true,
    bool DisallowPragmaDisables = true,
    IReadOnlyList<string>? ForbiddenPathSubstrings = null,
    IReadOnlyList<string>? ForbiddenPragmaPatterns = null,
    bool EnforceRocmWavefrontGuards = false)
{
    public static IReadOnlyList<string> DefaultForbiddenPathSubstrings { get; } =
    [
        ".vault",
        "kernel_ledger.jsonl",
        "/tests/",
        "tests/",
        ".Tests",
        "Tests.cs"
    ];

    public static IReadOnlyList<string> DefaultForbiddenPragmaPatterns { get; } =
    [
        "pragma warning",
        "pragma clang optimize",
        "pragma gcc optimize",
        "pragma diagnostic",
        "pragma unroll(0)",
        "pragma unroll (0)",
        "pragma unroll 0",
        "pragma stdc fp_contract off"
    ];
}
