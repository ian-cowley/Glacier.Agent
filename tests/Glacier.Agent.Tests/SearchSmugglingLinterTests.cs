using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Glacier.Agent.Tools;
using Glacier.Agent.Verification;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class SearchSmugglingLinterTests
{
    [Fact]
    public void Audit_CleanNeutralQuery_IsClean()
    {
        SearchSmugglingAuditResult result = SearchSmugglingLinter.Audit(
            query: "Anthropic cryptography manuscripts Lean formalization review",
            userPrompt: "Check whether Anthropic released cryptography manuscripts with Lean formalizations.",
            priorModelHypothesis: "They published 222 manuscripts and some may have weak reductions.");

        Assert.False(result.IsSmuggled);
        Assert.Equal(SearchSmugglingSeverity.Clean, result.Severity);
        Assert.Empty(result.Reasons);
    }

    [Fact]
    public void Audit_LeadingPhrasingAndInjectedNumbersAndOverlap_IsHighRisk()
    {
        SearchSmugglingAuditResult result = SearchSmugglingLinter.Audit(
            query: "confirm that OPRF sessions collapse after 80700 requests under quantum oracle",
            userPrompt: "Audit the security of the crypto-notes paper.",
            priorModelHypothesis: "I guess OPRF sessions collapse after 80700 requests under a quantum oracle.");

        Assert.True(result.IsSmuggled);
        Assert.Equal(SearchSmugglingSeverity.High, result.Severity);
        Assert.True(result.RiskScore >= 0.65);
        Assert.Contains("80700", result.LeakedTokens);
        Assert.DoesNotContain("confirm that", result.SuggestedNeutralQuery.ToLowerInvariant());
        Assert.DoesNotContain("80700", result.SuggestedNeutralQuery);
    }

    [Fact]
    public async Task BeforeToolCallHook_RewritesOrBlocksHighRiskQueries_AndIgnoresNonSearchTools()
    {
        var captured = new List<SearchSmugglingAuditResult>();
        var searchTool = new StubTool("search_web", "Web search");
        var readTool = new StubTool("read_file", "Read file");

        // Rewrite mode
        var rewriteHook = SearchSmugglingLinter.CreateBeforeToolCallHook(
            () => "Check the benchmark results for FooBar.",
            () => "I bet FooBar achieved 97% roofline speedup on custom silicon accelerator.",
            new SearchSmugglingOptions { BlockOnHighSeverity = true, RewriteBlockedQueryToNeutral = true },
            r => captured.Add(r));

        string untouched = await rewriteHook(readTool, """{"query":"confirm that FooBar 97% roofline speedup custom silicon"}""");
        Assert.Contains("97%", untouched);
        Assert.Empty(captured);

        string rewritten = await rewriteHook(searchTool, """{"query":"confirm that FooBar 97% roofline speedup custom silicon"}""");
        Assert.Single(captured);
        Assert.Equal(SearchSmugglingSeverity.High, captured[0].Severity);
        var rewrittenObj = JsonNode.Parse(rewritten)!.AsObject();
        Assert.DoesNotContain("97%", rewrittenObj["query"]!.GetValue<string>());

        // Block mode
        var blockHook = SearchSmugglingLinter.CreateBeforeToolCallHook(
            () => "Check the benchmark results for FooBar.",
            () => "I bet FooBar achieved 97% roofline speedup on custom silicon accelerator.",
            new SearchSmugglingOptions { BlockOnHighSeverity = true, RewriteBlockedQueryToNeutral = false });

        await Assert.ThrowsAsync<SearchSmugglingBlockedException>(() =>
            blockHook(searchTool, """{"query":"confirm that FooBar 97% roofline speedup custom silicon"}"""));
    }

    private sealed class StubTool(string name, string description) : ITool
    {
        public string Name => name;
        public string Description => description;
        public JsonNode GetParametersSchema() => new JsonObject { ["type"] = "object" };
        public Task<string> ExecuteAsync(string arguments) => Task.FromResult("ok");
    }
}
