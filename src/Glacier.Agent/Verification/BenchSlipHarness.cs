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
    public int ToolCalls { get; set; }
    public double LatencyMs { get; set; }
    public double WallClockSeconds { get; set; }
    public string Category { get; set; } = string.Empty;
    public string? Repo { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Aggregate accuracy, token, tool-call, and latency statistics for one A/B variant.
/// </summary>
public sealed class BenchSlipVariantSummary
{
    public string Name { get; set; } = string.Empty;
    public int TotalRuns { get; set; }
    public int PassedRuns { get; set; }
    public double PassRate { get; set; }
    public double MeanTotalTokens { get; set; }
    public double MeanPromptTokens { get; set; }
    public double MeanToolCalls { get; set; }
    public int TotalPromptTokens { get; set; }
    public int TotalCompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int TotalToolCalls { get; set; }
    public double TotalWallClockSeconds { get; set; }
    public double MeanWallClockSeconds { get; set; }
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
    public double ToolCallOverheadRatio { get; set; }
    public double ToolCallReductionRatio { get; set; }
    public double LatencyOverheadRatio { get; set; }
    public BenchSlipVerdict Verdict { get; set; }
    public bool Rejected { get; set; }
    public string RejectionReason { get; set; } = string.Empty;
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
    string? ErrorMessage = null,
    int ToolCalls = 0,
    double? WallClockSeconds = null);

/// <summary>
/// Empirical A/B harness for testing whether added skills, rules, or MCP tools improve task pass rate
/// enough to justify their prompt-token, tool-call, and latency overhead (inspired by <c>bref457/benchslip</c>).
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
                samples.Add(await ExecuteSampleAsync(baselineName, task, rep, category: string.Empty, repo: null, runBaseline, cancellationToken).ConfigureAwait(false));
                cancellationToken.ThrowIfCancellationRequested();
                samples.Add(await ExecuteSampleAsync(candidateName, task, rep, category: string.Empty, repo: null, runCandidate, cancellationToken).ConfigureAwait(false));
            }
        }

        return BuildComparisonReport(
            baselineName,
            candidateName,
            samples,
            bloatTokenRatioThreshold,
            minMeaningfulPassGain,
            strictPillar23Gate: false,
            maxTokenIncreaseRatio: 1.10,
            minToolCallReductionRatio: 0.20);
    }

    /// <summary>
    /// Runs a paired A/B comparison across a multi-repo <see cref="BenchSlipRepoTask"/> suite
    /// inside isolated Git worktrees, optionally emitting JSONL metrics and enforcing the Pillar 23
    /// automatic rejection gate (reject on any pass-rate drop, or token spend &gt; +10% without
    /// pass-rate gain or &gt;= 20% tool-call reduction).
    /// </summary>
    public static async Task<BenchSlipComparisonReport> CompareSuiteAsync(
        string baselineName,
        Func<BenchSlipWorktreeContext, CancellationToken, Task<BenchSlipExecutionOutcome>> runBaseline,
        string candidateName,
        Func<BenchSlipWorktreeContext, CancellationToken, Task<BenchSlipExecutionOutcome>> runCandidate,
        IReadOnlyList<BenchSlipRepoTask> tasks,
        BenchSlipSuiteOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineName);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateName);
        ArgumentNullException.ThrowIfNull(runBaseline);
        ArgumentNullException.ThrowIfNull(runCandidate);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(options);
        if (tasks.Count == 0) throw new ArgumentException("At least one task is required.", nameof(tasks));
        if (options.Repetitions <= 0) throw new ArgumentOutOfRangeException(nameof(options), "Repetitions must be positive.");
        if (string.IsNullOrWhiteSpace(options.SourceRepoPath))
            throw new ArgumentException("SourceRepoPath is required.", nameof(options));

        var samples = new List<BenchSlipRunSample>(tasks.Count * options.Repetitions * 2);

        foreach (BenchSlipRepoTask task in tasks)
        {
            for (int rep = 1; rep <= options.Repetitions; rep++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                samples.Add(await BenchSlipSuite.ExecuteInWorktreeAsync(
                    options, baselineName, task, rep, runBaseline, cancellationToken).ConfigureAwait(false));
                cancellationToken.ThrowIfCancellationRequested();
                samples.Add(await BenchSlipSuite.ExecuteInWorktreeAsync(
                    options, candidateName, task, rep, runCandidate, cancellationToken).ConfigureAwait(false));
            }
        }

        BenchSlipComparisonReport report = BuildComparisonReport(
            baselineName,
            candidateName,
            samples,
            bloatTokenRatioThreshold: options.MaxTokenIncreaseRatio,
            minMeaningfulPassGain: options.MinMeaningfulPassGain,
            strictPillar23Gate: true,
            maxTokenIncreaseRatio: options.MaxTokenIncreaseRatio,
            minToolCallReductionRatio: options.MinToolCallReductionRatio);

        if (!string.IsNullOrWhiteSpace(options.JsonlOutputPath))
        {
            await BenchSlipSuite.WriteJsonlAsync(options.JsonlOutputPath, report, cancellationToken).ConfigureAwait(false);
        }

        return report;
    }

    /// <summary>
    /// Evaluates the Pillar 23 automatic rejection gate against summary metrics:
    /// rejects if pass rate drops, or if token spend rises by more than <paramref name="maxTokenIncreaseRatio"/>
    /// (default <c>1.10</c>) with no pass-rate gain and less than <paramref name="minToolCallReductionRatio"/>
    /// (default <c>0.20</c>) tool-call reduction.
    /// </summary>
    public static (bool Rejected, string Reason) EvaluateRejectionGate(
        double passRateDelta,
        double tokenOverheadRatio,
        double toolCallReductionRatio,
        double maxTokenIncreaseRatio = 1.10,
        double minToolCallReductionRatio = 0.20)
    {
        if (passRateDelta < 0.0)
        {
            return (true, $"Pass rate dropped by {passRateDelta:+0.0%;-0.0%}.");
        }

        if (tokenOverheadRatio > maxTokenIncreaseRatio &&
            passRateDelta <= 0.0 &&
            toolCallReductionRatio < minToolCallReductionRatio)
        {
            return (true,
                $"Token spend rose to {tokenOverheadRatio:0.00}x (> {maxTokenIncreaseRatio:0.00}x) with no pass-rate gain ({passRateDelta:+0.0%;-0.0%}) and only {toolCallReductionRatio:0.0%} tool-call reduction (< {minToolCallReductionRatio:0.0%}).");
        }

        return (false, string.Empty);
    }

    private static BenchSlipComparisonReport BuildComparisonReport(
        string baselineName,
        string candidateName,
        List<BenchSlipRunSample> samples,
        double bloatTokenRatioThreshold,
        double minMeaningfulPassGain,
        bool strictPillar23Gate,
        double maxTokenIncreaseRatio,
        double minToolCallReductionRatio)
    {
        BenchSlipVariantSummary baseSum = Summarize(baselineName, samples);
        BenchSlipVariantSummary candSum = Summarize(candidateName, samples);

        double passDelta = Math.Round(candSum.PassRate - baseSum.PassRate, 4);
        double tokRatio = baseSum.MeanTotalTokens > 0
            ? Math.Round(candSum.MeanTotalTokens / baseSum.MeanTotalTokens, 3)
            : 1.0;
        double latRatio = baseSum.MeanLatencyMs > 0
            ? Math.Round(candSum.MeanLatencyMs / baseSum.MeanLatencyMs, 3)
            : 1.0;
        double toolRatio = baseSum.MeanToolCalls > 0
            ? Math.Round(candSum.MeanToolCalls / baseSum.MeanToolCalls, 3)
            : 1.0;
        double toolReduction = baseSum.MeanToolCalls > 0
            ? Math.Round((baseSum.MeanToolCalls - candSum.MeanToolCalls) / baseSum.MeanToolCalls, 4)
            : 0.0;

        (bool rejected, string rejectionReason) = EvaluateRejectionGate(
            passDelta,
            tokRatio,
            toolReduction,
            maxTokenIncreaseRatio: strictPillar23Gate ? maxTokenIncreaseRatio : Math.Max(maxTokenIncreaseRatio, bloatTokenRatioThreshold),
            minToolCallReductionRatio: minToolCallReductionRatio);

        (BenchSlipVerdict verdict, string explanation) = DecideVerdict(
            baselineName,
            candidateName,
            passDelta,
            tokRatio,
            toolReduction,
            bloatTokenRatioThreshold,
            minMeaningfulPassGain,
            strictPillar23Gate,
            rejected,
            rejectionReason);

        return new BenchSlipComparisonReport
        {
            Baseline = baseSum,
            Candidate = candSum,
            PassRateDelta = passDelta,
            TokenOverheadRatio = tokRatio,
            ToolCallOverheadRatio = toolRatio,
            ToolCallReductionRatio = toolReduction,
            LatencyOverheadRatio = latRatio,
            Verdict = verdict,
            Rejected = rejected,
            RejectionReason = rejectionReason,
            Explanation = explanation,
            Samples = samples,
        };
    }

    private static async Task<BenchSlipRunSample> ExecuteSampleAsync(
        string variantName,
        BenchSlipTask task,
        int rep,
        string category,
        string? repo,
        Func<BenchSlipTask, int, CancellationToken, Task<BenchSlipExecutionOutcome>> runner,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            BenchSlipExecutionOutcome outcome = await runner(task, rep, ct).ConfigureAwait(false);
            sw.Stop();
            int prompt = Math.Max(0, outcome.PromptTokens);
            int completion = Math.Max(0, outcome.CompletionTokens);
            double latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            double wallSec = outcome.WallClockSeconds.HasValue
                ? Math.Round(Math.Max(0.0, outcome.WallClockSeconds.Value), 6)
                : Math.Round(sw.Elapsed.TotalSeconds, 6);
            return new BenchSlipRunSample
            {
                Variant = variantName,
                TaskId = task.Id,
                Repetition = rep,
                Passed = outcome.Passed,
                PromptTokens = prompt,
                CompletionTokens = completion,
                TotalTokens = prompt + completion,
                ToolCalls = Math.Max(0, outcome.ToolCalls),
                LatencyMs = latencyMs,
                WallClockSeconds = wallSec,
                Category = category,
                Repo = repo,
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
                WallClockSeconds = Math.Round(sw.Elapsed.TotalSeconds, 6),
                Category = category,
                Repo = repo,
                ErrorMessage = ex.Message,
            };
        }
    }

    private static BenchSlipVariantSummary Summarize(string name, List<BenchSlipRunSample> allSamples)
    {
        var subset = allSamples.Where(s => string.Equals(s.Variant, name, StringComparison.Ordinal)).ToList();
        int total = subset.Count;
        int passed = subset.Count(static s => s.Passed);
        int totalPrompt = subset.Sum(static s => s.PromptTokens);
        int totalCompletion = subset.Sum(static s => s.CompletionTokens);
        int totalTokens = subset.Sum(static s => s.TotalTokens);
        int totalToolCalls = subset.Sum(static s => s.ToolCalls);
        double totalWallSec = Math.Round(subset.Sum(static s => s.WallClockSeconds), 6);
        return new BenchSlipVariantSummary
        {
            Name = name,
            TotalRuns = total,
            PassedRuns = passed,
            PassRate = total > 0 ? Math.Round((double)passed / total, 4) : 0.0,
            MeanTotalTokens = total > 0 ? Math.Round((double)totalTokens / total, 2) : 0.0,
            MeanPromptTokens = total > 0 ? Math.Round((double)totalPrompt / total, 2) : 0.0,
            MeanToolCalls = total > 0 ? Math.Round((double)totalToolCalls / total, 2) : 0.0,
            TotalPromptTokens = totalPrompt,
            TotalCompletionTokens = totalCompletion,
            TotalTokens = totalTokens,
            TotalToolCalls = totalToolCalls,
            TotalWallClockSeconds = totalWallSec,
            MeanWallClockSeconds = total > 0 ? Math.Round(totalWallSec / total, 6) : 0.0,
            MeanLatencyMs = total > 0 ? Math.Round(subset.Average(static s => s.LatencyMs), 3) : 0.0,
        };
    }

    private static (BenchSlipVerdict, string) DecideVerdict(
        string baselineName,
        string candidateName,
        double passDelta,
        double tokRatio,
        double toolReduction,
        double bloatThreshold,
        double minGain,
        bool strictPillar23Gate,
        bool rejected,
        string rejectionReason)
    {
        if (strictPillar23Gate && rejected)
        {
            BenchSlipVerdict rejectVerdict = passDelta < 0.0 ? BenchSlipVerdict.KeepBaseline : BenchSlipVerdict.PruneBloat;
            return (rejectVerdict, $"Rejected '{candidateName}' vs '{baselineName}': {rejectionReason}");
        }

        if (passDelta >= minGain && tokRatio <= bloatThreshold)
            return (BenchSlipVerdict.AdoptCandidate, $"'{candidateName}' lifts pass rate by {passDelta:+0.0%;-0.0%} within acceptable token overhead ({tokRatio:0.00}x).");

        if (passDelta >= minGain && tokRatio > bloatThreshold)
            return (BenchSlipVerdict.TradeoffReview, $"'{candidateName}' lifts pass rate by {passDelta:+0.0%;-0.0%}, but costs {tokRatio:0.00}x tokens vs '{baselineName}'.");

        if (passDelta < -minGain)
            return (BenchSlipVerdict.KeepBaseline, $"'{candidateName}' regressed pass rate by {passDelta:+0.0%;-0.0%} vs '{baselineName}'.");

        if (strictPillar23Gate && passDelta >= 0.0 && toolReduction >= 0.20)
            return (BenchSlipVerdict.AdoptCandidate, $"'{candidateName}' matched or improved '{baselineName}' ({passDelta:+0.0%;-0.0%}) while cutting tool calls by {toolReduction:0.0%} ({tokRatio:0.00}x tokens).");

        if (tokRatio > bloatThreshold)
            return (BenchSlipVerdict.PruneBloat, $"'{candidateName}' matched '{baselineName}' accuracy ({passDelta:+0.0%;-0.0%}) while inflating token cost {tokRatio:0.00}x — prune unused skills/rules.");

        if (tokRatio < 0.90)
            return (BenchSlipVerdict.AdoptCandidate, $"'{candidateName}' matched '{baselineName}' accuracy while reducing token usage to {tokRatio:0.00}x.");

        return (BenchSlipVerdict.KeepBaseline, $"No material pass-rate or token-cost advantage over '{baselineName}'.");
    }
}
