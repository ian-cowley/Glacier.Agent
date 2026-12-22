namespace Glacier.Agent;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Validates kernel numerical parity across visible tuning shapes and hidden prime/odd/tail-misaligned
/// holdout shapes (plus optional 2-prompt 128-token greedy decoding parity) without ever leaking holdout shapes
/// into proposer prompts.
/// </summary>
public sealed class HoldoutParityGate : IHardwareValidationGate
{
    public const int GreedyTokenBudget = 128;

    public const string DefaultCodePrompt =
        "Write a clean, deterministic C function that computes a row-wise RMSNorm over an FP32 vector of length n without heap allocations.";

    public const string DefaultProsePrompt =
        "Summarize why memory-bandwidth-bound decode kernels benefit from vectorized loads and minimal synchronization barriers in three concise sentences.";

    /// <summary>
    /// Built-in hidden holdout matrix spanning <c>B = 1, 3, 8, 256</c> and prime/odd/tail-misaligned <c>M, N, K</c>.
    /// </summary>
    public static IReadOnlyList<KernelShapeSpec> DefaultHoldoutShapes { get; } =
    [
        new("holdout_b1_prime", Batch: 1, M: 127, N: 131, K: 33),
        new("holdout_b3_prime", Batch: 3, M: 251, N: 193, K: 97),
        new("holdout_b8_tail", Batch: 8, M: 61, N: 509, K: 129),
        new("holdout_b256_odd", Batch: 256, M: 17, N: 37, K: 19)
    ];

    private readonly Func<KernelShapeSpec, HardwareGateContext, CancellationToken, ValueTask<(float[] Actual, float[] Reference)>> _shapeSampler;
    private readonly HoldoutParityThresholds _defaultThresholds;
    private readonly Func<HardwareGateContext, CancellationToken, ValueTask<(bool Passed, string? Diagnostic)>>? _greedyParityProbe;
    private readonly IReadOnlyList<KernelShapeSpec>? _defaultVisibleShapes;
    private readonly IReadOnlyList<KernelShapeSpec>? _defaultHiddenHoldoutShapes;
    private readonly bool _requireHoldoutShapes;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.NumericalParity;
    public bool RequireHoldoutShapes => _requireHoldoutShapes;

