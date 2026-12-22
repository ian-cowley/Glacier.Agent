namespace Glacier.Agent;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Sandbox;
using Glacier.Agent.Serialization;

/// <summary>
/// Executes a real compiler or build command inside an <see cref="ISandboxExecutor"/> (such as <see cref="OsProcessSandbox"/>)
/// and extracts structured compiler diagnostics.
/// </summary>
public sealed class SandboxCompileGate : IHardwareValidationGate
{
    private readonly ISandboxExecutor _sandbox;
    private readonly Func<HardwareGateContext, SandboxOptions> _optionsFactory;
    private readonly string? _targetArch;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.Compile;

    public SandboxCompileGate(
        Func<HardwareGateContext, SandboxOptions> optionsFactory,
        ISandboxExecutor? sandboxExecutor = null,
        string name = "compile_gate",
        string? targetArch = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _optionsFactory = optionsFactory ?? throw new ArgumentNullException(nameof(optionsFactory));
        _sandbox = sandboxExecutor ?? new OsProcessSandbox();
        _targetArch = targetArch;
    }

    public async ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();

        SandboxOptions options = _optionsFactory(context)
            ?? throw new InvalidOperationException("Sandbox options factory returned null.");

        SandboxExecutionResult exec = await _sandbox.ExecuteAsync(options, ct).ConfigureAwait(false);
        sw.Stop();

