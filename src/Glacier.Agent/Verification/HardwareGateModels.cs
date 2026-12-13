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
    Custom = 6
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
    DiffHygieneReport? DiffReport = null);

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
    IReadOnlyDictionary<string, string>? Metadata = null);
