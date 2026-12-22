namespace Glacier.Agent;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Validates interleaved A/B microbenchmark timing pairs against a host noise-floor threshold
/// and strict non-overlapping interquartile range (<c>candidateQ3 &lt; baselineQ1</c>).
/// </summary>
public sealed class BenchmarkSignificanceGate : IHardwareValidationGate
{
    private readonly Func<HardwareGateContext, CancellationToken, ValueTask<IReadOnlyList<BenchmarkTimingPair>>>? _sampler;
    private readonly int _minPairs;
    private readonly double _defaultMinImprovementPct;
    private readonly bool _requireNonOverlappingIqr;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.BenchmarkSignificance;
    public int MinPairs => _minPairs;
    public double DefaultMinImprovementPct => _defaultMinImprovementPct;
    public bool RequireNonOverlappingIqr => _requireNonOverlappingIqr;

    public BenchmarkSignificanceGate(
        Func<HardwareGateContext, CancellationToken, ValueTask<IReadOnlyList<BenchmarkTimingPair>>>? sampler = null,
        int minPairs = 5,
        double defaultMinImprovementPct = 0.015,
        bool requireNonOverlappingIqr = true,
        string name = "benchmark_significance_gate")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(minPairs, 1);
        if (!double.IsFinite(defaultMinImprovementPct) || defaultMinImprovementPct < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultMinImprovementPct), "Default minimum improvement must be finite and non-negative.");
        }

        Name = name;
        _sampler = sampler;
        _minPairs = minPairs;
        _defaultMinImprovementPct = defaultMinImprovementPct;
        _requireNonOverlappingIqr = requireNonOverlappingIqr;
    }

    public static double ComputeSortedPercentile(ReadOnlySpan<double> sorted, double percentile)
    {
        if (sorted.Length == 0) return 0.0;
        if (sorted.Length == 1) return sorted[0];

        double clamped = Math.Clamp(percentile, 0.0, 1.0);
        double index = clamped * (sorted.Length - 1);
        int lo = (int)Math.Floor(index);
        int hi = (int)Math.Ceiling(index);
        if (lo == hi) return sorted[lo];

        double fraction = index - lo;
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * fraction);
    }

    public async ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();

        IReadOnlyList<BenchmarkTimingPair>? pairs = context.BenchmarkPairs;
        if (pairs == null && _sampler != null)
        {
            pairs = await _sampler(context, ct).ConfigureAwait(false);
        }

        if (pairs == null)
        {
            sw.Stop();
            const string reason = "Benchmark significance gate received no interleaved timing pairs (fail-closed).";
            return CreateFailureOutcome(
                reason,
                new VerificationIssue("missing_benchmark_telemetry", reason, "benchmarkPairs", "Supply >= 5 interleaved [baseline, candidate] timing pairs."),
                "Run interleaved A/B benchmark pairs before significance evaluation.",
                sw.Elapsed.TotalMilliseconds,
                CreateEmptyReport(context.MinRequiredSpeedupPct ?? _defaultMinImprovementPct));
        }

        double requiredMinImprovement = context.MinRequiredSpeedupPct ?? _defaultMinImprovementPct;
        if (!double.IsFinite(requiredMinImprovement) || requiredMinImprovement < 0.0)
        {
            sw.Stop();
            string reason = $"Invalid MinRequiredSpeedupPct ({requiredMinImprovement}).";
            return CreateFailureOutcome(
                reason,
                new VerificationIssue("invalid_speedup_threshold", reason, "minRequiredSpeedupPct", "Provide a finite non-negative speedup threshold."),
                "Set a finite non-negative MinRequiredSpeedupPct.",
                sw.Elapsed.TotalMilliseconds,
                CreateEmptyReport(0.0));
        }

        if (pairs.Count < _minPairs)
        {
            sw.Stop();
            string reason = $"Insufficient interleaved A/B benchmark pairs: got {pairs.Count}, require at least {_minPairs} pairs ({_minPairs * 2} total runs).";
            return CreateFailureOutcome(
                reason,
                new VerificationIssue("insufficient_benchmark_pairs", reason, "benchmarkPairs", $"Execute at least {_minPairs} interleaved [baseline, candidate] pairs."),
                $"Collect at least {_minPairs} interleaved timing pairs in the same thermal window.",
                sw.Elapsed.TotalMilliseconds,
                CreateEmptyReport(requiredMinImprovement) with { PairCount = pairs.Count });
        }

        double[] baselineSamples = new double[pairs.Count];
        double[] candidateSamples = new double[pairs.Count];

        for (int i = 0; i < pairs.Count; i++)
        {
            BenchmarkTimingPair pair = pairs[i];
            if (pair == null ||
                !double.IsFinite(pair.BaselineUs) || pair.BaselineUs <= 0.0 ||
                !double.IsFinite(pair.CandidateUs) || pair.CandidateUs <= 0.0)
            {
                sw.Stop();
                string reason = $"Invalid non-positive or non-finite timing in pair index {i}: baseline={pair?.BaselineUs}, candidate={pair?.CandidateUs}.";
                return CreateFailureOutcome(
                    reason,
                    new VerificationIssue("invalid_benchmark_timing", reason, "benchmarkPairs", "Ensure all baseline and candidate timings are finite and strictly positive (> 0 us)."),
                    "Fix benchmark timing harness so every pair reports positive finite microsecond latencies.",
                    sw.Elapsed.TotalMilliseconds,
                    CreateEmptyReport(requiredMinImprovement) with { PairCount = pairs.Count });
            }

            baselineSamples[i] = pair.BaselineUs;
            candidateSamples[i] = pair.CandidateUs;
        }

        Array.Sort(baselineSamples);
        Array.Sort(candidateSamples);

        double baselineQ1 = ComputeSortedPercentile(baselineSamples, 0.25);
        double baselineMedian = ComputeSortedPercentile(baselineSamples, 0.50);
        double baselineQ3 = ComputeSortedPercentile(baselineSamples, 0.75);

        double candidateQ1 = ComputeSortedPercentile(candidateSamples, 0.25);
        double candidateMedian = ComputeSortedPercentile(candidateSamples, 0.50);
        double candidateQ3 = ComputeSortedPercentile(candidateSamples, 0.75);

        double rawSpeedupRatio = baselineMedian / candidateMedian;
        double speedupRatio = double.IsFinite(rawSpeedupRatio)
            ? rawSpeedupRatio
            : (double.IsPositiveInfinity(rawSpeedupRatio) ? double.MaxValue : 0.0);

        double rawImprovementPct = (baselineMedian - candidateMedian) / baselineMedian;
        double improvementPct = double.IsFinite(rawImprovementPct) ? rawImprovementPct : 0.0;
        bool iqrNonOverlapping = candidateQ3 < baselineQ1;

        bool meetsImprovement = improvementPct >= requiredMinImprovement;
        bool meetsIqr = !_requireNonOverlappingIqr || iqrNonOverlapping;
        bool passed = meetsImprovement && meetsIqr;

        sw.Stop();

        var report = new BenchmarkSignificanceReport(
            PairCount: pairs.Count,
            BaselineQ1Us: SanitizeFinite(baselineQ1),
            BaselineMedianUs: SanitizeFinite(baselineMedian),
            BaselineQ3Us: SanitizeFinite(baselineQ3),
            CandidateQ1Us: SanitizeFinite(candidateQ1),
            CandidateMedianUs: SanitizeFinite(candidateMedian),
            CandidateQ3Us: SanitizeFinite(candidateQ3),
            SpeedupRatio: speedupRatio,
            ImprovementPct: improvementPct,
            RequiredMinImprovementPct: SanitizeFinite(requiredMinImprovement),
            IqrNonOverlapping: iqrNonOverlapping,
            Passed: passed);

        if (!passed)
        {
            var issues = new List<VerificationIssue>(2);
            if (!meetsImprovement)
            {
                issues.Add(new VerificationIssue(
                    "benchmark_improvement_below_threshold",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Median improvement {0:P2} (baseline={1:F2} us, candidate={2:F2} us, speedup={3:F3}x) is below required noise floor {4:P2}.",
                        improvementPct,
                        baselineMedian,
                        candidateMedian,
                        speedupRatio,
                        requiredMinImprovement),
                    "improvementPct",
                    "Target a higher-impact memory coalescing, occupancy, or instruction scheduling optimization."));
            }

            if (!meetsIqr)
            {
                issues.Add(new VerificationIssue(
                    "benchmark_iqr_overlap",
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Candidate/baseline IQRs overlap (candidate Q3={0:F2} us >= baseline Q1={1:F2} us).",
                        candidateQ3,
                        baselineQ1),
                    "iqrNonOverlapping",
                    "Ensure speedup separates candidate Q3 cleanly below baseline Q1 under thermal stability."));
            }

            return new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: issues[0].Message,
                FailureReason: issues[0].Message,
                Issues: issues,
                SuggestedFix: issues[0].SuggestedFix,
                DurationMs: sw.Elapsed.TotalMilliseconds)
            {
                BenchmarkReport = report
            };
        }

        return new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: string.Format(
                CultureInfo.InvariantCulture,
                "Benchmark significance passed ({0} pairs, {1:F3}x / +{2:P2}, candidateQ3={3:F2} us < baselineQ1={4:F2} us).",
                pairs.Count,
                speedupRatio,
                improvementPct,
                candidateQ3,
                baselineQ1),
            DurationMs: sw.Elapsed.TotalMilliseconds)
        {
            BenchmarkReport = report
        };
    }

    private HardwareGateOutcome CreateFailureOutcome(
        string reason,
        VerificationIssue issue,
        string suggestedFix,
        double durationMs,
        BenchmarkSignificanceReport report)
    {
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
            BenchmarkReport = report
        };
    }

    private static double SanitizeFinite(double value)
        => double.IsFinite(value) ? value : 0.0;

    private static BenchmarkSignificanceReport CreateEmptyReport(double requiredMinImprovement)
        => new(
            PairCount: 0,
            BaselineQ1Us: 0.0,
            BaselineMedianUs: 0.0,
            BaselineQ3Us: 0.0,
            CandidateQ1Us: 0.0,
            CandidateMedianUs: 0.0,
            CandidateQ3Us: 0.0,
            SpeedupRatio: 0.0,
            ImprovementPct: 0.0,
            RequiredMinImprovementPct: double.IsFinite(requiredMinImprovement) ? requiredMinImprovement : 0.0,
            IqrNonOverlapping: false,
            Passed: false);
}
