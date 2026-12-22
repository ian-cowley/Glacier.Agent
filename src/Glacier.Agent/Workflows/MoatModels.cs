namespace Glacier.Agent.Workflows;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Glacier.Agent.Serialization;

/// <summary>
/// Five specialized agent roles in AMD MOAT's hardware-gated migration architecture.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MoatRole>))]
public enum MoatRole
{
    Intake = 0,
    Planner = 1,
    Porter = 2,
    Reviewer = 3,
    HardwareValidator = 4
}

/// <summary>
/// Root-cause taxonomy for MOAT failure-to-skill lesson extraction.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MoatFailureCategory>))]
public enum MoatFailureCategory
{
    None = 0,
    CompileError = 1,
    WavefrontMismatch = 2,
    NumericalDivergence = 3,
    TargetRuntimeError = 4,
    DiffHygieneViolation = 5,
    DriverDispatchError = 6,
    ReviewerRejection = 7,
    CircuitBreakerTripped = 8,
    Unknown = 9,
    PerformanceRegression = 10,
    Timeout = 11,
    RooflineAnomaly = 12
}

/// <summary>
/// Reusable, AOT-serializable skill lesson distilled from a hardware or review failure and its remediation.
/// </summary>
public sealed record MoatSkillLesson(
    string LessonId,
    string Title,
    MoatFailureCategory Category,
    string GateName,
    string TriggerPattern,
    string RootCause,
    string RemediationRule,
    List<string>? TargetArchitectures = null,
    int SuccessCount = 1,
    int FailureCount = 0,
    DateTimeOffset? CreatedUtc = null,
    DateTimeOffset? LastAppliedUtc = null);

/// <summary>
/// Persisted catalog envelope for <see cref="FileMoatSkillStore"/>.
/// </summary>
public sealed record MoatLessonCatalog(
    int SchemaVersion,
    List<MoatSkillLesson> Lessons);

/// <summary>
/// Execution record for one role invocation inside a MOAT pipeline run.
/// </summary>
public sealed record MoatStageRecord(
    MoatRole Role,
    string AgentName,
    int Attempt,
    bool Succeeded,
    string Output,
    double DurationMs,
    List<HardwareGateOutcome>? GateOutcomes = null);

/// <summary>
/// Configuration for <see cref="HardwareGatedMigrationPipeline"/>.
/// </summary>
public sealed class MoatPipelineOptions
{
    private int _maxRepairTurns = 4;

    /// <summary>
    /// Maximum repair iterations for <c>Porter -&gt; Reviewer -&gt; HardwareValidator</c> before halting or tripping.
    /// </summary>
    public int MaxRepairTurns
    {
        get => _maxRepairTurns;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxRepairTurns = value;
        }
    }

    /// <summary>
    /// When <see langword="true"/>, stops evaluating remaining hardware gates as soon as one gate fails.
    /// Defaults to <see langword="false"/> so <c>Porter</c> receives full multi-target diagnostics per turn.
    /// </summary>
    public bool FailFastOnGateFailure { get; set; } = false;

    /// <summary>
    /// Enables querying prior skill lessons before planning and distilling new lessons after recovery.
    /// </summary>
    public bool EnableCompoundingSkillLoop { get; set; } = true;

    /// <summary>
    /// Maximum number of relevant lessons injected into <c>Intake</c>/<c>Planner</c> context.
    /// </summary>
    public int MaxInjectedSkillLessons { get; set; } = 5;

    /// <summary>
    /// When <see langword="true"/>, if <see cref="MoatRole.Reviewer"/> emits <see cref="ReviewerRejectionMarker"/>,
    /// a fast pre-hardware gate rejects the candidate before running expensive GPU/compiler gates.
    /// </summary>
    public bool EnforceReviewerApprovalGate { get; set; } = true;

    /// <summary>
    /// Marker string emitted by <see cref="MoatRole.Reviewer"/> to reject a candidate patch before hardware execution.
    /// </summary>
    public string ReviewerRejectionMarker { get; set; } = "[REVIEW_REJECTED]";

    /// <summary>
    /// When <see langword="true"/>, <see cref="IAgent.RunAsync"/> returns the AOT-serialized <see cref="MoatMigrationResult"/> JSON;
    /// otherwise it returns <see cref="MoatMigrationResult.FinalOutput"/>.
    /// </summary>
    public bool ReturnStructuredJsonFromRunAsync { get; set; } = false;
}

/// <summary>
/// Structured request describing a hardware-gated CUDA-to-ROCm or kernel migration task.
/// </summary>
public sealed record MoatMigrationRequest(
    string TaskId,
    string SourceSummary,
    string TargetRepository,
    List<string> SourceFiles,
    List<HardwareTargetSpec> Targets,
    NumericalParityThresholds? ParityThresholds = null,
    DiffHygienePolicy? DiffPolicy = null,
    string? WorkingDirectory = null,
    string? SessionId = null);

/// <summary>
/// Complete, AOT-serializable outcome of a <see cref="HardwareGatedMigrationPipeline"/> execution.
/// </summary>
public sealed record MoatMigrationResult(
    string TaskId,
    bool Succeeded,
    bool CircuitBreakerTripped,
    int RepairAttempts,
    string FinalOutput,
    List<MoatStageRecord> StageHistory,
    List<HardwareGateOutcome> FinalGateOutcomes,
    List<MoatSkillLesson> ExtractedLessons,
    List<MoatSkillLesson> AppliedLessons,
    VerificationCircuitBreakerState? VerificationState = null,
    double TotalDurationMs = 0.0)
{
    public string ToJson() => JsonSerializer.Serialize(this, AdkJsonContext.Default.MoatMigrationResult);
}
