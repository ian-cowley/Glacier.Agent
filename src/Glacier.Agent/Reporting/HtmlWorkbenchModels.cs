using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Glacier.Agent.Verification;
using Glacier.Agent.Workflows;

namespace Glacier.Agent.Reporting;

/// <summary>
/// Serializable trace span captured for rendering inside the offline HTML workbench waterfall.
/// </summary>
public sealed class HtmlWorkbenchSpan
{
    public string SpanId { get; set; } = string.Empty;
    public string? ParentSpanId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "general";
    public string? Model { get; set; }
    public double StartOffsetMs { get; set; }
    public double DurationMs { get; set; }
    public string Status { get; set; } = "ok";
    public Dictionary<string, string> Attributes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Converts completed <see cref="Activity"/> spans into sorted workbench spans with relative millisecond offsets.
    /// </summary>
    public static List<HtmlWorkbenchSpan> FromActivities(IEnumerable<Activity> activities)
    {
        ArgumentNullException.ThrowIfNull(activities);

        var ordered = activities
            .Where(static a => a is not null)
            .OrderBy(static a => a.StartTimeUtc)
            .ThenBy(static a => a.SpanId.ToHexString(), StringComparer.Ordinal)
            .ToList();

        if (ordered.Count == 0)
        {
            return [];
        }

        DateTime originUtc = ordered[0].StartTimeUtc;
        var result = new List<HtmlWorkbenchSpan>(ordered.Count);

        foreach (Activity activity in ordered)
        {
            var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
            {
                if (tag.Key is not { Length: > 0 })
                {
                    continue;
                }

                string val = tag.Value switch
                {
                    null => string.Empty,
                    IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
                    _ => tag.Value.ToString() ?? string.Empty
                };
                attrs[tag.Key] = val;
            }

            string? parentSpanId = activity.ParentSpanId == default
                ? null
                : activity.ParentSpanId.ToHexString();

            string? model = attrs.TryGetValue("gen_ai.request.model", out string? genModel) && genModel.Length > 0
                ? genModel
                : attrs.TryGetValue("agent.planner_model", out string? plannerModel) && plannerModel.Length > 0
                    ? plannerModel
                    : attrs.TryGetValue("model", out string? m) && m.Length > 0
                        ? m
                        : null;

            string status = InferStatus(activity, attrs);
            string category = InferCategory(activity.DisplayName, attrs);
            double startOffset = Math.Max(0.0, (activity.StartTimeUtc - originUtc).TotalMilliseconds);
            double duration = Math.Max(0.0, activity.Duration.TotalMilliseconds);

            result.Add(new HtmlWorkbenchSpan
            {
                SpanId = activity.SpanId.ToHexString(),
                ParentSpanId = parentSpanId,
                Name = string.IsNullOrWhiteSpace(activity.DisplayName) ? activity.OperationName : activity.DisplayName,
                Category = category,
                Model = model,
                StartOffsetMs = Math.Round(startOffset, 3),
                DurationMs = Math.Round(duration, 3),
                Status = status,
                Attributes = attrs
            });
        }

        return result;
    }

    private static string InferStatus(Activity activity, Dictionary<string, string> attrs)
    {
        if (attrs.TryGetValue("glacier.status", out string? customStatus) && customStatus.Length > 0)
        {
            string norm = customStatus.Trim().ToLowerInvariant();
            if (norm is "ok" or "error" or "escalated")
            {
                return norm;
            }
        }

        if (activity.Status == ActivityStatusCode.Error)
        {
            return "error";
        }

        if (attrs.TryGetValue("agent.escalated", out string? esc) &&
            string.Equals(esc, "true", StringComparison.OrdinalIgnoreCase))
        {
            return "escalated";
        }

        return "ok";
    }

