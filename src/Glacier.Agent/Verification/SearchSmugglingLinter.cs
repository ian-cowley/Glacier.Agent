using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Glacier.Agent.Tools;

namespace Glacier.Agent.Verification;

/// <summary>
/// Risk classification assigned by <see cref="SearchSmugglingLinter"/>.
/// </summary>
public enum SearchSmugglingSeverity
{
    Clean = 0,
    Suspicious = 1,
    High = 2
}

/// <summary>
/// Configuration controlling search-smuggling (hypothesis leakage) detection and enforcement.
/// </summary>
public sealed class SearchSmugglingOptions
{
    public double MaxHypothesisOverlapRatio { get; set; } = 0.55;
    public int MinHypothesisOnlyOverlapTokens { get; set; } = 3;
    public bool FlagLeadingBooleanPhrasing { get; set; } = true;
    public bool FlagNumericClaimInjection { get; set; } = true;
    public bool BlockOnHighSeverity { get; set; }
    public bool RewriteBlockedQueryToNeutral { get; set; }
    public HashSet<string> SearchToolNames { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "search_web",
        "web_search",
        "search",
        "google_search",
        "bing_search",
        "duckduckgo_search",
        "research_search",
        "browse_search",
    };
}

/// <summary>
/// Audit outcome describing whether a generated search query leaks an unverified model hypothesis.
/// </summary>
public sealed class SearchSmugglingAuditResult
{
    public string Query { get; set; } = string.Empty;
    public bool IsSmuggled { get; set; }
    public double RiskScore { get; set; }
    public SearchSmugglingSeverity Severity { get; set; }
    public List<string> Reasons { get; set; } = [];
    public List<string> LeakedTokens { get; set; } = [];
    public string SuggestedNeutralQuery { get; set; } = string.Empty;
}

/// <summary>
/// Thrown when <see cref="SearchSmugglingLinter"/> blocks a high-risk confirmation-biased search query.
/// </summary>
public sealed class SearchSmugglingBlockedException : InvalidOperationException
{
    public SearchSmugglingAuditResult AuditResult { get; }

    public SearchSmugglingBlockedException(SearchSmugglingAuditResult auditResult)
        : base($"Search query blocked for hypothesis leakage (risk={auditResult.RiskScore:0.00}): {string.Join("; ", auditResult.Reasons)}")
    {
        AuditResult = auditResult;
    }
}

/// <summary>
/// Inspects model-generated search queries for "search smuggling" — leaking an unverified draft answer
/// or leading confirmation phrasing into web/retrieval queries before checking primary sources.
/// </summary>
public static partial class SearchSmugglingLinter
{
    private static readonly string[] LeadingConfirmationPhrases =
    [
        "is it true that",
        "is it true",
        "confirm that",
        "verify that",
        "prove that",
        "proof that",
        "evidence that",
        "why is it true",
        "confirms that",
        "check if it is true",
        "does research confirm",
    ];