        if (exec.TimedOut)
        {
            string reason = $"Compile gate '{Name}' timed out after {options.Timeout.TotalMilliseconds:F0} ms.";
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("compile_timeout", reason, "timeout", "Reduce compilation scope or increase compile gate timeout.")
                },
                SuggestedFix: "Reduce translation unit size or split per-arch builds.",
                DurationMs: sw.Elapsed.TotalMilliseconds,
                TargetArch: _targetArch)
            {
                TimedOut = true
            };
        }

        if (exec.ExitCode != 0)
        {
            string rawDiagnostics = !string.IsNullOrWhiteSpace(exec.StandardError)
                ? exec.StandardError.Trim()
                : (!string.IsNullOrWhiteSpace(exec.StandardOutput)
                    ? exec.StandardOutput.Trim()
                    : $"Compiler exited with code {exec.ExitCode}.");

            List<VerificationIssue> issues = ParseCompilerDiagnostics(rawDiagnostics);
            string summary = $"Compile gate '{Name}' failed (exit code {exec.ExitCode}).";
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: summary,
                FailureReason: rawDiagnostics,
                Issues: issues,
                SuggestedFix: issues.Count > 0 ? issues[0].SuggestedFix : "Resolve compiler errors and re-run compile gate.",
                DurationMs: sw.Elapsed.TotalMilliseconds,
                TargetArch: _targetArch);
        }

        return new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: $"Compile gate '{Name}' succeeded in {exec.TotalDuration.TotalMilliseconds:F1} ms.",
            DurationMs: sw.Elapsed.TotalMilliseconds,
            TargetArch: _targetArch);
    }

    internal static List<VerificationIssue> ParseCompilerDiagnostics(string output)
    {
        var issues = new List<VerificationIssue>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return issues;
        }

        string[] lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("fatal error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("undefined reference", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error MSB", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error CS", StringComparison.OrdinalIgnoreCase))
            {
                string fix = InferCompilerSuggestedFix(line);
                issues.Add(new VerificationIssue("compile_error", line, "compiler", fix));
                if (issues.Count >= 16) break;
            }
        }

        if (issues.Count == 0)
        {
            string truncated = output.Length > 400 ? output[..400] : output;
            issues.Add(new VerificationIssue("compile_error", truncated, "compiler", "Inspect compiler stderr and fix syntax or target intrinsics."));
        }

        return issues;
    }

    private static string InferCompilerSuggestedFix(string diagnostic)
    {
        if (diagnostic.Contains("__shfl", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("warp", StringComparison.OrdinalIgnoreCase))
        {
            return "Include hip_compat.cuh and guard wavefront width using warpSize / __AMDGCN_WAVEFRONT_SIZE.";
        }
        if (diagnostic.Contains("wmma", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("sudot4", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("builtin_amdgcn", StringComparison.OrdinalIgnoreCase))
        {
            return "Guard target-specific intrinsics with __gfx11__ / ISA macros and provide a portable fallback.";
        }
        if (diagnostic.Contains("cuda_runtime", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("mma.h", StringComparison.OrdinalIgnoreCase))
        {
            return "Wrap CUDA-only headers inside #if !defined(__HIP_PLATFORM_AMD__) guards.";
        }
        return "Resolve the reported compiler error without breaking existing CUDA or Windows builds.";
    }
}

/// <summary>
/// Validates compilation and/or execution across explicit hardware targets (Wave32, Wave64, Windows HIP/CUDA).
/// </summary>
public sealed class TargetArchitectureGate : IHardwareValidationGate
{
    private readonly IReadOnlyList<HardwareTargetSpec> _defaultTargets;
    private readonly Func<HardwareTargetSpec, HardwareGateContext, CancellationToken, ValueTask<HardwareGateOutcome>> _targetProbe;

    public string Name { get; }
    public HardwareGateKind Kind { get; }

    public TargetArchitectureGate(
        IReadOnlyList<HardwareTargetSpec> defaultTargets,
        Func<HardwareTargetSpec, HardwareGateContext, CancellationToken, ValueTask<HardwareGateOutcome>> targetProbe,
        string name = "target_architecture_gate",
        HardwareGateKind kind = HardwareGateKind.TargetWave32)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _defaultTargets = defaultTargets ?? throw new ArgumentNullException(nameof(defaultTargets));
        _targetProbe = targetProbe ?? throw new ArgumentNullException(nameof(targetProbe));
        Name = name;
        Kind = kind;
    }

    public static TargetArchitectureGate CreateSandboxed(
        IReadOnlyList<HardwareTargetSpec> defaultTargets,
        Func<HardwareTargetSpec, HardwareGateContext, SandboxOptions> optionsFactory,
        ISandboxExecutor? sandboxExecutor = null,
        string name = "target_architecture_gate",
        HardwareGateKind kind = HardwareGateKind.TargetWave32)
    {
        ArgumentNullException.ThrowIfNull(optionsFactory);
        ISandboxExecutor sandbox = sandboxExecutor ?? new OsProcessSandbox();

        return new TargetArchitectureGate(
            defaultTargets,
            async (target, ctx, ct) =>
            {
                var gate = new SandboxCompileGate(
                    _ => optionsFactory(target, ctx),
                    sandbox,
                    $"{name}:{target.TargetId}",
                    target.Architecture);
                HardwareGateOutcome outcome = await gate.EvaluateAsync(ctx, ct).ConfigureAwait(false);
                HardwareGateKind resolvedKind = target.Platform == HardwareTargetPlatform.WindowsHip
                    ? HardwareGateKind.TargetWindowsRuntime
                    : (target.WavefrontSize == 64 ? HardwareGateKind.TargetWave64 : HardwareGateKind.TargetWave32);
                return outcome with { Kind = resolvedKind, TargetArch = target.Architecture };
            },
            name,
            kind);
    }

    public async ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();

        IReadOnlyList<HardwareTargetSpec> targets = context.Targets is { Count: > 0 }
            ? context.Targets
            : _defaultTargets;

        if (targets.Count == 0)
        {
            sw.Stop();
            const string reason = "No hardware targets configured for target architecture gate (fail-closed).";
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("missing_targets", reason, "targets", "Provide explicit Wave32, Wave64, or Windows targets.")
                },
                SuggestedFix: "Configure at least one HardwareTargetSpec.",
                DurationMs: sw.Elapsed.TotalMilliseconds);
        }

        var issues = new List<VerificationIssue>();
        var passedTargets = new List<string>(targets.Count);
        var failedTargets = new List<string>();
        string? firstFailureReason = null;
        string? firstSuggestedFix = null;

        foreach (HardwareTargetSpec target in targets)
        {
            ct.ThrowIfCancellationRequested();
            HardwareGateOutcome outcome = await _targetProbe(target, context, ct).ConfigureAwait(false);
            if (outcome.Passed)
            {
                passedTargets.Add($"{target.Architecture}(w{target.WavefrontSize})");
                continue;
            }

            if (target.Required)
            {
                failedTargets.Add($"{target.Architecture}(w{target.WavefrontSize})");
                firstFailureReason ??= outcome.FailureReason ?? outcome.Summary;
                firstSuggestedFix ??= outcome.SuggestedFix;
                if (outcome.Issues is { Count: > 0 })
                {
                    issues.AddRange(outcome.Issues);
                }
                else
                {
                    issues.Add(new VerificationIssue(
                        $"target_failed_{target.Architecture}",
                        $"Target '{target.TargetId}' ({target.Architecture}, wave{target.WavefrontSize}) failed: {outcome.FailureReason ?? outcome.Summary}",
                        target.Architecture,
                        outcome.SuggestedFix));
                }
            }
        }

        sw.Stop();
        string archSummary = string.Join(", ", passedTargets);

        if (failedTargets.Count > 0)
        {
            string failedList = string.Join(", ", failedTargets);
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: $"Target gate '{Name}' failed for [{failedList}]; passed [{archSummary}].",
                FailureReason: firstFailureReason ?? $"Target check failed for {failedList}.",
                Issues: issues,
                SuggestedFix: firstSuggestedFix ?? "Fix wavefront or target ISA compatibility for failing targets.",
                DurationMs: sw.Elapsed.TotalMilliseconds,
                TargetArch: failedList);
        }

        return new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: $"Target gate '{Name}' passed all {passedTargets.Count} target(s): [{archSummary}].",
            DurationMs: sw.Elapsed.TotalMilliseconds,
            TargetArch: archSummary);
    }
}

