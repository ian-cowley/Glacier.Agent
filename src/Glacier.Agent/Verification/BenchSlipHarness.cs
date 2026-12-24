using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Glacier.Agent.Verification;

/// <summary>
/// Verdict emitted by <see cref="BenchSlipHarness.CompareAsync"/> after A/B benchmarking two agent configs.
/// </summary>
public enum BenchSlipVerdict
{
    KeepBaseline = 0,
    AdoptCandidate = 1,
    PruneBloat = 2,
    TradeoffReview = 3
}

/// <summary>
/// Single benchmark evaluation task executed under both baseline and candidate instruction/skill setups.
/// </summary>
public sealed record BenchSlipTask(string Id, string Prompt);

/// <summary>
/// Single execution measurement captured by <see cref="BenchSlipHarness"/>.
/// </summary>
public sealed class BenchSlipRunSample
{
    public string Variant { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public int Repetition { get; set; }
    public bool Passed { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public double LatencyMs { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Aggregate accuracy, token, and latency statistics for one A/B variant.
/// </summary>
public sealed class BenchSlipVariantSummary
{
    public string Name { get; set; } = string.Empty;
    public int TotalRuns { get; set; }
    public int PassedRuns { get; set; }
    public double PassRate { get; set; }
    public double MeanTotalTokens { get; set; }
    public double MeanPromptTokens { get; set; }
    public double MeanLatencyMs { get; set; }
}

/// <summary>
/// Complete empirical comparison report matching the BenchSlip skill/rule overhead benchmark.
/// </summary>
public sealed class BenchSlipComparisonReport
{
    public BenchSlipVariantSummary Baseline { get; set; } = new();
    public BenchSlipVariantSummary Candidate { get; set; } = new();
    public double PassRateDelta { get; set; }
    public double TokenOverheadRatio { get; set; }
    public double LatencyOverheadRatio { get; set; }
    public BenchSlipVerdict Verdict { get; set; }
    public string Explanation { get; set; } = string.Empty;
    public List<BenchSlipRunSample> Samples { get; set; } = [];
}

/// <summary>
/// Outcome returned by a single variant runner invocation inside <see cref="BenchSlipHarness"/>.
/// </summary>
public sealed record BenchSlipExecutionOutcome(
    bool Passed,
    int PromptTokens,
    int CompletionTokens,
    string? ErrorMessage = null);

/// <summary>
/// Empirical A/B harness for testing whether added skills, rules, or MCP tools improve task pass rate
/// enough to justify their prompt-token and latency overhead (inspired by <c>bref457/benchslip</c>).
/// </summary>
public static class BenchSlipHarness
{
    public static async Task<BenchSlipComparisonReport> CompareAsync(
        string baselineName,
        Func<BenchSlipTask, int, CancellationToken, Task<BenchSlipExecutionOutcome>> runBaseline,
        string candidateName,
        Func<BenchSlipTask, int, CancellationToken, Task<BenchSlipExecutionOutcome>> runCandidate,
        IReadOnlyList<BenchSlipTask> tasks,
        int repetitions = 3,
        double bloatTokenRatioThreshold = 1.25,
        double minMeaningfulPassGain = 0.02,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineName);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateName);
        ArgumentNullException.ThrowIfNull(runBaseline);
        ArgumentNullException.ThrowIfNull(runCandidate);
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0) throw new ArgumentException("At least one task is required.", nameof(tasks));
        if (repetitions <= 0) throw new ArgumentOutOfRangeException(nameof(repetitions), "Repetitions must be positive.");

        var samples = new List<BenchSlipRunSample>(tasks.Count * repetitions * 2);

        foreach (BenchSlipTask task in tasks)
        {
            for (int rep = 1; rep <= repetitions; rep++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                samples.Add(await ExecuteSampleAsync(baselineName, task, rep, runBaseline, cancellationToken).ConfigureAwait(false));
                cancellationToken.ThrowIfCancellationRequested();
                samples.Add(await ExecuteSampleAsync(candidateName, task, rep, runCandidate, cancellationToken).ConfigureAwait(false));
            }
        }

        BenchSlipVariantSummary baseSum = Summarize(baselineName, samples);
        BenchSlipVariantSummary candSum = Summarize(candidateName, samples);

        double passDelta = Math.Round(candSum.PassRate - baseSum.PassRate, 4);
        double tokRatio = baseSum.MeanTotalTokens > 0
            ? Math.Round(candSum.MeanTotalTokens / baseSum.MeanTotalTokens, 3)
            : 1.0;
        double latRatio = baseSum.MeanLatencyMs > 0
            ? Math.Round(candSum.MeanLatencyMs / baseSum.MeanLatencyMs, 3)
            : 1.0;

        (BenchSlipVerdict verdict, string explanation) = DecideVerdict(
            baselineName,
            candidateName,
            passDelta,
            tokRatio,
            bloatTokenRatioThreshold,
            minMeaningfulPassGain);

        return new BenchSlipComparisonReport
        {
            Baseline = baseSum,
            Candidate = candSum,
            PassRateDelta = passDelta,
            TokenOverheadRatio = tokRatio,
            LatencyOverheadRatio = latRatio,
            Verdict = verdict,
            Explanation = explanation,
            Samples = samples,
        };
    }

    private static async Task<BenchSlipRunSample> ExecuteSampleAsync(
        string variantName,
        BenchSlipTask task,
        int rep,
        Func<BenchSlipTask, int, CancellationToken, Task<BenchSlipExecutionOutcome>> runner,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            BenchSlipExecutionOutcome outcome = await runner(task, rep, ct).ConfigureAwait(false);
            sw.Stop();
            int total = Math.Max(0, outcome.PromptTokens) + Math.Max(0, outcome.CompletionTokens);
            return new BenchSlipRunSample
            {
                Variant = variantName,
                TaskId = task.Id,
                Repetition = rep,
                Passed = outcome.Passed,
                PromptTokens = Math.Max(0, outcome.PromptTokens),
                CompletionTokens = Math.Max(0, outcome.CompletionTokens),
                TotalTokens = total,
                LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                ErrorMessage = outcome.ErrorMessage,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            return new BenchSlipRunSample
            {
                Variant = variantName,
                TaskId = task.Id,
                Repetition = rep,
                Passed = false,
                LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                ErrorMessage = ex.Message,
            };
        }
    }

    private static BenchSlipVariantSummary Summarize(string name, List<BenchSlipRunSample> allSamples)
    {
        var subset = allSamples.Where(s => string.Equals(s.Variant, name, StringComparison.Ordinal)).ToList();
        int total = subset.Count;
        int passed = subset.Count(static s => s.Passed);
        return new BenchSlipVariantSummary
        {
            Name = name,
            TotalRuns = total,
            PassedRuns = passed,
            PassRate = total > 0 ? Math.Round((double)passed / total, 4) : 0.0,
            MeanTotalTokens = total > 0 ? Math.Round(subset.Average(static s => (double)s.TotalTokens), 2) : 0.0,
            MeanPromptTokens = total > 0 ? Math.Round(subset.Average(static s => (double)s.PromptTokens), 2) : 0.0,
            MeanLatencyMs = total > 0 ? Math.Round(subset.Average(static s => s.LatencyMs), 3) : 0.0,
        };
    }

    private static (BenchSlipVerdict, string) DecideVerdict(
        string baselineName,
        string candidateName,
        double passDelta,
        double tokRatio,
        double bloatThreshold,
        double minGain)
    {
        if (passDelta >= minGain && tokRatio <= bloatThreshold)
            return (BenchSlipVerdict.AdoptCandidate, $"'{candidateName}' lifts pass rate by {passDelta:+0.0%;-0.0%} within acceptable token overhead ({tokRatio:0.00}x).");

        if (passDelta >= minGain && tokRatio > bloatThreshold)
            return (BenchSlipVerdict.TradeoffReview, $"'{candidateName}' lifts pass rate by {passDelta:+0.0%;-0.0%}, but costs {tokRatio:0.00}x tokens vs '{baselineName}'.");

        if (passDelta < -minGain)
            return (BenchSlipVerdict.KeepBaseline, $"'{candidateName}' regressed pass rate by {passDelta:+0.0%;-0.0%} vs '{baselineName}'.");

        if (tokRatio > bloatThreshold)
            return (BenchSlipVerdict.PruneBloat, $"'{candidateName}' matched '{baselineName}' accuracy ({passDelta:+0.0%;-0.0%}) while inflating token cost {tokRatio:0.00}x — prune unused skills/rules.");

        if (tokRatio < 0.90)
            return (BenchSlipVerdict.AdoptCandidate, $"'{candidateName}' matched '{baselineName}' accuracy while reducing token usage to {tokRatio:0.00}x.");

        return (BenchSlipVerdict.KeepBaseline, $"No material pass-rate or token-cost advantage over '{baselineName}'.");
    }
}