    public HoldoutParityGate(
        Func<KernelShapeSpec, HardwareGateContext, CancellationToken, ValueTask<(float[] Actual, float[] Reference)>> shapeSampler,
        HoldoutParityThresholds? defaultThresholds = null,
        Func<HardwareGateContext, CancellationToken, ValueTask<(bool Passed, string? Diagnostic)>>? greedyParityProbe = null,
        IReadOnlyList<KernelShapeSpec>? defaultVisibleShapes = null,
        IReadOnlyList<KernelShapeSpec>? defaultHiddenHoldoutShapes = null,
        bool requireHoldoutShapes = true,
        string name = "holdout_parity_gate")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _shapeSampler = shapeSampler ?? throw new ArgumentNullException(nameof(shapeSampler));
        _defaultThresholds = defaultThresholds ?? HoldoutParityThresholds.QuantizedOrFp16;
        _greedyParityProbe = greedyParityProbe;
        _defaultVisibleShapes = defaultVisibleShapes;
        _defaultHiddenHoldoutShapes = defaultHiddenHoldoutShapes;
        _requireHoldoutShapes = requireHoldoutShapes;
        Name = name;
    }

    /// <summary>
    /// Creates a 2-prompt (<c>code</c> + <c>prose</c>) 128-token greedy (<c>temp = 0</c>) character-identical parity probe.
    /// </summary>
    public static Func<HardwareGateContext, CancellationToken, ValueTask<(bool Passed, string? Diagnostic)>> CreateTwoPromptGreedyProbe(
        Func<string, HardwareGateContext, CancellationToken, ValueTask<(string CandidateOutput, string BaselineOutput)>> promptRunner)
    {
        ArgumentNullException.ThrowIfNull(promptRunner);
        return async (ctx, ct) =>
        {
            (string Name, string Prompt)[] prompts =
            [
                ("code", DefaultCodePrompt),
                ("prose", DefaultProsePrompt)
            ];

            foreach ((string label, string prompt) in prompts)
            {
                ct.ThrowIfCancellationRequested();
                (string candidate, string baseline) = await promptRunner(prompt, ctx, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(baseline) || string.IsNullOrEmpty(candidate))
                {
                    return (false, $"Greedy 128-token parity probe '{label}' returned empty output.");
                }

                if (!string.Equals(candidate, baseline, StringComparison.Ordinal))
                {
                    int mismatchAt = FindFirstMismatchIndex(candidate, baseline);
                    return (false, $"Greedy 128-token parity diverged on '{label}' prompt at char index {mismatchAt} (candidateLen={candidate.Length}, baselineLen={baseline.Length}).");
                }
            }

            return (true, null);
        };
    }

    public static double ComputeL2RelativeError(
        ReadOnlySpan<float> actual,
        ReadOnlySpan<float> reference,
        out bool hasNonFinite)
    {
        hasNonFinite = false;
        double diffSq = 0.0;
        double refSq = 0.0;

        for (int i = 0; i < actual.Length; i++)
        {
            float a = actual[i];
            float r = reference[i];
            if (!float.IsFinite(a) || !float.IsFinite(r))
            {
                hasNonFinite = true;
                continue;
            }

            double d = (double)a - r;
            diffSq += d * d;
            refSq += (double)r * r;
        }

        if (hasNonFinite)
        {
            return double.NaN;
        }

        if (diffSq == 0.0 && refSq == 0.0)
        {
            return 0.0;
        }

        double refNorm = Math.Sqrt(refSq);
        return Math.Sqrt(diffSq) / Math.Max(refNorm, 1e-12);
    }

    public async ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();

        HoldoutParityThresholds thresholds = context.HoldoutThresholds ?? _defaultThresholds;
        IReadOnlyList<KernelShapeSpec> visibleShapes = context.VisibleShapes ?? _defaultVisibleShapes ?? Array.Empty<KernelShapeSpec>();
        IReadOnlyList<KernelShapeSpec> hiddenShapes = context.HiddenHoldoutShapes ?? _defaultHiddenHoldoutShapes ?? Array.Empty<KernelShapeSpec>();

        if (visibleShapes.Count == 0 && hiddenShapes.Count == 0)
        {
            sw.Stop();
            const string msg = "Holdout parity gate requires at least one KernelShapeSpec (fail-closed).";
            return CreateFailureOutcome(
                msg,
                new VerificationIssue("missing_parity_shapes", msg, "shapes", "Configure VisibleShapes and HiddenHoldoutShapes."),
                "Provide valid VisibleShapes and HiddenHoldoutShapes.",
                sw.Elapsed.TotalMilliseconds);
        }

        if (_requireHoldoutShapes && hiddenShapes.Count == 0)
        {
            sw.Stop();
            const string msg = "Holdout parity gate requires non-empty HiddenHoldoutShapes when RequireHoldoutShapes is true (fail-closed).";
            return CreateFailureOutcome(
                msg,
                new VerificationIssue("missing_holdout_shapes", msg, "hiddenHoldoutShapes", "Provide prime/odd/tail-misaligned HiddenHoldoutShapes (e.g., HoldoutParityGate.DefaultHoldoutShapes)."),
                "Supply HiddenHoldoutShapes such as HoldoutParityGate.DefaultHoldoutShapes.",
                sw.Elapsed.TotalMilliseconds);
        }

        if (!TryValidateShapes(visibleShapes, isHiddenHoldout: false, out string? shapeErr) ||
            !TryValidateShapes(hiddenShapes, isHiddenHoldout: true, out shapeErr))
        {
            sw.Stop();
            return CreateFailureOutcome(
                shapeErr!,
                new VerificationIssue("invalid_shape_spec", shapeErr!, "shapes", "Ensure Batch, M, N, and K are all > 0."),
                "Fix invalid shape dimensions so Batch > 0, M > 0, N > 0, and K > 0.",
                sw.Elapsed.TotalMilliseconds);
        }

        var shapeOutcomes = new List<HoldoutParityShapeOutcome>(visibleShapes.Count + hiddenShapes.Count);
        var issues = new List<VerificationIssue>();
        double worstL2 = 0.0;
        double worstCosine = 1.0;
        double worstAbs = 0.0;
        double worstRel = 0.0;
        bool anyNonFinite = false;
        int totalElemsEvaluated = 0;
        double sumWeightedAbs = 0.0;
        bool allShapesPassed = true;
        int shapeIndex = 0;

        for (int i = 0; i < visibleShapes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            HoldoutParityShapeOutcome outcome = await EvaluateSingleShapeAsync(
                visibleShapes[i],
                isHiddenHoldout: false,
                shapeIndex++,
                context,
                thresholds,
                issues,
                ct).ConfigureAwait(false);
            AccumulateOutcome(outcome, shapeOutcomes, ref worstL2, ref worstCosine, ref worstAbs, ref worstRel, ref anyNonFinite, ref totalElemsEvaluated, ref sumWeightedAbs, ref allShapesPassed);
        }

        for (int i = 0; i < hiddenShapes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            HoldoutParityShapeOutcome outcome = await EvaluateSingleShapeAsync(
                hiddenShapes[i],
                isHiddenHoldout: true,
                shapeIndex++,
                context,
                thresholds,
                issues,
                ct).ConfigureAwait(false);
            AccumulateOutcome(outcome, shapeOutcomes, ref worstL2, ref worstCosine, ref worstAbs, ref worstRel, ref anyNonFinite, ref totalElemsEvaluated, ref sumWeightedAbs, ref allShapesPassed);
        }

        bool? greedyPassed = null;
        if (_greedyParityProbe != null || thresholds.RequireGreedyTokenParity)
        {
            if (_greedyParityProbe == null)
            {
                greedyPassed = false;
                allShapesPassed = false;
                const string greedyMissing = "RequireGreedyTokenParity is enabled, but no greedy parity probe is configured (fail-closed).";
                issues.Add(new VerificationIssue("missing_greedy_parity_probe", greedyMissing, "greedyTokenParity", "Provide a 2-prompt (code + prose) 128-token greedy parity probe."));
            }
            else
            {
                (bool gOk, string? gDiag) = await _greedyParityProbe(context, ct).ConfigureAwait(false);
                greedyPassed = gOk;
                if (!gOk)
                {
                    allShapesPassed = false;
                    string diag = string.IsNullOrWhiteSpace(gDiag)
                        ? "128-token greedy parity probe failed against baseline runner."
                        : gDiag;
                    issues.Add(new VerificationIssue("greedy_token_parity_failed", diag, "greedyTokenParity", "Ensure candidate produces 100% character-identical 128-token greedy output on code and prose prompts."));
                }
            }
        }

        sw.Stop();

        var report = new HoldoutParityReport(
            TotalShapesEvaluated: shapeOutcomes.Count,
            VisibleShapesEvaluated: visibleShapes.Count,
            HiddenHoldoutShapesEvaluated: hiddenShapes.Count,
            WorstL2RelativeError: SanitizeFinite(worstL2, 0.0),
            WorstCosineSimilarity: SanitizeFinite(worstCosine, 0.0),
            WorstMaxAbsoluteError: SanitizeFinite(worstAbs, 0.0),
            WorstMaxRelativeError: SanitizeFinite(worstRel, 0.0),
            AnyNonFinite: anyNonFinite,
            GreedyTokenParityPassed: greedyPassed,
            ShapeOutcomes: shapeOutcomes,
            Passed: allShapesPassed);

        NumericalParityMetrics? aggregateMetrics = totalElemsEvaluated > 0
            ? new NumericalParityMetrics(
                MaxAbsoluteError: SanitizeFinite(worstAbs, 0.0),
                MaxRelativeError: SanitizeFinite(worstRel, 0.0),
                MeanAbsoluteError: SanitizeFinite(sumWeightedAbs / totalElemsEvaluated, 0.0),
                CosineSimilarity: SanitizeFinite(worstCosine, 0.0),
                ElementCount: totalElemsEvaluated,
                HasNonFinite: anyNonFinite,
                Passed: allShapesPassed)
            : null;

        if (!allShapesPassed)
        {
            string reason = issues.Count > 0
                ? issues[0].Message
                : "Holdout parity gate failed.";
            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: string.Format(
                    CultureInfo.InvariantCulture,
                    "Holdout parity failed ({0} visible, {1} holdout shapes; worstL2={2:E3}, worstCos={3:F6}).",
                    visibleShapes.Count,
                    hiddenShapes.Count,
                    report.WorstL2RelativeError,
                    report.WorstCosineSimilarity),
                FailureReason: reason,
                Issues: issues,
                SuggestedFix: issues.Count > 0 ? issues[0].SuggestedFix : "Fix numerical divergence or boundary/tail indexing across non-power-of-two shapes.",
                DurationMs: sw.Elapsed.TotalMilliseconds,
                ParityMetrics: aggregateMetrics)
            {
                HoldoutReport = report
            };
        }

        return new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: string.Format(
                CultureInfo.InvariantCulture,
                "Holdout parity passed ({0} visible, {1} holdout shapes; worstL2={2:E3}, worstCos={3:F6}).",
                visibleShapes.Count,
                hiddenShapes.Count,
                report.WorstL2RelativeError,
                report.WorstCosineSimilarity),
            DurationMs: sw.Elapsed.TotalMilliseconds,
            ParityMetrics: aggregateMetrics)
        {
            HoldoutReport = report
        };
    }

    private async ValueTask<HoldoutParityShapeOutcome> EvaluateSingleShapeAsync(
        KernelShapeSpec shape,
        bool isHiddenHoldout,
        int shapeIndex,
        HardwareGateContext context,
        HoldoutParityThresholds thresholds,
        List<VerificationIssue> issues,
        CancellationToken ct)
    {
        HardwareGateContext shapeCtx = context with { RotationSeed = unchecked(context.RotationSeed + shapeIndex) };
        (float[]? actual, float[]? reference) = await _shapeSampler(shape, shapeCtx, ct).ConfigureAwait(false);

        string publicShapeLabel = isHiddenHoldout ? "hidden_holdout" : shape.Name;

        if (actual == null || reference == null || actual.Length == 0 || reference.Length == 0 || actual.Length != reference.Length)
        {
            int actualLen = actual?.Length ?? 0;
            int refLen = reference?.Length ?? 0;
            string reason = isHiddenHoldout
                ? $"Shape '{publicShapeLabel}' returned invalid tensor lengths: actual={actualLen}, reference={refLen}."
                : $"Shape '{shape.Name}' ({shape.Batch}x{shape.M}x{shape.N}x{shape.K}, hidden=false) returned invalid tensor lengths: actual={actualLen}, reference={refLen}.";
            issues.Add(new VerificationIssue(
                "parity_shape_mismatch",
                reason,
                publicShapeLabel,
                "Return non-empty, equal-length actual and reference tensors for every evaluated shape."));

            return new HoldoutParityShapeOutcome(
                ShapeName: shape.Name,
                IsHiddenHoldout: isHiddenHoldout,
                ElementCount: actualLen,
                L2RelativeError: 0.0,
                CosineSimilarity: 0.0,
                MaxAbsoluteError: 0.0,
                MaxRelativeError: 0.0,
                HasNonFinite: false,
                Passed: false,
                FailureReason: reason);
        }

        var rawThresholds = new NumericalParityThresholds(
            MaxAbsoluteError: thresholds.MaxAbsoluteError ?? double.MaxValue,
            MaxRelativeError: thresholds.MaxRelativeError ?? double.MaxValue,
            MinCosineSimilarity: thresholds.MinCosineSimilarity,
            DisallowNonFinite: thresholds.DisallowNonFinite);

        NumericalParityMetrics metrics = NumericalParityGate.ComputeMetrics(actual, reference, rawThresholds);
        double l2RelErr = ComputeL2RelativeError(actual, reference, out bool l2NonFinite);
        bool hasNonFinite = metrics.HasNonFinite || l2NonFinite;

        bool finiteOk = !thresholds.DisallowNonFinite || !hasNonFinite;
        bool l2Ok = !hasNonFinite && double.IsFinite(l2RelErr) && l2RelErr <= thresholds.MaxL2RelativeError;
        bool cosOk = metrics.CosineSimilarity >= thresholds.MinCosineSimilarity;
        bool absOk = thresholds.MaxAbsoluteError == null || metrics.MaxAbsoluteError <= thresholds.MaxAbsoluteError.Value;
        bool relOk = thresholds.MaxRelativeError == null || metrics.MaxRelativeError <= thresholds.MaxRelativeError.Value;
        bool passed = finiteOk && l2Ok && cosOk && absOk && relOk;

        string? failureReason = null;
        if (!passed)
        {
            string scope = isHiddenHoldout ? "hidden holdout" : "visible";
            if (!finiteOk)
            {
                failureReason = $"Shape '{publicShapeLabel}' ({scope}) produced NaN or Infinity values.";
                issues.Add(new VerificationIssue("parity_non_finite", failureReason, publicShapeLabel, "Check accumulator initialization, division guards, and shared-memory bounds."));
            }
            else if (!l2Ok)
            {
                failureReason = string.Format(
                    CultureInfo.InvariantCulture,
                    "Shape '{0}' ({1}) L2RelErr {2:E3} exceeds threshold {3:E3} (cos={4:F6}).",
                    publicShapeLabel,
                    scope,
                    l2RelErr,
                    thresholds.MaxL2RelativeError,
                    metrics.CosineSimilarity);
                issues.Add(new VerificationIssue("parity_l2_rel_error_exceeded", failureReason, publicShapeLabel, "Audit non-power-of-two tail bounds, K-tile masking, and reduction lanes."));
            }
            else if (!cosOk)
            {
                failureReason = string.Format(
                    CultureInfo.InvariantCulture,
                    "Shape '{0}' ({1}) cosine similarity {2:F6} is below {3:F6}.",
                    publicShapeLabel,
                    scope,
                    metrics.CosineSimilarity,
                    thresholds.MinCosineSimilarity);
                issues.Add(new VerificationIssue("parity_cosine_below_threshold", failureReason, publicShapeLabel, "Verify thread-to-element indexing and shuffle masks on odd/prime shapes."));
            }
            else if (!absOk)
            {
                failureReason = string.Format(
                    CultureInfo.InvariantCulture,
                    "Shape '{0}' ({1}) max absolute error {2:E3} exceeds {3:E3}.",
                    publicShapeLabel,
                    scope,
                    metrics.MaxAbsoluteError,
                    thresholds.MaxAbsoluteError!.Value);
                issues.Add(new VerificationIssue("parity_abs_error_exceeded", failureReason, publicShapeLabel, "Verify dequantization scales and accumulation precision."));
            }
            else
            {
                failureReason = string.Format(
                    CultureInfo.InvariantCulture,
                    "Shape '{0}' ({1}) max relative error {2:E3} exceeds {3:E3}.",
                    publicShapeLabel,
                    scope,
                    metrics.MaxRelativeError,
                    thresholds.MaxRelativeError!.Value);
                issues.Add(new VerificationIssue("parity_rel_error_exceeded", failureReason, publicShapeLabel, "Verify numerical clamping and K-tile boundary handling."));
            }
        }

        return new HoldoutParityShapeOutcome(
            ShapeName: shape.Name,
            IsHiddenHoldout: isHiddenHoldout,
            ElementCount: metrics.ElementCount,
            L2RelativeError: SanitizeFinite(l2RelErr, 0.0),
            CosineSimilarity: SanitizeFinite(metrics.CosineSimilarity, 0.0),
            MaxAbsoluteError: SanitizeFinite(metrics.MaxAbsoluteError, 0.0),
            MaxRelativeError: SanitizeFinite(metrics.MaxRelativeError, 0.0),
            HasNonFinite: hasNonFinite,
            Passed: passed,
            FailureReason: failureReason);
    }

    private static void AccumulateOutcome(
        HoldoutParityShapeOutcome outcome,
        List<HoldoutParityShapeOutcome> list,
        ref double worstL2,
        ref double worstCosine,
        ref double worstAbs,
        ref double worstRel,
        ref bool anyNonFinite,
        ref int totalElems,
        ref double sumWeightedAbs,
        ref bool allPassed)
    {
        list.Add(outcome);
        if (!outcome.Passed) allPassed = false;
        if (outcome.HasNonFinite) anyNonFinite = true;
        if (outcome.L2RelativeError > worstL2) worstL2 = outcome.L2RelativeError;
        if (outcome.CosineSimilarity < worstCosine) worstCosine = outcome.CosineSimilarity;
        if (outcome.MaxAbsoluteError > worstAbs) worstAbs = outcome.MaxAbsoluteError;
        if (outcome.MaxRelativeError > worstRel) worstRel = outcome.MaxRelativeError;
        if (outcome.ElementCount > 0)
        {
            totalElems += outcome.ElementCount;
            sumWeightedAbs += outcome.MaxAbsoluteError * outcome.ElementCount;
        }
    }

    private static bool TryValidateShapes(IReadOnlyList<KernelShapeSpec> shapes, bool isHiddenHoldout, out string? error)
    {
        error = null;
        foreach (KernelShapeSpec s in shapes)
        {
            if (s == null || s.Batch <= 0 || s.M <= 0 || s.N <= 0 || s.K <= 0)
            {
                string name = isHiddenHoldout ? "hidden_holdout" : (s?.Name ?? "<null>");
                error = $"Invalid KernelShapeSpec '{name}': Batch, M, N, and K must all be > 0.";
                return false;
            }
        }
        return true;
    }

    private HardwareGateOutcome CreateFailureOutcome(
        string reason,
        VerificationIssue issue,
        string suggestedFix,
        double durationMs)
    {
        var report = new HoldoutParityReport(
            TotalShapesEvaluated: 0,
            VisibleShapesEvaluated: 0,
            HiddenHoldoutShapesEvaluated: 0,
            WorstL2RelativeError: 0.0,
            WorstCosineSimilarity: 0.0,
            WorstMaxAbsoluteError: 0.0,
            WorstMaxRelativeError: 0.0,
            AnyNonFinite: false,
            GreedyTokenParityPassed: null,
            ShapeOutcomes: new List<HoldoutParityShapeOutcome>(),
            Passed: false);

        return new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: false,
            Summary: reason,
            FailureReason: reason,
            Issues: new List<VerificationIssue> { issue },
            SuggestedFix: suggestedFix,
            DurationMs: durationMs)
        {
            HoldoutReport = report
        };
    }

    private static int FindFirstMismatchIndex(string a, string b)
    {
        int min = Math.Min(a.Length, b.Length);
        for (int i = 0; i < min; i++)
        {
            if (a[i] != b[i]) return i;
        }
        return min;
    }

    private static double SanitizeFinite(double value, double fallback)
        => double.IsFinite(value) ? value : fallback;
}
