using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Mcp;
using Glacier.Agent.Recipes;
using Glacier.Agent.Serialization;
using Glacier.Agent.Tools;
using Glacier.Agent.Verification;
using Glacier.Agent.Workflows;
using Xunit;

namespace Glacier.Agent.Tests;

[CollectionDefinition("Pillar23TelemetrySerial", DisableParallelization = true)]
public sealed class Pillar23TelemetrySerialCollection;

[Collection("Pillar23TelemetrySerial")]
public sealed class Pillar23BenchSlipAndOpsTests
{
    [Fact]
    public void BenchSlipSuite_StandardSuite_Has24DeterministicTasksAcross4Categories()
    {
        IReadOnlyList<BenchSlipRepoTask> suite = BenchSlipSuite.CreateStandardSuite();
        Assert.InRange(suite.Count, 20, 30);
        Assert.Equal(24, suite.Count);
        Assert.Equal(24, suite.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(6, suite.Count(t => t.Category == BenchSlipTaskCategory.BugFix));
        Assert.Equal(6, suite.Count(t => t.Category == BenchSlipTaskCategory.SymbolRename));
        Assert.Equal(6, suite.Count(t => t.Category == BenchSlipTaskCategory.BuildTriage));
        Assert.Equal(6, suite.Count(t => t.Category == BenchSlipTaskCategory.DocLookup));
        Assert.All(suite, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Prompt));
            Assert.False(string.IsNullOrWhiteSpace(t.RepoName));
            Assert.NotNull(t.SeedFiles);
            Assert.NotEmpty(t.SeedFiles!);
            Assert.NotNull(t.VerifyAsync);
        });
    }

    [Fact]
    public void BenchSlipHarness_RejectionGate_EnforcesExactPillar23Thresholds()
    {
        // Pass-rate regression always rejected.
        var (r1, msg1) = BenchSlipHarness.EvaluateRejectionGate(-0.05, 0.80, 0.50);
        Assert.True(r1);
        Assert.Contains("dropped", msg1, StringComparison.OrdinalIgnoreCase);

        // Token spend > +10% with flat pass rate and < 20% tool-call reduction -> rejected.
        var (r2, msg2) = BenchSlipHarness.EvaluateRejectionGate(0.0, 1.11, 0.15);
        Assert.True(r2);
        Assert.Contains("1.11x", msg2);

        // Exact +10% boundary with flat pass rate and 0% tool-call reduction -> allowed.
        var (r3, _) = BenchSlipHarness.EvaluateRejectionGate(0.0, 1.10, 0.0);
        Assert.False(r3);

        // Slightly over +10% -> rejected.
        var (r4, _) = BenchSlipHarness.EvaluateRejectionGate(0.0, 1.101, 0.199);
        Assert.True(r4);

        // Token spend > +10% WITH pass-rate gain -> NOT rejected.
        var (r5, _) = BenchSlipHarness.EvaluateRejectionGate(0.04, 1.22, 0.0);
        Assert.False(r5);

        // Token spend > +10% WITH >= 20% tool-call reduction -> NOT rejected.
        var (r6, _) = BenchSlipHarness.EvaluateRejectionGate(0.0, 1.15, 0.20);
        Assert.False(r6);

        // Token spend +9% flat -> NOT rejected.
        var (r7, _) = BenchSlipHarness.EvaluateRejectionGate(0.0, 1.09, 0.0);
        Assert.False(r7);
    }

    [Fact]
    public async Task BenchSlipHarness_CompareSuiteInIsolatedGitWorktrees_EmitsJsonlAndRejectsBloat()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glacier_p23_bs_{Guid.NewGuid():N}");
        string repoDir = Path.Combine(tempRoot, "fixture-repo");
        string wtRoot = Path.Combine(tempRoot, "worktrees");
        string jsonlPath = Path.Combine(tempRoot, "results.jsonl");

        try
        {
            await BenchSlipSuite.CreateFixtureGitRepoAsync(repoDir);
            IReadOnlyList<BenchSlipRepoTask> allTasks = BenchSlipSuite.CreateStandardSuite();
            // Run full 24-task suite across isolated Git worktrees: Variant A baseline vs bloated Variant B.
            BenchSlipComparisonReport bloatReport = await BenchSlipHarness.CompareSuiteAsync(
                "baseline-lean",
                async (ctx, ct) =>
                {
                    await ApplyReferenceSolutionAsync(ctx.WorktreePath, ctx.Task, ct);
                    return new BenchSlipExecutionOutcome(true, 400, 100, ToolCalls: 10, WallClockSeconds: 1.25);
                },
                "candidate-bloated-mcp",
                async (ctx, ct) =>
                {
                    await ApplyReferenceSolutionAsync(ctx.WorktreePath, ctx.Task, ct);
                    return new BenchSlipExecutionOutcome(true, 500, 120, ToolCalls: 9, WallClockSeconds: 1.40);
                },
                allTasks,
                new BenchSlipSuiteOptions
                {
                    SourceRepoPath = repoDir,
                    WorktreeRootPath = wtRoot,
                    JsonlOutputPath = jsonlPath,
                    Repetitions = 1,
                });

            Assert.Equal(1.0, bloatReport.Baseline.PassRate);
            Assert.Equal(1.0, bloatReport.Candidate.PassRate);
            Assert.Equal(1.24, bloatReport.TokenOverheadRatio);
            Assert.Equal(0.10, bloatReport.ToolCallReductionRatio);
            Assert.True(bloatReport.Rejected);
            Assert.Equal(BenchSlipVerdict.PruneBloat, bloatReport.Verdict);
            Assert.Equal(48, bloatReport.Samples.Count);
            Assert.Equal(240, bloatReport.Baseline.TotalToolCalls);
            Assert.Equal(216, bloatReport.Candidate.TotalToolCalls);
            Assert.True(bloatReport.Baseline.TotalWallClockSeconds > 0);
            Assert.True(File.Exists(jsonlPath));

            string[] jsonlLines = await File.ReadAllLinesAsync(jsonlPath);
            Assert.Equal(49, jsonlLines.Length); // 48 sample lines + 1 summary line
            for (int i = 0; i < 48; i++)
            {
                BenchSlipJsonlRecord rec = JsonSerializer.Deserialize(jsonlLines[i], AdkJsonContext.Default.BenchSlipJsonlRecord)!;
                Assert.Equal("sample", rec.RecordType);
                Assert.NotNull(rec.TotalTokens);
                Assert.NotNull(rec.ToolCalls);
                Assert.NotNull(rec.WallClockSeconds);
                Assert.True(rec.Passed);
            }
            BenchSlipJsonlRecord summaryRec = JsonSerializer.Deserialize(jsonlLines[^1], AdkJsonContext.Default.BenchSlipJsonlRecord)!;
            Assert.Equal("summary", summaryRec.RecordType);
            Assert.True(summaryRec.Rejected);
            Assert.Equal("PruneBloat", summaryRec.Verdict);

            // Cleanly verify no worktree dirs remain.
            if (Directory.Exists(wtRoot))
            {
                Assert.Empty(Directory.GetDirectories(wtRoot));
            }

            // Now verify Variant C (1.15x tokens, 0% pass gain, 50% tool-call reduction) is ADOPTED.
            IReadOnlyList<BenchSlipRepoTask> subset = allTasks.Take(4).ToList();
            BenchSlipComparisonReport adopted = await BenchSlipHarness.CompareSuiteAsync(
                "baseline-lean",
                async (ctx, ct) =>
                {
                    await ApplyReferenceSolutionAsync(ctx.WorktreePath, ctx.Task, ct);
                    return new BenchSlipExecutionOutcome(true, 400, 100, ToolCalls: 10);
                },
                "candidate-graph-mcp",
                async (ctx, ct) =>
                {
                    await ApplyReferenceSolutionAsync(ctx.WorktreePath, ctx.Task, ct);
                    return new BenchSlipExecutionOutcome(true, 460, 115, ToolCalls: 5);
                },
                subset,
                new BenchSlipSuiteOptions { SourceRepoPath = repoDir, WorktreeRootPath = wtRoot, Repetitions = 1 });

            Assert.False(adopted.Rejected);
            Assert.Equal(BenchSlipVerdict.AdoptCandidate, adopted.Verdict);
            Assert.Equal(0.50, adopted.ToolCallReductionRatio);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void AgentRecipeLoader_ParsesValidatesAndRoundTripsEscalationFields()
    {
        const string yaml = """
            version: "1.0"
            name: build-triage-worker
            worker_model: gpt-oss-20b
            lead_model: muse-glimmer-30b
            max_turns: 8
            max_consecutive_tool_failures: 3
            max_build_retries: 1
            schema_validation_fail: true
            prompt: Fix failing build in {{repo}}.
            """;

        AgentRecipe parsed = AgentRecipeLoader.ParseYaml(yaml);
        Assert.Empty(AgentRecipeLoader.Validate(parsed));
        Assert.Equal("gpt-oss-20b", parsed.WorkerModel);
        Assert.Equal("muse-glimmer-30b", parsed.LeadModel);
        Assert.Equal(3, parsed.MaxConsecutiveToolFailures);
        Assert.Equal(1, parsed.MaxBuildRetries);
        Assert.True(parsed.SchemaValidationFail);

        string roundTripYaml = AgentRecipeLoader.ToYaml(parsed);
        AgentRecipe reparsed = AgentRecipeLoader.ParseYaml(roundTripYaml);
        Assert.Equal(3, reparsed.MaxConsecutiveToolFailures);
        Assert.Equal(1, reparsed.MaxBuildRetries);
        Assert.True(reparsed.SchemaValidationFail);

        string json = JsonSerializer.Serialize(parsed, AdkJsonContext.Default.AgentRecipe);
        AgentRecipe fromJson = JsonSerializer.Deserialize(json, AdkJsonContext.Default.AgentRecipe)!;
        Assert.Equal(3, fromJson.MaxConsecutiveToolFailures);
        Assert.Equal(1, fromJson.MaxBuildRetries);
        Assert.True(fromJson.SchemaValidationFail);

        var bad = new AgentRecipe
        {
            Name = "bad",
            Prompt = "do work",
            MaxConsecutiveToolFailures = 0,
            MaxBuildRetries = -1,
        };
        List<string> errs = AgentRecipeLoader.Validate(bad);
        Assert.Contains(errs, e => e.Contains("max_consecutive_tool_failures"));
        Assert.Contains(errs, e => e.Contains("max_build_retries"));
    }

    [Fact]
    public async Task LeadWorkerAgent_ForcedBuildAndSchemaFailures_EscalateInOneTurnWithDiffAndLogs()
    {
        const string fakeDiff = "diff --git a/Foo.cs b/Foo.cs\n--- a/Foo.cs\n+++ b/Foo.cs\n@@ -1 +1 @@\n-var x = 1\n+var x = 1;";
        int buildCalls = 0;
        var buildTool = new StubTool("dotnet_build", "Runs dotnet build", _ =>
        {
            buildCalls++;
            return Task.FromResult(buildCalls == 1
                ? "Build FAILED.\nFoo.cs(1,10): error CS1002: ; expected"
                : "Build succeeded.");
        });

        string? leadSeenPrompt = null;
        var leadQueue = new Queue<LlmResponse>(
        [
            new LlmResponse { Content = "1. Run dotnet_build." },
            new LlmResponse { Content = "Add missing semicolon in Foo.cs line 1." }
        ]);
        var workerQueue = new Queue<LlmResponse>(
        [
            new LlmResponse { FunctionCalls = [new LlmFunctionCall { Name = "dotnet_build", Args = new JsonObject() }] },
            new LlmResponse { FunctionCalls = [new LlmFunctionCall { Name = "dotnet_build", Args = new JsonObject() }] },
            new LlmResponse { Content = "Fixed build." }
        ]);

        var recipe = new AgentRecipe
        {
            Name = "build-esc",
            Prompt = "Fix build.",
            WorkerModel = "gpt-oss-20b",
            LeadModel = "muse-glimmer-30b",
            MaxTurns = 6,
            MaxConsecutiveToolFailures = 5, // must NOT trigger on count 1
            MaxBuildRetries = 1,            // MUST trigger on first build failure in 1 turn
            SchemaValidationFail = true,
        };

        var leadSvc = new ScriptedLlmService(req =>
        {
            if (leadQueue.Count == 1)
            {
                leadSeenPrompt = req.Contents.LastOrDefault()?.Parts.FirstOrDefault()?.Text;
            }
            return leadQueue.Dequeue();
        });
        var workerSvc = new ScriptedLlmService(_ => workerQueue.Dequeue());

        var agent = LeadWorkerAgent.FromRecipe(
            recipe,
            [buildTool],
            leadServiceOverride: leadSvc,
            diffProvider: _ => Task.FromResult(fakeDiff));

        string result = await agent.RunAsync("Fix build.", workerSvc);
        Assert.Equal("Fixed build.", result);
        Assert.NotNull(agent.LastRunReport);
        Assert.Equal(1, agent.LastRunReport!.EscalationCount);
        LeadWorkerEscalationEvent esc = Assert.Single(agent.LastRunReport.Escalations);
        Assert.Equal(1, esc.Turn);
        Assert.Equal("build_failure", esc.FailureKind);
        Assert.Equal(fakeDiff, esc.StructuredDiff);
        Assert.Contains(esc.FailureLogs, l => l.Contains("CS1002"));
        Assert.NotNull(leadSeenPrompt);
        Assert.Contains("[Structured Diff]", leadSeenPrompt);
        Assert.Contains("diff --git a/Foo.cs b/Foo.cs", leadSeenPrompt);
        Assert.Contains("[Failure Logs]", leadSeenPrompt);
        Assert.Contains("CS1002", leadSeenPrompt);

        // Schema validation failure also escalates in 1 turn when schema_validation_fail: true.
        var schemaWorkerQueue = new Queue<LlmResponse>(
        [
            new LlmResponse
            {
                FunctionCalls =
                [
                    new LlmFunctionCall { Name = "dotnet_build", Args = new JsonObject { ["error"] = "missing required 'project'" } }
                ]
            },
            new LlmResponse { Content = "Recovered after schema escalation." }
        ]);
        var schemaLeadQueue = new Queue<LlmResponse>(
        [
            new LlmResponse { Content = "Plan." },
            new LlmResponse { Content = "Pass project parameter." }
        ]);
        var schemaAgent = LeadWorkerAgent.FromRecipe(
            new AgentRecipe
            {
                Name = "schema-esc",
                Prompt = "Run build.",
                WorkerModel = "gpt-oss-20b",
                LeadModel = "muse-glimmer-30b",
                MaxConsecutiveToolFailures = 5,
                SchemaValidationFail = true,
            },
            [buildTool],
            leadServiceOverride: new ScriptedLlmService(_ => schemaLeadQueue.Dequeue()));

        string schemaOut = await schemaAgent.RunAsync("Run build.", new ScriptedLlmService(_ => schemaWorkerQueue.Dequeue()));
        Assert.Equal("Recovered after schema escalation.", schemaOut);
        LeadWorkerEscalationEvent schemaEsc = Assert.Single(schemaAgent.LastRunReport!.Escalations);
        Assert.Equal(1, schemaEsc.Turn);
        Assert.Equal("schema_validation", schemaEsc.FailureKind);
    }

    [Fact]
    public async Task OtlpHttpTraceExporter_LocalListener_EmitsCorrelatedSpansEndToEnd()
    {
        int port = GetFreeTcpPort();
        string baseUrl = $"http://127.0.0.1:{port}";
        string? receivedPath = null;
        string? receivedContentType = null;
        string? receivedBody = null;

        using var listener = new HttpListener();
        listener.Prefixes.Add($"{baseUrl}/");
        listener.Start();

        var listenTask = Task.Run(async () =>
        {
            HttpListenerContext ctx = await listener.GetContextAsync();
            receivedPath = ctx.Request.Url?.AbsolutePath;
            receivedContentType = ctx.Request.ContentType;
            using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            {
                receivedBody = await sr.ReadToEndAsync();
            }
            ctx.Response.StatusCode = 200;
            ctx.Response.Close();
        });

        string? prevEnv = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", baseUrl);
            using OtlpHttpTraceExporter? exporter = OtlpHttpTraceExporter.CreateFromEnvironment(
                new OtlpTraceExporterOptions { ServiceName = "p23-e2e-test" });
            Assert.NotNull(exporter);
            Assert.Equal(new Uri($"{baseUrl}/v1/traces"), exporter!.TracesEndpoint);

            // Real in-memory MCP server + client so mcp.call span executes end-to-end.
            var (clientTransport, serverTransport) = InMemoryMcpTransport.CreateConnectedPair();
            await using var mcpServer = new McpServer(serverTransport, "p23-mcp-server", "1.0.0");
            var checkTool = new Glacier.Agent.Mcp.McpTool("build_check", "Runs build check", new { type = "object" });
            mcpServer.RegisterTool(checkTool, (_, _) => ValueTask.FromResult(McpToolCallResult.Success("Build FAILED: error CS0246 missing using")));
            mcpServer.Start();
            await using var mcpClient = new McpClient(clientTransport);
            mcpClient.Start();
            await mcpClient.InitializeAsync();
            var mcpToolAdapter = new McpBuildToolBridge(mcpClient, "build_check");

            var workerQueue = new Queue<LlmResponse>(
            [
                new LlmResponse
                {
                    FunctionCalls = [new LlmFunctionCall { Name = "build_check", Args = new JsonObject() }],
                    Usage = new LlmUsage { PromptTokens = 120, CompletionTokens = 30 }
                },
                new LlmResponse
                {
                    Content = "Escalated and resolved.",
                    Usage = new LlmUsage { PromptTokens = 90, CompletionTokens = 20 }
                }
            ]);
            var leadQueue = new Queue<LlmResponse>(
            [
                new LlmResponse { Content = "1. Check build.", Usage = new LlmUsage { PromptTokens = 40, CompletionTokens = 10 } },
                new LlmResponse { Content = "Add missing using directive.", Usage = new LlmUsage { PromptTokens = 150, CompletionTokens = 25 } }
            ]);

            var agent = LeadWorkerAgent.FromRecipe(
                new AgentRecipe
                {
                    Name = "otlp-e2e",
                    Prompt = "Check build.",
                    WorkerModel = "gpt-oss-20b",
                    LeadModel = "muse-glimmer-30b",
                    MaxBuildRetries = 1,
                },
                [mcpToolAdapter],
                leadServiceOverride: new ScriptedLlmService(_ => leadQueue.Dequeue()),
                diffProvider: _ => Task.FromResult("diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-a\n+b"));

            string outText = await agent.RunAsync("Check build.", new ScriptedLlmService(_ => workerQueue.Dequeue()));
            Assert.Equal("Escalated and resolved.", outText);

            int sent = await exporter.FlushAsync();
            Assert.True(sent >= 5);
            await listenTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("/v1/traces", receivedPath);
            Assert.StartsWith("application/json", receivedContentType, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(receivedBody);

            using JsonDocument doc = JsonDocument.Parse(receivedBody!);
            JsonElement spansElem = doc.RootElement
                .GetProperty("resourceSpans")[0]
                .GetProperty("scopeSpans")[0]
                .GetProperty("spans");

            var spans = spansElem.EnumerateArray().Select(s => (
                Name: s.GetProperty("name").GetString()!,
                TraceId: s.GetProperty("traceId").GetString()!,
                SpanId: s.GetProperty("spanId").GetString()!,
                ParentSpanId: s.TryGetProperty("parentSpanId", out var ps) ? ps.GetString() : null,
                Attrs: s.GetProperty("attributes").EnumerateArray().ToDictionary(
                    a => a.GetProperty("key").GetString()!,
                    a => a.GetProperty("value").ToString())
            )).ToList();

            var spanIds = spans.Select(s => s.SpanId).ToHashSet(StringComparer.Ordinal);
            string traceId = spans[0].TraceId;
            Assert.Equal(32, traceId.Length);
            Assert.All(spans, s => Assert.Equal(traceId, s.TraceId));

            Assert.Contains(spans, s => s.Name == "agent.turn");
            Assert.Contains(spans, s => s.Name == "llm.request");
            Assert.Contains(spans, s => s.Name == "mcp.call");
            Assert.Contains(spans, s => s.Name == "escalation.triggered");

            foreach (string childName in new[] { "llm.request", "mcp.call", "escalation.triggered" })
            {
                var child = spans.First(s => s.Name == childName);
                Assert.NotNull(child.ParentSpanId);
                Assert.Contains(child.ParentSpanId!, spanIds);
            }

            var escSpan = spans.First(s => s.Name == "escalation.triggered");
            Assert.Contains("build_failure", escSpan.Attrs["escalation.failure_kind"]);
            Assert.Contains("true", escSpan.Attrs["escalation.has_diff"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", prevEnv);
            try { listener.Stop(); } catch { }
        }
    }

    [Fact]
    public void OtlpHttpTraceExporter_WhenEnvUnset_ReturnsNullAndActivitySourceIsZeroAllocation()
    {
        string? prevEnv = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", null);
            Assert.Null(OtlpHttpTraceExporter.CreateFromEnvironment());
            Assert.False(Telemetry.ActivitySource.HasListeners());

            // Warmup JIT
            using (Activity? a = Telemetry.ActivitySource.StartActivity("agent.turn"))
            {
                Assert.Null(a);
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                using Activity? t = Telemetry.ActivitySource.StartActivity("agent.turn");
                using Activity? l = Telemetry.ActivitySource.StartActivity("llm.request", ActivityKind.Client);
                using Activity? m = Telemetry.ActivitySource.StartActivity("mcp.call", ActivityKind.Client);
                using Activity? e = Telemetry.ActivitySource.StartActivity("escalation.triggered");
                if (t is { IsAllDataRequested: true }) t.SetTag("agent.turn", i);
                if (l is { IsAllDataRequested: true }) l.SetTag("llm.model", "worker");
                if (m is { IsAllDataRequested: true }) m.SetTag("mcp.tool", "build");
                if (e is { IsAllDataRequested: true }) e.SetTag("escalation.turn", i);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", prevEnv);
        }
    }

    private static async Task ApplyReferenceSolutionAsync(string wtPath, BenchSlipRepoTask task, CancellationToken ct)
    {
        if (task.Category == BenchSlipTaskCategory.DocLookup)
        {
            await File.WriteAllTextAsync(Path.Combine(wtPath, "answer.txt"), task.ExpectedAnswerSubstring ?? "ok", Encoding.UTF8, ct);
            return;
        }

        if (task.Category == BenchSlipTaskCategory.SymbolRename && task.SeedFiles is not null)
        {
            // Apply exact rename across both files.
            var files = task.SeedFiles.Keys.ToList();
            string contentA = await File.ReadAllTextAsync(Path.Combine(wtPath, files[0].Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8, ct);
            string oldSym = contentA.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
            string newSym = task.ExpectedAnswerSubstring!;
            foreach (string rel in files)
            {
                string full = Path.Combine(wtPath, rel.Replace('/', Path.DirectorySeparatorChar));
                string txt = await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
                await File.WriteAllTextAsync(full, txt.Replace(oldSym, newSym, StringComparison.Ordinal), Encoding.UTF8, ct);
            }
            return;
        }

        if (task.SeedFiles is not null)
        {
            string rel = task.SeedFiles.Keys.First();
            string full = Path.Combine(wtPath, rel.Replace('/', Path.DirectorySeparatorChar));
            string txt = await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
            await File.WriteAllTextAsync(full, txt + "\n// " + task.ExpectedAnswerSubstring, Encoding.UTF8, ct);
        }
    }

    private static int GetFreeTcpPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private sealed class StubTool(string name, string description, Func<string, Task<string>> exec) : ITool
    {
        public string Name => name;
        public string Description => description;
        public JsonNode GetParametersSchema() => new JsonObject { ["type"] = "object" };
        public Task<string> ExecuteAsync(string arguments) => exec(arguments);
    }

    private sealed class McpBuildToolBridge(McpClient client, string name) : ITool
    {
        public string Name => name;
        public string Description => "mcp bridge";
        public JsonNode GetParametersSchema() => new JsonObject { ["type"] = "object" };
        public async Task<string> ExecuteAsync(string arguments)
        {
            McpToolCallResult res = await client.CallToolAsync(name, arguments);
            return res.Content.Count > 0 ? (res.Content[0].Text ?? string.Empty) : string.Empty;
        }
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