    private static string InferCategory(string? displayName, Dictionary<string, string> attrs)
    {
        if (attrs.TryGetValue("glacier.category", out string? cat) && cat.Length > 0)
        {
            return cat.Trim().ToLowerInvariant();
        }

        if (attrs.TryGetValue("agent.role", out string? role) && role.Length > 0)
        {
            string normRole = role.Trim().ToLowerInvariant();
            if (normRole.Contains("lead", StringComparison.Ordinal)) return "lead";
            if (normRole.Contains("worker", StringComparison.Ordinal)) return "worker";
            if (normRole.Contains("checklist", StringComparison.Ordinal)) return "checklist";
            if (normRole.Contains("clavier", StringComparison.Ordinal)) return "clavier";
            if (normRole.Contains("verif", StringComparison.Ordinal)) return "verification";
        }

        string name = displayName ?? string.Empty;
        if (name.Contains("Escalation", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Escalate", StringComparison.OrdinalIgnoreCase))
        {
            return "escalation";
        }
        if (name.Contains("ChecklistFirst", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Checklist", StringComparison.OrdinalIgnoreCase))
        {
            return "checklist";
        }
        if (name.Contains("Clavier", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Contrastive", StringComparison.OrdinalIgnoreCase))
        {
            return "clavier";
        }
        if (name.Contains("Lead", StringComparison.OrdinalIgnoreCase))
        {
            return "lead";
        }
        if (name.Contains("Worker", StringComparison.OrdinalIgnoreCase))
        {
            return "worker";
        }
        if (name.Contains("Tool", StringComparison.OrdinalIgnoreCase))
        {
            return "tool";
        }
        if (name.Contains("Verify", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Verification", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Audit", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("BenchSlip", StringComparison.OrdinalIgnoreCase))
        {
            return "verification";
        }

        return "general";
    }
}

/// <summary>
/// Symbol or file node rendered in the interactive SVG CodeGraph explorer.
/// </summary>
public sealed class HtmlWorkbenchCodeNode
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "class";
    public string FilePath { get; set; } = string.Empty;
    public int Line { get; set; }
    public string Language { get; set; } = "csharp";
    public string? Summary { get; set; }
}

/// <summary>
/// Directed dependency edge connecting two <see cref="HtmlWorkbenchCodeNode"/> entries.
/// </summary>
public sealed class HtmlWorkbenchCodeEdge
{
    public string SourceId { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string Relation { get; set; } = "calls";
}

/// <summary>
/// Dual-encoder action routing step (e.g. from <c>Glacier.Clavier.ContrastiveActionBank</c>).
/// </summary>
public sealed class HtmlWorkbenchRoutingDecision
{
    public int Step { get; set; }
    public string Query { get; set; } = string.Empty;
    public string SelectedAction { get; set; } = string.Empty;
    public double Score { get; set; }
    public double Margin { get; set; }
    public bool Escalated { get; set; }
    public double LatencyUs { get; set; }
}

/// <summary>
/// Self-contained report payload embedded into an offline interactive HTML workbench document.
/// </summary>
public sealed class HtmlWorkbenchReport
{
    public string Title { get; set; } = "Glacier Live Trace & CodeGraph Workbench";
    public string Subtitle { get; set; } = "Offline OTLP trace waterfall, SVG blast-radius explorer, and verification audit.";
    public string GeneratedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    public string Repository { get; set; } = string.Empty;
    public string BranchOrRef { get; set; } = string.Empty;
    public List<HtmlWorkbenchSpan> Spans { get; set; } = [];
    public List<HtmlWorkbenchCodeNode> CodeNodes { get; set; } = [];
    public List<HtmlWorkbenchCodeEdge> CodeEdges { get; set; } = [];
    public LeadWorkerRunReport? LeadWorkerReport { get; set; }
    public ChecklistFirstRunReport? ChecklistReport { get; set; }
    public BenchSlipComparisonReport? BenchSlipReport { get; set; }
    public List<SearchSmugglingAuditResult> SearchAudits { get; set; } = [];
    public List<HtmlWorkbenchRoutingDecision> RoutingDecisions { get; set; } = [];
    public List<string> Notes { get; set; } = [];
}
