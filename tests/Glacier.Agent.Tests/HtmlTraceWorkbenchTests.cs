using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Glacier.Agent.Reporting;
using Glacier.Agent.Serialization;
using Glacier.Agent.Verification;
using Glacier.Agent.Workflows;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed partial class HtmlTraceWorkbenchTests
{
    private const string DataScriptMarker = "<script id=\"glacier-workbench-data\" type=\"application/json\">";

    [Fact]
    public async Task RenderHtml_FullCompositeReport_ContainsZeroExternalCdnsAndEmbedsAllSections()
    {
        BenchSlipComparisonReport bench = await BenchSlipHarness.CompareAsync(
            "baseline",
            (_, _, _) => Task.FromResult(new BenchSlipExecutionOutcome(true, 1000, 300)),
            "checklist-first",
            (_, _, _) => Task.FromResult(new BenchSlipExecutionOutcome(true, 1100, 320)),
            [new BenchSlipTask("t1", "Audit parser"), new BenchSlipTask("t2", "Verify schema")],
            repetitions: 1);

        SearchSmugglingAuditResult smuggled = SearchSmugglingLinter.Audit(
            "confirm that Qwen 4 gained 79% accuracy",
            "How did Qwen 4 perform on coding tasks?",
            "I think Qwen 4 gained 79% accuracy.");

        var captured = new List<Activity>();
        using (var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == Telemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add
        })
        {
            ActivitySource.AddActivityListener(listener);
            using var root = Telemetry.ActivitySource.StartActivity("Lead Plan");
            root?.SetTag("agent.role", "lead");
            root?.SetTag("gen_ai.request.model", "lead-model");
            using (var child = Telemetry.ActivitySource.StartActivity("Worker Edit"))
            {
                child?.SetTag("agent.role", "worker");
            }
        }

        var report = new HtmlWorkbenchReport
        {
            Title = "Composite Workbench Test",
            Subtitle = "End-to-end offline HTML report",
            Repository = "Glacier.Agent",
            BranchOrRef = "main",
            Spans = HtmlWorkbenchSpan.FromActivities(captured),
            CodeNodes =
            [
                new HtmlWorkbenchCodeNode { Id = "n1", Name = "LeadWorkerAgent", Kind = "class", FilePath = "Workflows/LeadWorkerAgent.cs", Line = 60, Language = "csharp" },
                new HtmlWorkbenchCodeNode { Id = "n2", Name = "SearchSmugglingLinter", Kind = "class", FilePath = "Verification/SearchSmugglingLinter.cs", Line = 77, Language = "csharp" }
            ],
            CodeEdges =
            [
                new HtmlWorkbenchCodeEdge { SourceId = "n1", TargetId = "n2", Relation = "calls" }
            ],
            LeadWorkerReport = new LeadWorkerRunReport
            {
                FinalOutput = "done",
                LeadTurns = 1,
                WorkerTurns = 2,
                EscalationCount = 1,
                Escalations = [new LeadWorkerEscalationEvent { Turn = 2, Reason = "Consecutive failures", FromModel = "worker", ToModel = "lead" }]
            },
            ChecklistReport = new ChecklistFirstRunReport
            {
                ChecklistItems = ["Zero warnings", "Tests green"],
                RemediationRounds = 0,
                AllCriteriaPassed = true
            },
            BenchSlipReport = bench,
            SearchAudits = [smuggled],
            RoutingDecisions =
            [
                new HtmlWorkbenchRoutingDecision { Step = 1, Query = "audit query", SelectedAction = "SearchSmugglingLinter.Audit", Score = 0.91, Margin = 0.24, Escalated = false, LatencyUs = 12.4 }
            ],
            Notes = ["Composite test note"]
        };

        string html = HtmlTraceWorkbenchRenderer.RenderHtml(report);

        Assert.StartsWith("<!DOCTYPE html>", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(ExternalScriptOrLinkRegex(), html);
        Assert.DoesNotMatch(CssImportHttpRegex(), html);
        Assert.Contains("OTLP Span Waterfall", html, StringComparison.Ordinal);
        Assert.Contains("CodeGraph &amp; Blast Radius", html, StringComparison.Ordinal);
        Assert.Contains("Verification, BenchSlip &amp; Clavier", html, StringComparison.Ordinal);

        string json = ExtractEmbeddedJson(html);
        HtmlWorkbenchReport? roundTrip = JsonSerializer.Deserialize(json, AdkJsonContext.Default.HtmlWorkbenchReport);
        Assert.NotNull(roundTrip);
        Assert.Equal("Composite Workbench Test", roundTrip!.Title);
        Assert.Equal(2, roundTrip.CodeNodes.Count);
        Assert.Single(roundTrip.CodeEdges);
        Assert.NotNull(roundTrip.BenchSlipReport);
        Assert.NotNull(roundTrip.ChecklistReport);
        Assert.Single(roundTrip.SearchAudits);
        Assert.Single(roundTrip.RoutingDecisions);
        Assert.True(roundTrip.Spans.Count >= 2);
    }

    [Fact]
    public void RenderHtml_EscapesScriptBreakoutAndHtmlInjection()
    {
        const string breakout = "</script><script>alert(1)</script>";
        const string imgPayload = "<img src=x onerror=alert(2)>";

        var report = new HtmlWorkbenchReport
        {
            Title = $"Title {breakout} {imgPayload}",
            Spans =
            [
                new HtmlWorkbenchSpan { SpanId = "s1", Name = breakout, Category = "tool", Attributes = new Dictionary<string, string> { ["k"] = imgPayload } }
            ],
            CodeNodes =
            [
                new HtmlWorkbenchCodeNode { Id = "n1", Name = imgPayload, FilePath = breakout, Kind = "class", Language = "csharp" }
            ],
            SearchAudits =
            [
                new SearchSmugglingAuditResult { Query = breakout, SuggestedNeutralQuery = imgPayload, Severity = SearchSmugglingSeverity.High, RiskScore = 0.9, IsSmuggled = true }
            ]
        };

        string html = HtmlTraceWorkbenchRenderer.RenderHtml(report);

        Assert.DoesNotContain("</script><script>alert(1)</script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img src=x onerror=", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\\u003c/script\\u003e", html, StringComparison.OrdinalIgnoreCase);

        string json = ExtractEmbeddedJson(html);
        HtmlWorkbenchReport? roundTrip = JsonSerializer.Deserialize(json, AdkJsonContext.Default.HtmlWorkbenchReport);
        Assert.NotNull(roundTrip);
        Assert.Contains(breakout, roundTrip!.Title, StringComparison.Ordinal);
        Assert.Equal(breakout, roundTrip.Spans[0].Name);
        Assert.Equal(imgPayload, roundTrip.CodeNodes[0].Name);
        Assert.Equal(breakout, roundTrip.SearchAudits[0].Query);
    }

    [Fact]
    public void FromActivities_ComputesRelativeOffsetsAndPreservesHierarchy()
    {
        var sourceName = "Glacier.Agent.HtmlWorkbenchTest." + Guid.NewGuid().ToString("N");
        using var source = new ActivitySource(sourceName);
        var captured = new List<Activity>();

        using (var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add
        })
        {
            ActivitySource.AddActivityListener(listener);
            using var parent = source.StartActivity("ChecklistFirst Planner");
            parent?.SetTag("agent.planner_model", "neon-plan");
            using (var child = source.StartActivity("Tool Call search"))
            {
                child?.SetTag("agent.escalated", "true");
            }
        }

        List<HtmlWorkbenchSpan> spans = HtmlWorkbenchSpan.FromActivities(captured);
        Assert.Equal(2, spans.Count);
        Assert.Equal("checklist", spans[0].Category);
        Assert.Equal("neon-plan", spans[0].Model);
        Assert.Null(spans[0].ParentSpanId);
        Assert.Equal(0.0, spans[0].StartOffsetMs);

        Assert.Equal("tool", spans[1].Category);
        Assert.Equal("escalated", spans[1].Status);
        Assert.Equal(spans[0].SpanId, spans[1].ParentSpanId);
        Assert.True(spans[1].StartOffsetMs >= 0.0);
    }

    [Fact]
    public void RenderHtml_EmptyMinimalReport_RendersCleanly()
    {
        string html = HtmlTraceWorkbenchRenderer.RenderHtml(new HtmlWorkbenchReport());
        Assert.StartsWith("<!DOCTYPE html>", html, StringComparison.Ordinal);
        Assert.Contains("glacier-workbench-data", html, StringComparison.Ordinal);

        string json = ExtractEmbeddedJson(html);
        HtmlWorkbenchReport? roundTrip = JsonSerializer.Deserialize(json, AdkJsonContext.Default.HtmlWorkbenchReport);
        Assert.NotNull(roundTrip);
        Assert.Empty(roundTrip!.Spans);
        Assert.Empty(roundTrip.CodeNodes);
        Assert.Empty(roundTrip.CodeEdges);
    }

    [Fact]
    public void WriteHtmlFile_WritesUtf8WithoutBom()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "glacier_wb_test_" + Guid.NewGuid().ToString("N"));
        string outFile = Path.Combine(tempDir, "nested", "workbench.html");
        try
        {
            HtmlTraceWorkbenchRenderer.WriteHtmlFile(outFile, new HtmlWorkbenchReport { Title = "BOM Check" });
            Assert.True(File.Exists(outFile));

            byte[] bytes = File.ReadAllBytes(outFile);
            Assert.True(bytes.Length > 100);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static string ExtractEmbeddedJson(string html)
    {
        int startIdx = html.IndexOf(DataScriptMarker, StringComparison.Ordinal);
        Assert.True(startIdx >= 0, "Embedded JSON script marker not found.");
        startIdx += DataScriptMarker.Length;
        int endIdx = html.IndexOf("</script>", startIdx, StringComparison.Ordinal);
        Assert.True(endIdx > startIdx, "Closing script tag for embedded JSON not found.");
        return html[startIdx..endIdx];
    }

    [GeneratedRegex(@"<(script|link)\b[^>]*\b(src|href)\s*=\s*[""']?https?://", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalScriptOrLinkRegex();

    [GeneratedRegex(@"@import\s+(?:url\s*\()?\s*[""']?https?://", RegexOptions.IgnoreCase)]
    private static partial Regex CssImportHttpRegex();
}
