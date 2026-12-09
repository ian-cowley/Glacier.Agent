namespace Glacier.Agent.Runtime;

using System;
using Glacier.Bundle.Budgeting;

/// <summary>
/// Configuration for opt-in entropy-guided compaction of oversized tool execution outputs
/// before they are appended to the agent's prompt context.
/// </summary>
public sealed class ToolOutputCompactionOptions
{
    /// <summary>Enables automatic compaction of tool outputs exceeding <see cref="MaxToolOutputTokens"/>. Default is <see langword="false"/>.</summary>
    public bool Enabled { get; set; }

    /// <summary>Maximum allowed estimated tokens per tool output before compaction is triggered. Default is 512.</summary>
    public int MaxToolOutputTokens { get; set; } = 512;

    /// <summary>Compaction strategy applied to oversized tool outputs. Default is <see cref="CompactionStrategy.EntropyPrune"/>.</summary>
    public CompactionStrategy Strategy { get; set; } = CompactionStrategy.EntropyPrune;

    /// <summary>Optional custom surprisal scorer (defaults to zero-dependency offline <see cref="AdaptiveMarkovSurprisalScorer.Default"/>).</summary>
    public ITokenSurprisalScorer? SurprisalScorer { get; set; }
}

/// <summary>
/// Native AOT-compatible helper that compacts oversized tool outputs using <c>Glacier.Bundle</c>'s
/// <see cref="CompactionStrategy.EntropyPrune"/> so high-information error lines, stack traces,
/// and identifiers survive while repetitive log boilerplate is pruned.
/// </summary>
public static class ToolOutputCompactor
{
    private static readonly HeuristicTokenEstimator s_estimator = new();

    /// <summary>
    /// Compacts <paramref name="toolOutput"/> when <paramref name="options"/> is enabled and the output exceeds
    /// <see cref="ToolOutputCompactionOptions.MaxToolOutputTokens"/>.
    /// </summary>
    public static string Compact(
        string toolOutput,
        ToolOutputCompactionOptions? options,
        out bool wasCompacted,
        out int originalTokens,
        out int compactedTokens)
    {
        if (string.IsNullOrEmpty(toolOutput))
        {
            wasCompacted = false;
            originalTokens = 0;
            compactedTokens = 0;
            return toolOutput ?? string.Empty;
        }

        if (options is null || !options.Enabled || options.MaxToolOutputTokens <= 0)
        {
            wasCompacted = false;
            originalTokens = 0;
            compactedTokens = 0;
            return toolOutput;
        }

        originalTokens = s_estimator.EstimateTokens(toolOutput);
        if (originalTokens <= options.MaxToolOutputTokens)
        {
            wasCompacted = false;
            compactedTokens = originalTokens;
            return toolOutput;
        }

        var budget = new TokenBudget(options.MaxToolOutputTokens, defaultStrategy: options.Strategy);
        if (options.SurprisalScorer is not null)
        {
            budget.SurprisalScorer = options.SurprisalScorer;
        }

        string compacted = options.Strategy switch
        {
            CompactionStrategy.EntropyPrune => budget.PruneByEntropy(toolOutput, options.MaxToolOutputTokens),
            CompactionStrategy.HeadTailTruncate => budget.TruncateHeadTail(toolOutput, options.MaxToolOutputTokens),
            _ => budget.TruncateToTokens(toolOutput, options.MaxToolOutputTokens)
        };

        compactedTokens = s_estimator.EstimateTokens(compacted);
        wasCompacted = true;
        return compacted;
    }

    /// <summary>Convenience overload returning only the compacted tool output.</summary>
    public static string Compact(string toolOutput, ToolOutputCompactionOptions? options) =>
        Compact(toolOutput, options, out _, out _, out _);
}
