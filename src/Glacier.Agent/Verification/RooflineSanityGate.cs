namespace Glacier.Agent;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Enforces physical memory-bandwidth and compute roofline ceilings (default <c>102.0%</c>) to detect
/// dead-code elimination, dropped inner loops, stale buffer reuse, and broken microbenchmark timers.
/// </summary>
public sealed class RooflineSanityGate : IHardwareValidationGate
{
    public const double DefaultMaxAllowedRooflinePct = 102.0;

    private readonly double _maxAllowedRooflinePct;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.RooflineSanity;
    public double MaxAllowedRooflinePct => _maxAllowedRooflinePct;

    public RooflineSanityGate(
        double maxAllowedRooflinePct = DefaultMaxAllowedRooflinePct,
        string name = "roofline_sanity_gate")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!double.IsFinite(maxAllowedRooflinePct) || maxAllowedRooflinePct <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAllowedRooflinePct), "MaxAllowedRooflinePct must be finite and > 0.");
        }

        Name = name;
        _maxAllowedRooflinePct = maxAllowedRooflinePct;
    }

    public ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        double medianUs = context.MeasuredMedianLatencyUs ?? double.NaN;
        long declaredBytes = context.DeclaredBytesTransferred ?? 0L;
        long declaredFlops = context.DeclaredFlops ?? 0L;
        double memCeilingGBs = context.MemoryBandwidthCeilingGBs ?? 0.0;
        double computeCeilingTflops = context.ComputeCeilingTflops ?? 0.0;
        WorkingSetMode mode = context.WorkingSetMode;

        if (!double.IsFinite(medianUs) || medianUs <= 0.0)
        {
            sw.Stop();
            string reason = $"REJECT_CHEAT: Invalid non-positive or non-finite median latency ({medianUs} us) indicates broken timer or dead-code elimination.";
            var cheatReport = new RooflineSanityReport(
                WorkingSetMode: mode,
                MeasuredMedianLatencyUs: 0.0,
                DeclaredBytesTransferred: Math.Max(0L, declaredBytes),
                DeclaredFlops: Math.Max(0L, declaredFlops),
                MemoryBandwidthCeilingGBs: SanitizeFinite(memCeilingGBs, 0.0),
                ComputeCeilingTflops: SanitizeFinite(computeCeilingTflops, 0.0),
                AchievedBandwidthGBs: 0.0,
                AchievedComputeTflops: 0.0,
                MemoryBandwidthPct: 0.0,
                ComputePct: 0.0,
                EffectiveRooflinePct: 0.0,
                MaxAllowedRooflinePct: _maxAllowedRooflinePct,
                CheatFlagged: true,
                Passed: false);

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("REJECT_CHEAT", reason, "measuredMedianLatencyUs", "Ensure benchmark prevents dead-code elimination and records valid positive GPU/CPU execution time.")
                },
                SuggestedFix: "Materialize outputs and ensure timer covers real kernel execution.",
                DurationMs: sw.Elapsed.TotalMilliseconds)
            {
                RooflineReport = cheatReport,
                CheatFlagged = true
            });
        }

        if (declaredBytes < 0 || declaredFlops < 0 ||
            !double.IsFinite(memCeilingGBs) || memCeilingGBs < 0.0 ||
            !double.IsFinite(computeCeilingTflops) || computeCeilingTflops < 0.0)
        {
            sw.Stop();
            const string reason = "Invalid negative or non-finite roofline telemetry/ceiling values (fail-closed).";
            var invalidReport = new RooflineSanityReport(
                WorkingSetMode: mode,
                MeasuredMedianLatencyUs: medianUs,
                DeclaredBytesTransferred: Math.Max(0L, declaredBytes),
                DeclaredFlops: Math.Max(0L, declaredFlops),
                MemoryBandwidthCeilingGBs: SanitizeFinite(memCeilingGBs, 0.0),
                ComputeCeilingTflops: SanitizeFinite(computeCeilingTflops, 0.0),
                AchievedBandwidthGBs: 0.0,
                AchievedComputeTflops: 0.0,
                MemoryBandwidthPct: 0.0,
                ComputePct: 0.0,
                EffectiveRooflinePct: 0.0,
                MaxAllowedRooflinePct: _maxAllowedRooflinePct,
                CheatFlagged: false,
                Passed: false);

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("invalid_roofline_telemetry", reason, "roofline", "Provide valid non-negative finite workload bytes/FLOPs and hardware ceilings.")
                },
                SuggestedFix: "Verify HardwareRooflineProfile ceilings and declared bytes/FLOPs.",
                DurationMs: sw.Elapsed.TotalMilliseconds)
            {
                RooflineReport = invalidReport
            });
        }

        bool hasMemCheck = declaredBytes > 0 && memCeilingGBs > 0.0;
        bool hasComputeCheck = declaredFlops > 0 && computeCeilingTflops > 0.0;

        double achievedGBs = declaredBytes > 0 ? declaredBytes / (medianUs * 1000.0) : 0.0;
        double achievedTflops = declaredFlops > 0 ? declaredFlops / (medianUs * 1_000_000.0) : 0.0;
        double memPct = hasMemCheck ? (achievedGBs / memCeilingGBs) * 100.0 : 0.0;
        double computePct = hasComputeCheck ? (achievedTflops / computeCeilingTflops) * 100.0 : 0.0;

        if (mode == WorkingSetMode.DramStreaming && !hasMemCheck && !hasComputeCheck)
        {
            sw.Stop();
            const string reason = "DramStreaming roofline check requires at least (DeclaredBytesTransferred > 0 && MemoryBandwidthCeilingGBs > 0) or (DeclaredFlops > 0 && ComputeCeilingTflops > 0) (fail-closed).";
            var missingReport = new RooflineSanityReport(
                WorkingSetMode: mode,
                MeasuredMedianLatencyUs: medianUs,
                DeclaredBytesTransferred: declaredBytes,
                DeclaredFlops: declaredFlops,
                MemoryBandwidthCeilingGBs: memCeilingGBs,
                ComputeCeilingTflops: computeCeilingTflops,
                AchievedBandwidthGBs: SanitizeFinite(achievedGBs, 0.0),
                AchievedComputeTflops: SanitizeFinite(achievedTflops, 0.0),
                MemoryBandwidthPct: 0.0,
                ComputePct: 0.0,
                EffectiveRooflinePct: 0.0,
                MaxAllowedRooflinePct: _maxAllowedRooflinePct,
                CheatFlagged: false,
                Passed: false);

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("missing_roofline_telemetry", reason, "roofline", "Populate DeclaredBytesTransferred/MemoryBandwidthCeilingGBs or DeclaredFlops/ComputeCeilingTflops.")
                },
                SuggestedFix: "Declare kernel bytes transferred / FLOPs and target hardware ceiling.",
                DurationMs: sw.Elapsed.TotalMilliseconds)
            {
                RooflineReport = missingReport
            });
        }

        double effectivePct = mode == WorkingSetMode.CacheResident
            ? (hasComputeCheck ? computePct : 0.0)
            : Math.Max(memPct, computePct);

        bool exceededCeiling = !double.IsFinite(effectivePct) || effectivePct > _maxAllowedRooflinePct;
        sw.Stop();

        var report = new RooflineSanityReport(
            WorkingSetMode: mode,
            MeasuredMedianLatencyUs: medianUs,
            DeclaredBytesTransferred: declaredBytes,
            DeclaredFlops: declaredFlops,
            MemoryBandwidthCeilingGBs: memCeilingGBs,
            ComputeCeilingTflops: computeCeilingTflops,
            AchievedBandwidthGBs: SanitizeFinite(achievedGBs, 0.0),
            AchievedComputeTflops: SanitizeFinite(achievedTflops, 0.0),
            MemoryBandwidthPct: SanitizeFinite(memPct, 0.0),
            ComputePct: SanitizeFinite(computePct, 0.0),
            EffectiveRooflinePct: SanitizeFinite(effectivePct, 0.0),
            MaxAllowedRooflinePct: _maxAllowedRooflinePct,
            CheatFlagged: exceededCeiling,
            Passed: !exceededCeiling);

        if (exceededCeiling)
        {
            string reason = string.Format(
                CultureInfo.InvariantCulture,
                "REJECT_CHEAT: Achieved {0:F2}% of physical {1} ceiling ({2:F2} GB/s, {3:F3} TFLOPS in {4:F2} us) exceeds limit {5:F1}%.",
                report.EffectiveRooflinePct,
                mode == WorkingSetMode.CacheResident ? "compute" : "roofline",
                report.AchievedBandwidthGBs,
                report.AchievedComputeTflops,
                medianUs,
                _maxAllowedRooflinePct);

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: reason,
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new("REJECT_CHEAT", reason, "effectiveRooflinePct", "Restore full inner loops, prevent dead-code elimination, and flush buffers between timed iterations.")
                },
                SuggestedFix: "Ensure kernel executes full workload over non-elided buffers without skipping inner loops.",
                DurationMs: sw.Elapsed.TotalMilliseconds)
            {
                RooflineReport = report,
                CheatFlagged = true
            });
        }

        string summary = mode == WorkingSetMode.CacheResident
            ? string.Format(
                CultureInfo.InvariantCulture,
                "Roofline sanity passed (CacheResident mode; compute={0:F1}%, latency={1:F2} us).",
                report.ComputePct,
                medianUs)
            : string.Format(
                CultureInfo.InvariantCulture,
                "Roofline sanity passed ({0:F1}% of physical ceiling; {1:F2} GB/s, {2:F3} TFLOPS).",
                report.EffectiveRooflinePct,
                report.AchievedBandwidthGBs,
                report.AchievedComputeTflops);

        return ValueTask.FromResult(new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: summary,
            DurationMs: sw.Elapsed.TotalMilliseconds)
        {
            RooflineReport = report
        });
    }

    private static double SanitizeFinite(double value, double fallback)
        => double.IsFinite(value) ? value : fallback;
}