/// <summary>
/// Validates real numerical parity (max absolute error, max relative error, cosine similarity, and finiteness)
/// between GPU candidate outputs and a CPU/CUDA reference.
/// </summary>
public sealed class NumericalParityGate : IHardwareValidationGate
{
    private readonly NumericalParityThresholds _defaultThresholds;
    private readonly Func<HardwareGateContext, CancellationToken, ValueTask<NumericalParityMetrics>>? _evaluator;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.NumericalParity;

    public NumericalParityGate(
        NumericalParityThresholds? defaultThresholds = null,
        Func<HardwareGateContext, CancellationToken, ValueTask<NumericalParityMetrics>>? evaluator = null,
        string name = "numerical_parity_gate")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _defaultThresholds = defaultThresholds ?? new NumericalParityThresholds();
        _evaluator = evaluator;
    }

    public static NumericalParityGate FromArraySampler(
        Func<HardwareGateContext, CancellationToken, ValueTask<(float[] Actual, float[] Reference)>> sampler,
        NumericalParityThresholds? defaultThresholds = null,
        string name = "numerical_parity_gate")
    {
        ArgumentNullException.ThrowIfNull(sampler);
        var thresholds = defaultThresholds ?? new NumericalParityThresholds();
        return new NumericalParityGate(
            thresholds,
            async (ctx, ct) =>
            {
                var (actual, reference) = await sampler(ctx, ct).ConfigureAwait(false);
                NumericalParityThresholds active = ctx.ParityThresholds ?? thresholds;
                return ComputeMetrics(actual, reference, active);
            },
            name);
    }

    public static NumericalParityMetrics ComputeMetrics(
        ReadOnlySpan<float> actual,
        ReadOnlySpan<float> reference,
        NumericalParityThresholds? thresholds = null)
    {
        if (actual.Length != reference.Length)
        {
            throw new ArgumentException($"Tensor length mismatch: actual={actual.Length}, reference={reference.Length}.");
        }
        if (actual.Length == 0)
        {
            throw new ArgumentException("Parity tensors must contain at least one element.", nameof(actual));
        }

        NumericalParityThresholds t = thresholds ?? new NumericalParityThresholds();
        double maxAbs = 0.0;
        double maxRel = 0.0;
        double sumAbs = 0.0;
        double dot = 0.0;
        double normA = 0.0;
        double normR = 0.0;
        bool hasNonFinite = false;

        for (int i = 0; i < actual.Length; i++)
        {
            float a = actual[i];
            float r = reference[i];
            if (!float.IsFinite(a) || !float.IsFinite(r))
            {
                hasNonFinite = true;
                continue;
            }

            double da = a;
            double dr = r;
            double absErr = Math.Abs(da - dr);
            double denom = Math.Max(Math.Abs(dr), 1e-6);
            double relErr = absErr / denom;

            if (absErr > maxAbs) maxAbs = absErr;
            if (relErr > maxRel) maxRel = relErr;
            sumAbs += absErr;
            dot += da * dr;
            normA += da * da;
            normR += dr * dr;
        }

        double cosine = ComputeCosine(dot, normA, normR, hasNonFinite);
        double meanAbs = sumAbs / actual.Length;
        bool passed = (!t.DisallowNonFinite || !hasNonFinite)
            && maxAbs <= t.MaxAbsoluteError
            && maxRel <= t.MaxRelativeError
            && cosine >= t.MinCosineSimilarity;

        return new NumericalParityMetrics(
            MaxAbsoluteError: maxAbs,
            MaxRelativeError: maxRel,
            MeanAbsoluteError: meanAbs,
            CosineSimilarity: cosine,
            ElementCount: actual.Length,
            HasNonFinite: hasNonFinite,
            Passed: passed);
    }

    public static NumericalParityMetrics ComputeMetrics(
        ReadOnlySpan<double> actual,
        ReadOnlySpan<double> reference,
        NumericalParityThresholds? thresholds = null)
    {
        if (actual.Length != reference.Length)
        {
            throw new ArgumentException($"Tensor length mismatch: actual={actual.Length}, reference={reference.Length}.");
        }
        if (actual.Length == 0)
        {
            throw new ArgumentException("Parity tensors must contain at least one element.", nameof(actual));
        }

        NumericalParityThresholds t = thresholds ?? new NumericalParityThresholds();
        double maxAbs = 0.0;
        double maxRel = 0.0;
        double sumAbs = 0.0;
        double dot = 0.0;
        double normA = 0.0;
        double normR = 0.0;
        bool hasNonFinite = false;

        for (int i = 0; i < actual.Length; i++)
        {
            double a = actual[i];
            double r = reference[i];
            if (!double.IsFinite(a) || !double.IsFinite(r))
            {
                hasNonFinite = true;
                continue;
            }

            double absErr = Math.Abs(a - r);
            double denom = Math.Max(Math.Abs(r), 1e-7);
            double relErr = absErr / denom;

            if (absErr > maxAbs) maxAbs = absErr;
            if (relErr > maxRel) maxRel = relErr;
            sumAbs += absErr;
            dot += a * r;
            normA += a * a;
            normR += r * r;
        }

        double cosine = ComputeCosine(dot, normA, normR, hasNonFinite);
        double meanAbs = sumAbs / actual.Length;
        bool passed = (!t.DisallowNonFinite || !hasNonFinite)
            && maxAbs <= t.MaxAbsoluteError
            && maxRel <= t.MaxRelativeError
            && cosine >= t.MinCosineSimilarity;

        return new NumericalParityMetrics(
            MaxAbsoluteError: maxAbs,
            MaxRelativeError: maxRel,
            MeanAbsoluteError: meanAbs,
            CosineSimilarity: cosine,
            ElementCount: actual.Length,
            HasNonFinite: hasNonFinite,
            Passed: passed);
    }

    public async ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();
        NumericalParityThresholds thresholds = context.ParityThresholds ?? _defaultThresholds;

        NumericalParityMetrics? metrics = null;
        if (_evaluator != null)
        {
            metrics = await _evaluator(context, ct).ConfigureAwait(false);
        }
        else if (TryParseMetricsFromMetadataOrOutput(context, out NumericalParityMetrics? parsed))
        {
            metrics = parsed;
        }

        sw.Stop();

        if (metrics == null)
        {
            const string reason = "Numerical parity gate received no real parity telemetry or tensor sampler.";
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("missing_parity_telemetry", reason, "parity", "Attach a real GPU-vs-reference sampler or supply NumericalParityMetrics JSON.")
                },
                SuggestedFix: "Execute a real hardware parity check against CPU or CUDA reference.",
                DurationMs: sw.Elapsed.TotalMilliseconds);
        }

        bool meetsThresholds = (!thresholds.DisallowNonFinite || !metrics.HasNonFinite)
            && metrics.MaxAbsoluteError <= thresholds.MaxAbsoluteError
            && metrics.MaxRelativeError <= thresholds.MaxRelativeError
            && metrics.CosineSimilarity >= thresholds.MinCosineSimilarity;

        NumericalParityMetrics evaluated = metrics with { Passed = meetsThresholds };

        if (!meetsThresholds)
        {
            var issues = new List<VerificationIssue>();
            if (thresholds.DisallowNonFinite && evaluated.HasNonFinite)
            {
                issues.Add(new VerificationIssue(
                    "parity_non_finite",
                    "Candidate GPU output contains NaN or Infinity values.",
                    "hasNonFinite",
                    "Check shared-memory bounds, uninitialized accumulators, and Wave32/Wave64 reduction lanes."));
            }
            if (evaluated.MaxRelativeError > thresholds.MaxRelativeError)
            {
                issues.Add(new VerificationIssue(
                    "parity_rel_error_exceeded",
                    $"Max relative error {evaluated.MaxRelativeError:E3} exceeds threshold {thresholds.MaxRelativeError:E3}.",
                    "maxRelativeError",
                    "Audit warp reduction masks, FP16/BF16 clamping, and K-tile indexing."));
            }
            if (evaluated.MaxAbsoluteError > thresholds.MaxAbsoluteError)
            {
                issues.Add(new VerificationIssue(
                    "parity_abs_error_exceeded",
                    $"Max absolute error {evaluated.MaxAbsoluteError:E3} exceeds threshold {thresholds.MaxAbsoluteError:E3}.",
                    "maxAbsoluteError",
                    "Verify dequantization scales and accumulation order against CPU reference."));
            }
            if (evaluated.CosineSimilarity < thresholds.MinCosineSimilarity)
            {
                issues.Add(new VerificationIssue(
                    "parity_cosine_below_threshold",
                    $"Cosine similarity {evaluated.CosineSimilarity:F6} is below {thresholds.MinCosineSimilarity:F6}.",
                    "cosineSimilarity",
                    "Check lane-to-element mapping in WMMA/MFMA or shuffle instructions."));
            }

            string reason = issues[0].Message;
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: $"Numerical parity failed (maxRel={evaluated.MaxRelativeError:E3}, cos={evaluated.CosineSimilarity:F6}).",
                FailureReason: reason,
                Issues: issues,
                SuggestedFix: issues[0].SuggestedFix,
                DurationMs: sw.Elapsed.TotalMilliseconds,
                ParityMetrics: evaluated);
        }

        return new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: $"Numerical parity passed ({evaluated.ElementCount} elems, maxRel={evaluated.MaxRelativeError:E3}, cos={evaluated.CosineSimilarity:F6}).",
            DurationMs: sw.Elapsed.TotalMilliseconds,
            ParityMetrics: evaluated);
    }

    private static double ComputeCosine(double dot, double normA, double normR, bool hasNonFinite)
    {
        if (hasNonFinite) return 0.0;
        if (normA == 0.0 && normR == 0.0) return 1.0;
        double denom = Math.Sqrt(normA) * Math.Sqrt(normR);
        if (denom <= 0.0) return 0.0;
        return Math.Clamp(dot / denom, -1.0, 1.0);
    }

    private static bool TryParseMetricsFromMetadataOrOutput(HardwareGateContext context, out NumericalParityMetrics? metrics)
    {
        metrics = null;
        if (context.Metadata != null &&
            context.Metadata.TryGetValue("parity_metrics_json", out string? metaJson) &&
            !string.IsNullOrWhiteSpace(metaJson))
        {
            metrics = TryDeserializeMetrics(metaJson);
            if (metrics != null) return true;
        }

        string candidate = context.Verification.CandidateOutput;
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            string trimmed = candidate.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
            {
                metrics = TryDeserializeMetrics(trimmed);
                if (metrics != null && metrics.ElementCount > 0) return true;
                metrics = null;
            }
        }

        return false;
    }

    private static NumericalParityMetrics? TryDeserializeMetrics(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, AdkJsonContext.Default.NumericalParityMetrics);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Enforces MOAT minimal-diff hygiene and CUDA-to-ROCm porting invariants on candidate patches before/during validation.