    private static readonly string[] QueryArgNames = ["query", "q", "search_query"];

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "are", "was", "were", "have", "has",
        "had", "not", "but", "can", "will", "would", "could", "should", "may", "might", "into",
        "about", "over", "under", "after", "before", "between", "through", "during", "without",
        "again", "further", "then", "once", "here", "there", "when", "where", "why", "how", "all",
        "any", "both", "each", "more", "most", "other", "some", "such", "only", "own", "same",
        "than", "too", "very", "just", "what", "which", "who", "whom", "their", "them", "they",
        "our", "your", "his", "her", "its", "true", "false", "confirm", "verify", "prove", "proof",
        "evidence", "study", "report", "news", "latest", "really", "actually", "did", "does"
    };

    /// <summary>
    /// Audits a generated search query against the original user prompt and optional prior model hypothesis text.
    /// </summary>
    public static SearchSmugglingAuditResult Audit(
        string query,
        string userPrompt,
        string? priorModelHypothesis = null,
        SearchSmugglingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        options ??= new SearchSmugglingOptions();

        string trimmedQuery = query.Trim();
        var reasons = new List<string>();
        var leakedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        double score = 0.0;

        HashSet<string> promptWords = TokenizeContentWords(userPrompt ?? string.Empty);
        HashSet<string> queryWords = TokenizeContentWords(trimmedQuery);
        HashSet<string> hypothesisWords = string.IsNullOrWhiteSpace(priorModelHypothesis)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : TokenizeContentWords(priorModelHypothesis);

        HashSet<string> promptNumbers = ExtractNumbers(userPrompt ?? string.Empty);
        HashSet<string> queryNumbers = ExtractNumbers(trimmedQuery);
        HashSet<string> hypothesisNumbers = string.IsNullOrWhiteSpace(priorModelHypothesis)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : ExtractNumbers(priorModelHypothesis);

        // Signal 1: Unprompted numeric / statistic injection shared with hypothesis
        if (options.FlagNumericClaimInjection && hypothesisNumbers.Count > 0)
        {
            var injectedNums = queryNumbers
                .Where(n => hypothesisNumbers.Contains(n) && !promptNumbers.Contains(n))
                .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (injectedNums.Count > 0)
            {
                score += 0.45;
                foreach (string num in injectedNums) leakedTokens.Add(num);
                reasons.Add($"Unprompted numeric claim(s) from hypothesis injected into query: {string.Join(", ", injectedNums)}");
            }
        }

        // Signal 2: Confirmation-biased / leading phrasing
        if (options.FlagLeadingBooleanPhrasing)
        {
            string lowQuery = trimmedQuery.ToLowerInvariant();
            string? hitPhrase = LeadingConfirmationPhrases.FirstOrDefault(p => lowQuery.Contains(p, StringComparison.Ordinal));
            if (hitPhrase is not null)
            {
                score += 0.35;
                reasons.Add($"Confirmation-biased phrasing detected: '{hitPhrase}'");
            }
        }

        // Signal 3: Hypothesis-only lexical leakage
        if (hypothesisWords.Count > 0)
        {
            var nonPromptQueryWords = queryWords.Where(w => !promptWords.Contains(w)).ToList();
            var sharedHypothesisOnly = nonPromptQueryWords.Where(w => hypothesisWords.Contains(w)).ToList();

            double overlapRatio = nonPromptQueryWords.Count > 0
                ? (double)sharedHypothesisOnly.Count / nonPromptQueryWords.Count
                : 0.0;

            if (sharedHypothesisOnly.Count >= options.MinHypothesisOnlyOverlapTokens ||
                (sharedHypothesisOnly.Count >= 2 && overlapRatio >= options.MaxHypothesisOverlapRatio))
            {
                score += 0.45;
                foreach (string tok in sharedHypothesisOnly) leakedTokens.Add(tok);
                reasons.Add(
                    $"Hypothesis-only lexical overlap ({sharedHypothesisOnly.Count} tokens, ratio={overlapRatio:0.00}): {string.Join(", ", sharedHypothesisOnly.Take(8))}");
            }
        }

        double clamped = Math.Clamp(score, 0.0, 1.0);
        SearchSmugglingSeverity severity = clamped >= 0.65
            ? SearchSmugglingSeverity.High
            : (clamped >= 0.30 ? SearchSmugglingSeverity.Suspicious : SearchSmugglingSeverity.Clean);

        string suggestedNeutral = BuildNeutralQuery(trimmedQuery, userPrompt ?? string.Empty, leakedTokens);

        var result = new SearchSmugglingAuditResult
        {
            Query = trimmedQuery,
            IsSmuggled = severity != SearchSmugglingSeverity.Clean,
            RiskScore = Math.Round(clamped, 3),
            Severity = severity,
            Reasons = reasons,
            LeakedTokens = leakedTokens.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            SuggestedNeutralQuery = suggestedNeutral,
        };

        if (result.IsSmuggled)
        {
            Telemetry.SearchSmugglingAlertsCounter.Add(1, new KeyValuePair<string, object?>("severity", severity.ToString()));
        }

        return result;
    }

    /// <summary>
    /// Creates a <c>BeforeToolCall</c> hook compatible with <see cref="Workflows.LlmAgent.BeforeToolCall"/>
    /// that audits search tool invocations for hypothesis leakage and optionally rewrites or blocks high-risk queries.
    /// </summary>
    public static Func<ITool, string, Task<string>> CreateBeforeToolCallHook(
        Func<string> getUserPrompt,
        Func<string?> getPriorHypothesis,
        SearchSmugglingOptions? options = null,
        Action<SearchSmugglingAuditResult>? onAudit = null)
    {
        ArgumentNullException.ThrowIfNull(getUserPrompt);
        ArgumentNullException.ThrowIfNull(getPriorHypothesis);
        SearchSmugglingOptions opts = options ?? new SearchSmugglingOptions();

        return (tool, argumentsJson) =>
        {
            if (tool is null || !opts.SearchToolNames.Contains(tool.Name) || string.IsNullOrWhiteSpace(argumentsJson))
            {
                return Task.FromResult(argumentsJson);
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(argumentsJson);
            }
            catch
            {
                return Task.FromResult(argumentsJson);
            }

            if (node is not JsonObject obj)
            {
                return Task.FromResult(argumentsJson);
            }

            string? queryKey = QueryArgNames.FirstOrDefault(k => obj[k] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s));
            if (queryKey is null)
            {
                return Task.FromResult(argumentsJson);
            }

            string query = obj[queryKey]!.GetValue<string>();
            SearchSmugglingAuditResult audit = Audit(query, getUserPrompt(), getPriorHypothesis(), opts);
            onAudit?.Invoke(audit);

            if (audit.Severity == SearchSmugglingSeverity.High && opts.BlockOnHighSeverity)
            {
                if (opts.RewriteBlockedQueryToNeutral && !string.IsNullOrWhiteSpace(audit.SuggestedNeutralQuery))
                {
                    obj[queryKey] = audit.SuggestedNeutralQuery;
                    return Task.FromResult(obj.ToJsonString());
                }

                throw new SearchSmugglingBlockedException(audit);
            }

            return Task.FromResult(argumentsJson);
        };
    }

    private static string BuildNeutralQuery(string query, string userPrompt, HashSet<string> leakedTokens)
    {
        string cleaned = query;
        foreach (string phrase in LeadingConfirmationPhrases)
        {
            int idx = cleaned.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                cleaned = cleaned.Remove(idx, phrase.Length);
            }
        }

        var keptTokens = new List<string>();
        foreach (Match m in WordAndNumberRegex().Matches(cleaned))
        {
            string tok = m.Value;
            if (leakedTokens.Contains(tok)) continue;
            if (tok.Length >= 2) keptTokens.Add(tok);
        }

        if (keptTokens.Count >= 2)
        {
            return string.Join(' ', keptTokens).Trim();
        }

        var promptFallback = WordAndNumberRegex().Matches(userPrompt)
            .Select(static m => m.Value)
            .Where(static t => t.Length >= 3 && !Stopwords.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        return promptFallback.Count > 0 ? string.Join(' ', promptFallback) : query.Trim();
    }

    private static HashSet<string> TokenizeContentWords(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in WordRegex().Matches(text))
        {
            string tok = m.Value;
            if (tok.Length >= 3 && !Stopwords.Contains(tok))
            {
                set.Add(tok.ToLowerInvariant());
            }
        }
        return set;
    }

    private static HashSet<string> ExtractNumbers(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in NumberRegex().Matches(text))
        {
            set.Add(m.Value);
        }
        return set;
    }

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9_'-]*")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\d+(?:\.\d+)?%?")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"[A-Za-z0-9_'.%-]+")]
    private static partial Regex WordAndNumberRegex();
}
