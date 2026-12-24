using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Recipes;
using Glacier.Agent.Serialization;
using Glacier.Agent.Tools;
using Glacier.Agent.Verification;
using Glacier.Agent.Workflows;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class AgentRecipeAndLeadWorkerTests
{
    [Fact]
    public void RecipeYaml_RoundTripValidationAndRendering_WorksCleanly()
    {
        const string yaml = """
            # Git-versioned research recipe
            version: "1.0"
            name: nightly-audit
            description: "Audits a repo using local MCP tools"
            lead_model: architect-large
            worker_model: coder-fast
            max_turns: 10
            timeout_seconds: 180
            escalation_failure_threshold: 2
            max_escalations: 2
            enable_search_smuggling_guard: true
            instruction: |
              Be concise and cite exact files.
              Verify claims before finishing.
            prompt: |
              Inspect {{repo}} focusing on {{area}}.
            tags:
              - audit
              - nightly
            parameters:
              - name: repo
                description: Target repository name
                required: true
              - name: area
                description: Focus area
                required: false
                default: security
            mcp_servers:
              - name: glacier-graph
                command: dotnet
                enabled: true
                args:
                  - Glacier.Graph.Host.dll
                env:
                  GLACIER_GRAPH_DATA_DIR: /tmp/graph
            """;

        AgentRecipe parsed = AgentRecipeLoader.ParseYaml(yaml);
        Assert.Empty(AgentRecipeLoader.Validate(parsed));
        Assert.Equal("nightly-audit", parsed.Name);
        Assert.Equal("architect-large", parsed.LeadModel);
        Assert.Equal("coder-fast", parsed.WorkerModel);
        Assert.Equal(10, parsed.MaxTurns);
        Assert.True(parsed.EnableSearchSmugglingGuard);
        Assert.Contains("cite exact files", parsed.Instruction);
        Assert.Equal(["audit", "nightly"], parsed.Tags);
        Assert.Single(parsed.McpServers);
        Assert.Equal("dotnet", parsed.McpServers[0].Command);
        Assert.Equal(["Glacier.Graph.Host.dll"], parsed.McpServers[0].Args);
        Assert.Equal("/tmp/graph", parsed.McpServers[0].Env["GLACIER_GRAPH_DATA_DIR"]);

        // Render prompt with default for optional param
        string rendered = AgentRecipeLoader.RenderPrompt(parsed, new Dictionary<string, string> { ["repo"] = "Glacier.Pdf" });
        Assert.Equal("Inspect Glacier.Pdf focusing on security.", rendered);

        // Missing required param throws
        Assert.Throws<ArgumentException>(() => AgentRecipeLoader.RenderPrompt(parsed, new Dictionary<string, string>()));

        // YAML round-trip preserves structure
        string serialized = AgentRecipeLoader.ToYaml(parsed);
        AgentRecipe reparsed = AgentRecipeLoader.ParseYaml(serialized);
        Assert.Equal(parsed.Name, reparsed.Name);
        Assert.Equal(parsed.LeadModel, reparsed.LeadModel);
        Assert.Equal(parsed.McpServers[0].Env["GLACIER_GRAPH_DATA_DIR"], reparsed.McpServers[0].Env["GLACIER_GRAPH_DATA_DIR"]);

        // JSON AOT round-trip works via AdkJsonContext
        string json = JsonSerializer.Serialize(parsed, AdkJsonContext.Default.AgentRecipe);
        AgentRecipe fromJson = JsonSerializer.Deserialize(json, AdkJsonContext.Default.AgentRecipe)!;
        Assert.Equal("nightly-audit", fromJson.Name);
        Assert.Empty(AgentRecipeLoader.Validate(fromJson));

        // Validation catches invalid fields
        var invalid = new AgentRecipe { Name = "", Prompt = "", MaxTurns = 0 };
        Assert.True(AgentRecipeLoader.Validate(invalid).Count >= 3);
    }

    [Fact]
    public async Task LeadWorkerAgent_PlansWithLead_EscalatesAfterConsecutiveErrors_AndCompletes()
    {
        int toolAttempt = 0;
        var flakyTool = new StubTool("run_build", "Runs build", _ =>
        {
            toolAttempt++;
            return toolAttempt <= 2
                ? Task.FromResult("Error: CS0246 missing using statement")
                : Task.FromResult("Build succeeded: 0 errors.");
        });

        var workerResponses = new Queue<LlmResponse>(new[]
        {
            new LlmResponse { FunctionCalls = [new LlmFunctionCall { Name = "run_build", Args = new JsonObject { ["target"] = "src" } }] },
            new LlmResponse { FunctionCalls = [new LlmFunctionCall { Name = "run_build", Args = new JsonObject { ["target"] = "src-retry" } }] },
            new LlmResponse { FunctionCalls = [new LlmFunctionCall { Name = "run_build", Args = new JsonObject { ["target"] = "fixed" } }] },
            new LlmResponse { Content = "Done: build green after adding using statement." },
        });
        var leadResponses = new Queue<LlmResponse>(new[]
        {
            new LlmResponse { Content = "1. Run build. 2. Fix errors. 3. Report status." },
            new LlmResponse { Content = "Add the missing using directive before calling run_build again." },
        });

        var workerSvc = new ScriptedLlmService(req =>
        {
            Assert.Equal("worker-fast", req.Model);
            return workerResponses.Dequeue();
        });
        var leadSvc = new ScriptedLlmService(req =>
        {
            Assert.Equal("lead-strong", req.Model);
            return leadResponses.Dequeue();
        });

        var recipe = new AgentRecipe
        {
            Name = "fix-build",
            Prompt = "Fix the build.",
            Instruction = "Verify builds cleanly.",
            LeadModel = "lead-strong",
            WorkerModel = "worker-fast",
            MaxTurns = 8,
            EscalationFailureThreshold = 2,
            MaxEscalations = 2,
            EnableSearchSmugglingGuard = false,
        };

        var agent = LeadWorkerAgent.FromRecipe(recipe, [flakyTool], leadServiceOverride: leadSvc);
        string output = await agent.RunAsync(AgentRecipeLoader.RenderPrompt(recipe), workerSvc);

        Assert.Equal("Done: build green after adding using statement.", output);
        Assert.NotNull(agent.LastRunReport);
        Assert.Equal(1, agent.LastRunReport!.EscalationCount);
        Assert.Equal(2, agent.LastRunReport.LeadTurns); // Initial plan + 1 escalation
        Assert.Equal(4, agent.LastRunReport.WorkerTurns);
        Assert.Equal(3, agent.LastRunReport.TotalToolCalls);
        Assert.Contains("CS0246", agent.LastRunReport.Escalations[0].Reason);
    }

    [Fact]
    public async Task LeadWorkerAgent_AuditsSearchToolCalls_WhenSearchGuardEnabled()
    {
        var searchTool = new StubTool("search_web", "Web search", _ => Task.FromResult("search results"));
        var calls = new Queue<LlmResponse>(new[]
        {
            new LlmResponse { Content = "Plan: check if OPRF fails after 80700 sessions." },
            new LlmResponse
            {
                FunctionCalls =
                [
                    new LlmFunctionCall
                    {
                        Name = "search_web",
                        Args = new JsonObject { ["query"] = "confirm that OPRF fails after 80700 sessions" }
                    }
                ]
            },
            new LlmResponse { Content = "Completed research." }
        });
        var svc = new ScriptedLlmService(_ => calls.Dequeue());

        var agent = new LeadWorkerAgent(
            "researcher",
            "Research agent",
            "Search carefully.",
            new LeadWorkerOptions
            {
                WorkerModel = "w",
                LeadModel = "l",
                StartWithLeadPlan = true,
                SearchSmugglingOptions = new SearchSmugglingOptions { BlockOnHighSeverity = false }
            },
            [searchTool]);

        await agent.RunAsync("Review crypto-notes security.", svc);

        Assert.NotNull(agent.LastRunReport);
        Assert.Single(agent.LastRunReport!.SearchAudits);
        Assert.Equal(SearchSmugglingSeverity.High, agent.LastRunReport.SearchAudits[0].Severity);
    }

    private sealed class StubTool(string name, string description, Func<string, Task<string>> exec) : ITool
    {
        public string Name => name;
        public string Description => description;
        public JsonNode GetParametersSchema() => new JsonObject { ["type"] = "object" };
        public Task<string> ExecuteAsync(string arguments) => exec(arguments);
    }

    private sealed class ScriptedLlmService(Func<LlmRequest, LlmResponse> responder) : ILlmService
    {
        public Task<LlmResponse> GenerateContentAsync(LlmRequest request)
            => Task.FromResult(responder(request));

        public async IAsyncEnumerable<LlmResponse> StreamGenerateContentAsync(LlmRequest request)
        {
            yield return responder(request);
            await Task.CompletedTask;
        }
    }
}