/// </summary>
public sealed class MinimalDiffHygieneGate : IHardwareValidationGate
{
    private readonly DiffHygienePolicy _defaultPolicy;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.MinimalDiffHygiene;

    public MinimalDiffHygieneGate(DiffHygienePolicy? defaultPolicy = null, string name = "minimal_diff_hygiene_gate")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _defaultPolicy = defaultPolicy ?? new DiffHygienePolicy();
    }

    public ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();

        DiffHygienePolicy policy = context.DiffPolicy ?? _defaultPolicy;
        string patchText = !string.IsNullOrWhiteSpace(context.PatchOrDiffText)
            ? context.PatchOrDiffText
            : context.Verification.CandidateOutput;

        DiffHygieneReport report = AnalyzePatch(patchText, policy);
        sw.Stop();

        if (!report.Passed)
        {
            var issues = new List<VerificationIssue>(report.Violations.Count);
            foreach (string v in report.Violations)
            {
                issues.Add(new VerificationIssue(
                    "diff_hygiene_violation",
                    v,
                    "patch",
                    "Keep edits minimal, stay within owned paths, and guard warp/ISA primitives for Wave32+Wave64."));
            }

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: $"Minimal-diff hygiene failed with {report.Violations.Count} violation(s) ({report.ChangedFilesCount} files, +{report.LinesAdded}/-{report.LinesRemoved}).",
                FailureReason: report.Violations[0],
                Issues: issues,
                SuggestedFix: issues[0].SuggestedFix,
                DurationMs: sw.Elapsed.TotalMilliseconds,
                DiffReport: report));
        }

        return ValueTask.FromResult(new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: $"Minimal-diff hygiene passed ({report.ChangedFilesCount} files, +{report.LinesAdded}/-{report.LinesRemoved}, ratio {report.PatchExpansionRatio:F2}x).",
            DurationMs: sw.Elapsed.TotalMilliseconds,
            DiffReport: report));
    }

    public static DiffHygieneReport AnalyzePatch(string? patchText, DiffHygienePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (string.IsNullOrWhiteSpace(patchText))
        {
            return new DiffHygieneReport(
                ChangedFilesCount: 0,
                LinesAdded: 0,
                LinesRemoved: 0,
                PatchExpansionRatio: 0.0,
                TouchedFiles: new List<string>(),
                Violations: new List<string> { "Candidate patch/output is empty." },
                Passed: false);
        }

        var touchedFiles = new List<string>();
        var touchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var violations = new List<string>();
        int linesAdded = 0;
        int linesRemoved = 0;

        string[] lines = patchText.Split(['\r', '\n']);
        bool hasWavefrontContext = patchText.Contains("warpSize", StringComparison.Ordinal) ||
                                   patchText.Contains("__AMDGCN_WAVEFRONT_SIZE", StringComparison.Ordinal) ||
                                   patchText.Contains("hip_compat.cuh", StringComparison.Ordinal) ||
                                   patchText.Contains("WARP_SIZE", StringComparison.Ordinal);
        bool hasHipPlatformGuard = patchText.Contains("__HIP_PLATFORM_AMD__", StringComparison.Ordinal);

        string? currentFile = null;
        foreach (string line in lines)
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                string path = NormalizeDiffPath(line[4..]);
                if (!string.IsNullOrEmpty(path) && !string.Equals(path, "/dev/null", StringComparison.Ordinal))
                {
                    currentFile = path;
                    if (touchedSet.Add(path))
                    {
                        touchedFiles.Add(path);
                    }
                }
                continue;
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('+'))
            {
                linesAdded++;
                string added = line[1..];
                CheckAddedLineHygiene(added, currentFile, policy, hasWavefrontContext, hasHipPlatformGuard, violations);
            }
            else if (line.StartsWith('-'))
            {
                linesRemoved++;
            }
        }

        if (touchedFiles.Count == 0 && linesAdded == 0 && linesRemoved == 0)
        {
            // Non-diff raw source snippet fallback: treat non-empty lines as added lines for static hygiene checks.
            foreach (string raw in lines)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    linesAdded++;
                    CheckAddedLineHygiene(raw, null, policy, hasWavefrontContext, hasHipPlatformGuard, violations);
                }
            }
        }

        if (policy.MaxChangedFiles > 0 && touchedFiles.Count > policy.MaxChangedFiles)
        {
            violations.Add($"Changed file count {touchedFiles.Count} exceeds MaxChangedFiles={policy.MaxChangedFiles}.");
        }

        int totalChanged = linesAdded + linesRemoved;
        if (policy.MaxChangedLines > 0 && totalChanged > policy.MaxChangedLines)
        {
            violations.Add($"Total changed lines {totalChanged} exceeds MaxChangedLines={policy.MaxChangedLines}.");
        }

        double ratio = linesRemoved > 0 ? (double)linesAdded / linesRemoved : (linesAdded > 0 ? 1.0 : 0.0);
        if (linesRemoved > 0 && policy.MaxPatchExpansionRatio > 0 && ratio > policy.MaxPatchExpansionRatio)
        {
            violations.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Patch expansion ratio {0:F2}x (+{1}/-{2}) exceeds MaxPatchExpansionRatio={3:F2}x.",
                ratio,
                linesAdded,
                linesRemoved,
                policy.MaxPatchExpansionRatio));
        }

        ValidateFilePaths(touchedFiles, policy, violations);

        return new DiffHygieneReport(
            ChangedFilesCount: touchedFiles.Count,
            LinesAdded: linesAdded,
            LinesRemoved: linesRemoved,
            PatchExpansionRatio: ratio,
            TouchedFiles: touchedFiles,
            Violations: violations,
            Passed: violations.Count == 0);
    }

    private static void CheckAddedLineHygiene(
        string added,
        string? currentFile,
        DiffHygienePolicy policy,
        bool hasWavefrontContext,
        bool hasHipPlatformGuard,
        List<string> violations)
    {
        string trimmed = added.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return;
        }

        string location = currentFile != null ? $" in '{currentFile}'" : string.Empty;

        if (policy.DisallowHardcodedWarpSize32)
        {
            bool hasShuffleWidth32 =
                (trimmed.Contains("__shfl_down(", StringComparison.Ordinal) ||
                 trimmed.Contains("__shfl_xor(", StringComparison.Ordinal) ||
                 trimmed.Contains("__shfl(", StringComparison.Ordinal)) &&
                trimmed.Contains(", 32)", StringComparison.Ordinal) &&
                !trimmed.Contains("hip_compat", StringComparison.OrdinalIgnoreCase);

            bool hasRawBitShiftWarp32 =
                (trimmed.Contains("threadIdx.x & 31", StringComparison.Ordinal) ||
                 trimmed.Contains("threadIdx.x >> 5", StringComparison.Ordinal)) &&
                !hasWavefrontContext;

            if (hasShuffleWidth32 || hasRawBitShiftWarp32)
            {
                violations.Add($"Hardcoded Wave32 assumption detected{location}: '{trimmed}'. Use warpSize / __AMDGCN_WAVEFRONT_SIZE or hip_compat.cuh.");
            }
        }

        if (policy.RequireWavefrontGuardForWarpShuffle &&
            (trimmed.Contains("__shfl_down_sync(", StringComparison.Ordinal) ||
             trimmed.Contains("__shfl_xor_sync(", StringComparison.Ordinal) ||
             trimmed.Contains("__shfl_sync(", StringComparison.Ordinal)) &&
            !hasWavefrontContext)
        {
            violations.Add($"Warp shuffle call{location} lacks wavefront guard (hip_compat.cuh, warpSize, or __AMDGCN_WAVEFRONT_SIZE).");
        }

        if (policy.RequireHipPlatformGuard &&
            (trimmed.Contains("#include <cuda_runtime.h>", StringComparison.Ordinal) ||
             trimmed.Contains("#include <mma.h>", StringComparison.Ordinal)) &&
            !hasHipPlatformGuard)
        {
            violations.Add($"CUDA-only include{location} added without __HIP_PLATFORM_AMD__ guard.");
        }
    }

    private static void ValidateFilePaths(List<string> touchedFiles, DiffHygienePolicy policy, List<string> violations)
    {
        foreach (string file in touchedFiles)
        {
            if (policy.ForbiddenPathPrefixes is { Count: > 0 })
            {
                foreach (string forbidden in policy.ForbiddenPathPrefixes)
                {
                    string norm = NormalizePrefix(forbidden);
                    if (!string.IsNullOrEmpty(norm) && file.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                    {
                        violations.Add($"File '{file}' violates forbidden path boundary '{norm}'.");
                    }
                }
            }

            if (policy.AllowedPathPrefixes is { Count: > 0 })
            {
                bool allowed = false;
                foreach (string prefix in policy.AllowedPathPrefixes)
                {
                    string norm = NormalizePrefix(prefix);
                    if (!string.IsNullOrEmpty(norm) && file.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                    {
                        allowed = true;
                        break;
                    }
                }
                if (!allowed)
                {
                    violations.Add($"File '{file}' is outside allowed ownership prefixes.");
                }
            }
        }
    }

    private static string NormalizeDiffPath(string raw)
    {
        string trimmed = raw.Trim().Trim('"');
        if (trimmed.StartsWith("a/", StringComparison.Ordinal) || trimmed.StartsWith("b/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }
        return trimmed.Replace('\\', '/');
    }

    private static string NormalizePrefix(string prefix)
        => prefix.Trim().Replace('\\', '/');
}

/// <summary>
/// Bridges an ordered set of <see cref="IHardwareValidationGate"/> checks into an <see cref="IVerificationHook"/>
/// for <see cref="Glacier.Agent.Workflows.LoopAgent"/>, <see cref="Glacier.Agent.Workflows.LlmAgent"/>, and
/// <see cref="Glacier.Agent.Runtime.AgentExecutionEngine"/>.
/// </summary>
public sealed class CompositeHardwareGateHook : IVerificationHook
{
    private readonly List<IHardwareValidationGate> _gates;
    private readonly Func<VerificationContext, HardwareGateContext>? _contextFactory;
    private readonly bool _failFast;
    private List<HardwareGateOutcome> _lastOutcomes = new();

    public string Name { get; }
    public IReadOnlyList<IHardwareValidationGate> Gates => _gates;
    public IReadOnlyList<HardwareGateOutcome> LastOutcomes => _lastOutcomes;

    public CompositeHardwareGateHook(
        IEnumerable<IHardwareValidationGate> gates,
        Func<VerificationContext, HardwareGateContext>? contextFactory = null,
        bool failFast = false,
        string name = "hardware_validator_composite")
    {
        ArgumentNullException.ThrowIfNull(gates);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        _gates = new List<IHardwareValidationGate>(gates);
        if (_gates.Count == 0)
        {
            throw new ArgumentException("At least one IHardwareValidationGate is required.", nameof(gates));
        }
        _contextFactory = contextFactory;
        _failFast = failFast;
        Name = name;
    }

    public async ValueTask<VerificationResult> VerifyAsync(VerificationContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        HardwareGateContext gateContext = _contextFactory != null
            ? _contextFactory(context)
            : new HardwareGateContext(context);

        var outcomes = new List<HardwareGateOutcome>(_gates.Count);
        var issues = new List<VerificationIssue>();
        var summaries = new StringBuilder();
        string? firstFailureReason = null;
        string? firstSuggestedFix = null;
        bool allPassed = true;

        foreach (IHardwareValidationGate gate in _gates)
        {
            ct.ThrowIfCancellationRequested();

            HardwareGateOutcome outcome;
            try
            {
                outcome = await gate.EvaluateAsync(gateContext, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                outcome = new HardwareGateOutcome(
                    GateName: gate.Name,
                    Kind: gate.Kind,
                    Passed: false,
                    Summary: $"Gate '{gate.Name}' threw {ex.GetType().Name}: {ex.Message}",
                    FailureReason: ex.Message,
                    Issues: new List<VerificationIssue> { new("gate_exception", ex.Message, gate.Name) },
                    SuggestedFix: "Fix the underlying gate runtime failure.");
            }

            outcomes.Add(outcome);
            Telemetry.MoatHardwareGateChecksCounter.Add(
                1,
                new KeyValuePair<string, object?>("gate", gate.Name),
                new KeyValuePair<string, object?>("kind", gate.Kind.ToString()),
                new KeyValuePair<string, object?>("passed", outcome.Passed));

            if (summaries.Length > 0) summaries.Append(" | ");
            summaries.Append(outcome.GateName).Append(": ").Append(outcome.Passed ? "PASS" : "FAIL");

            if (!outcome.Passed)
            {
                allPassed = false;
                firstFailureReason ??= outcome.FailureReason ?? outcome.Summary;
                firstSuggestedFix ??= outcome.SuggestedFix;
                if (outcome.Issues is { Count: > 0 })
                {
                    issues.AddRange(outcome.Issues);
                }
                else
                {
                    issues.Add(new VerificationIssue(
                        $"gate_failed_{gate.Kind}",
                        outcome.FailureReason ?? outcome.Summary,
                        gate.Name,
                        outcome.SuggestedFix));
                }

                if (_failFast)
                {
                    break;
                }
            }
        }

        _lastOutcomes = outcomes;

        if (allPassed)
        {
            return VerificationResult.Pass($"All {outcomes.Count} hardware gate(s) passed ({summaries}).", Name);
        }

        return VerificationResult.Fail(
            firstFailureReason ?? $"Hardware validation failed ({summaries}).",
            issues,
            firstSuggestedFix,
            Name,
            $"Hardware validation failed ({summaries}).");
    }
}
