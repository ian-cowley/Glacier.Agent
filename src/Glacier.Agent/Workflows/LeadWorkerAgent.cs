using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Recipes;
using Glacier.Agent.Tools;
using Glacier.Agent.Verification;

namespace Glacier.Agent.Workflows;

/// <summary>
/// Configuration controlling Lead/Worker execution and automatic escalation in <see cref="LeadWorkerAgent"/>.
/// </summary>
public sealed class LeadWorkerOptions
{
    public required string WorkerModel { get; set; }
    public required string LeadModel { get; set; }
    public bool StartWithLeadPlan { get; set; } = true;
    public int ConsecutiveErrorsToEscalate { get; set; } = 2;
    public int? MaxConsecutiveToolFailures { get; set; }
    public int MaxBuildRetries { get; set; }
    public bool EscalateOnSchemaValidationFail { get; set; }
    public int MaxEscalations { get; set; } = 3;
    public int MaxTotalTurns { get; set; } = 12;
    public int MaxIdenticalToolCalls { get; set; } = 2;
    public Func<CancellationToken, Task<string>>? DiffProvider { get; set; }
    public SearchSmugglingOptions? SearchSmugglingOptions { get; set; }
}

/// <summary>
/// Records a single automatic escalation from the worker model to the lead planner model.
/// </summary>
public sealed class LeadWorkerEscalationEvent
{
    public int Turn { get; set; }
    public string FailureKind { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string FromModel { get; set; } = string.Empty;
    public string ToModel { get; set; } = string.Empty;
    public string? StructuredDiff { get; set; }
    public List<string> FailureLogs { get; set; } = [];
}

/// <summary>
/// Execution telemetry emitted after each <see cref="LeadWorkerAgent.RunAsync"/> call.
/// </summary>
public sealed class LeadWorkerRunReport
{
    public string FinalOutput { get; set; } = string.Empty;
    public int WorkerTurns { get; set; }
    public int LeadTurns { get; set; }
    public int EscalationCount { get; set; }
    public int TotalToolCalls { get; set; }
    public List<LeadWorkerEscalationEvent> Escalations { get; set; } = [];
    public List<SearchSmugglingAuditResult> SearchAudits { get; set; } = [];
}

/// <summary>
/// Goose-inspired Lead/Worker agent topology: a strong Lead model drafts the initial plan and
/// automatically takes over to re-plan whenever the fast Worker hits consecutive tool failures
/// or repeated identical tool loops.
/// </summary>
public sealed class LeadWorkerAgent : IAgent
{
    private readonly LeadWorkerOptions _options;
    private readonly ILlmService? _leadServiceOverride;

    public string Name { get; }
    public string Description { get; }
    public string Instruction { get; }
    public List<ITool> Tools { get; }
    public List<LlmContent> History { get; } = [];
    public LeadWorkerRunReport? LastRunReport { get; private set; }

    public LeadWorkerAgent(
        string name,
        string description,
        string instruction,
        LeadWorkerOptions options,
        List<ITool>? tools = null,
        ILlmService? leadServiceOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.WorkerModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.LeadModel);
        if (options.ConsecutiveErrorsToEscalate <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "ConsecutiveErrorsToEscalate must be positive.");
        if (options.MaxConsecutiveToolFailures is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConsecutiveToolFailures must be positive.");
        if (options.MaxBuildRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBuildRetries cannot be negative.");
        if (options.MaxEscalations < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxEscalations cannot be negative.");
        if (options.MaxTotalTurns <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTotalTurns must be positive.");

        Name = name;
        Description = description ?? string.Empty;
        Instruction = instruction ?? string.Empty;
        _options = options;
        Tools = tools ?? [];
        _leadServiceOverride = leadServiceOverride;
    }

    /// <summary>
    /// Constructs a <see cref="LeadWorkerAgent"/> directly from a declarative <see cref="AgentRecipe"/>.
    /// </summary>
    public static LeadWorkerAgent FromRecipe(
        AgentRecipe recipe,
        List<ITool>? tools = null,
        ILlmService? leadServiceOverride = null,
        Func<CancellationToken, Task<string>>? diffProvider = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        List<string> issues = AgentRecipeLoader.Validate(recipe);
        if (issues.Count > 0)
            throw new ArgumentException($"Invalid recipe '{recipe.Name}': {string.Join("; ", issues)}", nameof(recipe));

        string worker = !string.IsNullOrWhiteSpace(recipe.WorkerModel)
            ? recipe.WorkerModel
            : (!string.IsNullOrWhiteSpace(recipe.Model) ? recipe.Model : "worker-default");
        string lead = !string.IsNullOrWhiteSpace(recipe.LeadModel)
            ? recipe.LeadModel
            : (!string.IsNullOrWhiteSpace(recipe.Model) ? recipe.Model : worker);

        int effectiveConsecutiveThreshold = recipe.MaxConsecutiveToolFailures ?? recipe.EscalationFailureThreshold;

        var options = new LeadWorkerOptions
        {
            WorkerModel = worker,
            LeadModel = lead,
            MaxTotalTurns = recipe.MaxTurns,
            ConsecutiveErrorsToEscalate = effectiveConsecutiveThreshold,
            MaxConsecutiveToolFailures = recipe.MaxConsecutiveToolFailures,
            MaxBuildRetries = recipe.MaxBuildRetries ?? 0,
            EscalateOnSchemaValidationFail = recipe.SchemaValidationFail ?? false,
            MaxEscalations = recipe.MaxEscalations,
            DiffProvider = diffProvider,
            SearchSmugglingOptions = recipe.EnableSearchSmugglingGuard
                ? new SearchSmugglingOptions()
                : null,
        };

        Telemetry.RecipeRunsCounter.Add(1, new KeyValuePair<string, object?>("recipe", recipe.Name));
        return new LeadWorkerAgent(recipe.Name, recipe.Description, recipe.Instruction, options, tools, leadServiceOverride);
    }

    public async Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(llmService);
        ILlmService leadService = _leadServiceOverride ?? llmService;

        using var activity = Telemetry.ActivitySource.StartActivity($"LeadWorker {Name}");
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("agent.name", Name);
            activity.SetTag("agent.lead_model", _options.LeadModel);
            activity.SetTag("agent.worker_model", _options.WorkerModel);
            activity.SetTag("session.id", sessionId);
        }
        Telemetry.AgentRunsCounter.Add(1, new KeyValuePair<string, object?>("agent", Name));

        var report = new LeadWorkerRunReport();
        LastRunReport = report;
        History.Clear();
        History.Add(LlmContent.User(prompt));

        int effectiveToolThreshold = _options.MaxConsecutiveToolFailures ?? _options.ConsecutiveErrorsToEscalate;
        string? latestModelText = null;
        int consecutiveFailures = 0;
        int consecutiveBuildFailures = 0;
        var recentFailureNotes = new List<string>();
        var recentToolSigs = new List<string>();

        Func<ITool, string, Task<string>>? searchHook = _options.SearchSmugglingOptions is not null
            ? SearchSmugglingLinter.CreateBeforeToolCallHook(
                () => prompt,
                () => latestModelText,
                _options.SearchSmugglingOptions,
                audit => report.SearchAudits.Add(audit))
            : null;

        // Optional initial Lead plan
        if (_options.StartWithLeadPlan)
        {
            report.LeadTurns++;
            using var planTurnAct = Telemetry.ActivitySource.StartActivity("agent.turn");
            if (planTurnAct is { IsAllDataRequested: true })
            {
                planTurnAct.SetTag("agent.name", Name);
                planTurnAct.SetTag("agent.role", "lead");
                planTurnAct.SetTag("agent.turn", 0);
                planTurnAct.SetTag("agent.model", _options.LeadModel);
            }

            var planRequest = CreateRequest(
                _options.LeadModel,
                includeTools: false,
                extraSystemNote: "Provide a concise, numbered execution plan for the worker model. Do not call tools.");
            LlmResponse planResp = await InvokeLlmAsync(leadService, planRequest, "lead").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(planResp.Content))
            {
                latestModelText = planResp.Content;
                History.Add(LlmContent.Model($"[Lead Plan]\n{planResp.Content}"));
                History.Add(LlmContent.User("Execute the plan above using the available tools and return the verified final answer."));
            }
        }

        for (int turn = 1; turn <= _options.MaxTotalTurns; turn++)
        {
            report.WorkerTurns++;
            using var turnActivity = Telemetry.ActivitySource.StartActivity("agent.turn");
            if (turnActivity is { IsAllDataRequested: true })
            {
                turnActivity.SetTag("agent.name", Name);
                turnActivity.SetTag("agent.role", "worker");
                turnActivity.SetTag("agent.turn", turn);
                turnActivity.SetTag("agent.model", _options.WorkerModel);
            }

            var workerReq = CreateRequest(_options.WorkerModel, includeTools: true, extraSystemNote: null);
            LlmResponse response = await InvokeLlmAsync(llmService, workerReq, "worker").ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(response.Content))
            {
                latestModelText = response.Content;
            }

            if (response.FunctionCalls is { Count: > 0 } calls)
            {
                bool turnHadFailure = false;
                bool turnHadBuildFailure = false;
                bool turnHadSchemaFailure = false;
                bool turnHadLoopGuard = false;
                string? failureReason = null;
                var turnFailureLogs = new List<string>();
                string? capturedDiff = null;

                // Loop detection
                if (_options.MaxIdenticalToolCalls > 0)
                {
                    string sig = string.Join('|', calls.Select(static c => $"{c.Name}:{c.Args?.ToJsonString() ?? "{}"}"));
                    int repeats = recentToolSigs.TakeLast(4).Count(s => string.Equals(s, sig, StringComparison.Ordinal));
                    recentToolSigs.Add(sig);
                    if (repeats >= _options.MaxIdenticalToolCalls)
                    {
                        turnHadFailure = true;
                        turnHadLoopGuard = true;
                        failureReason = $"Repeated identical tool call '{calls[0].Name}'";
                        turnFailureLogs.Add(failureReason);
                        History.Add(LlmContent.User($"System: LoopGuard flagged repeated tool call `{calls[0].Name}`."));
                    }
                }

                if (!turnHadFailure)
                {
                    var fnParts = new List<LlmPart>(calls.Count);
                    foreach (LlmFunctionCall call in calls)
                    {
                        report.TotalToolCalls++;
                        Telemetry.ToolExecutionCounter.Add(1, new KeyValuePair<string, object?>("tool", call.Name));

                        if (call.Args?["error"] is not null)
                        {
                            turnHadFailure = true;
                            turnHadSchemaFailure = true;
                            failureReason = $"Malformed arguments for '{call.Name}': {call.Args["error"]}";
                            turnFailureLogs.Add(failureReason);
                            fnParts.Add(CreateFunctionResponsePart(call, failureReason));
                            continue;
                        }

                        ITool? tool = Tools.FirstOrDefault(t => string.Equals(t.Name, call.Name, StringComparison.OrdinalIgnoreCase));
                        if (tool is null)
                        {
                            turnHadFailure = true;
                            failureReason = $"Unknown tool '{call.Name}'";
                            turnFailureLogs.Add(failureReason);
                            fnParts.Add(CreateFunctionResponsePart(call, $"Error: {failureReason}"));
                            continue;
                        }

                        string argsJson = call.Args?.ToJsonString() ?? "{}";
                        try
                        {
                            if (searchHook is not null)
                            {
                                argsJson = await searchHook(tool, argsJson).ConfigureAwait(false);
                            }

                            string toolOut = await tool.ExecuteAsync(argsJson).ConfigureAwait(false);
                            if (capturedDiff is null && LooksLikeDiff(toolOut))
                            {
                                capturedDiff = TrimPreview(toolOut, 1500);
                            }
                            if (LooksLikeToolError(toolOut))
                            {
                                turnHadFailure = true;
                                if (LooksLikeSchemaValidationError(toolOut))
                                    turnHadSchemaFailure = true;
                                if (LooksLikeBuildFailure(call.Name, toolOut))
                                    turnHadBuildFailure = true;
                                failureReason = $"{call.Name} returned error: {TrimPreview(toolOut)}";
                                turnFailureLogs.Add(TrimPreview(toolOut, 500));
                            }
                            fnParts.Add(CreateFunctionResponsePart(call, toolOut));
                        }
                        catch (Exception ex)
                        {
                            turnHadFailure = true;
                            if (LooksLikeSchemaValidationError(ex.Message))
                                turnHadSchemaFailure = true;
                            if (LooksLikeBuildFailure(call.Name, ex.Message))
                                turnHadBuildFailure = true;
                            failureReason = $"{call.Name} threw {ex.GetType().Name}: {ex.Message}";
                            turnFailureLogs.Add(failureReason);
                            fnParts.Add(CreateFunctionResponsePart(call, $"Error: {failureReason}"));
                        }
                    }

                    History.Add(new LlmContent { Role = "model", Parts = calls.Select(static c => new LlmPart { FunctionCall = c }).ToList() });
                    History.Add(new LlmContent { Role = "function", Parts = fnParts });
                }

                if (turnHadFailure)
                {
                    consecutiveFailures++;
                    if (turnHadBuildFailure) consecutiveBuildFailures++;
                    if (failureReason is not null) recentFailureNotes.Add(failureReason);

                    bool schemaTrigger = turnHadSchemaFailure && _options.EscalateOnSchemaValidationFail;
                    bool buildTrigger = _options.MaxBuildRetries > 0 && consecutiveBuildFailures >= _options.MaxBuildRetries;
                    bool toolTrigger = consecutiveFailures >= effectiveToolThreshold;

                    if ((schemaTrigger || buildTrigger || toolTrigger) &&
                        report.EscalationCount < _options.MaxEscalations)
                    {
                        string failureKind = schemaTrigger
                            ? "schema_validation"
                            : (buildTrigger ? "build_failure" : (turnHadLoopGuard ? "loop_guard" : "tool_failure"));
                        string reasonSummary = string.Join(" | ", recentFailureNotes.TakeLast(3));

                        string? structuredDiff = capturedDiff;
                        if (_options.DiffProvider is not null)
                        {
                            try
                            {
                                string providedDiff = await _options.DiffProvider(CancellationToken.None).ConfigureAwait(false);
                                if (!string.IsNullOrWhiteSpace(providedDiff))
                                {
                                    structuredDiff = TrimPreview(providedDiff, 4000);
                                }
                            }
                            catch (Exception ex)
                            {
                                turnFailureLogs.Add($"DiffProvider error: {ex.Message}");
                            }
                        }

                        var failureLogs = turnFailureLogs.Count > 0 ? turnFailureLogs : recentFailureNotes.TakeLast(3).ToList();
                        report.EscalationCount++;
                        report.LeadTurns++;
                        report.Escalations.Add(new LeadWorkerEscalationEvent
                        {
                            Turn = turn,
                            FailureKind = failureKind,
                            Reason = reasonSummary,
                            FromModel = _options.WorkerModel,
                            ToModel = _options.LeadModel,
                            StructuredDiff = structuredDiff,
                            FailureLogs = failureLogs,
                        });
                        Telemetry.LeadWorkerEscalationsCounter.Add(1, new KeyValuePair<string, object?>("agent", Name));
                        activity?.AddEvent(new System.Diagnostics.ActivityEvent("lead_worker.escalation"));

                        using (var escActivity = Telemetry.ActivitySource.StartActivity("escalation.triggered"))
                        {
                            if (escActivity is { IsAllDataRequested: true })
                            {
                                escActivity.SetTag("agent.name", Name);
                                escActivity.SetTag("escalation.turn", turn);
                                escActivity.SetTag("escalation.failure_kind", failureKind);
                                escActivity.SetTag("escalation.from_model", _options.WorkerModel);
                                escActivity.SetTag("escalation.to_model", _options.LeadModel);
                                escActivity.SetTag("escalation.reason", reasonSummary);
                                escActivity.SetTag("escalation.has_diff", !string.IsNullOrEmpty(structuredDiff));
                            }
                        }

                        string diffSection = string.IsNullOrWhiteSpace(structuredDiff)
                            ? string.Empty
                            : $"\n[Structured Diff]\n{structuredDiff}";
                        string logsSection = failureLogs.Count == 0
                            ? string.Empty
                            : $"\n[Failure Logs]\n- {string.Join("\n- ", failureLogs)}";

                        History.Add(LlmContent.User(
                            $"Escalation to Lead planner ({failureKind}) after {consecutiveFailures} consecutive failure(s): {reasonSummary}." +
                            $"{logsSection}{diffSection}\n" +
                            "Diagnose the root cause and provide corrected next steps for the worker."));

                        var escReq = CreateRequest(_options.LeadModel, includeTools: false, extraSystemNote: "Provide concise recovery instructions. Do not call tools.");
                        LlmResponse leadGuidance = await InvokeLlmAsync(leadService, escReq, "lead").ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(leadGuidance.Content))
                        {
                            latestModelText = leadGuidance.Content;
                            History.Add(LlmContent.Model($"[Lead Recovery Guidance]\n{leadGuidance.Content}"));
                            History.Add(LlmContent.User("Follow the Lead recovery guidance above and continue."));
                        }

                        consecutiveFailures = 0;
                        consecutiveBuildFailures = 0;
                        recentFailureNotes.Clear();
                    }
                }
                else
                {
                    consecutiveFailures = 0;
                    consecutiveBuildFailures = 0;
                    recentFailureNotes.Clear();
                }

                continue;
            }

            if (!string.IsNullOrEmpty(response.Content))
            {
                History.Add(LlmContent.Model(response.Content));
                report.FinalOutput = response.Content;
                return response.Content;
            }

            break;
        }

        string fallback = $"LeadWorkerAgent '{Name}' reached MaxTotalTurns={_options.MaxTotalTurns}.";
        report.FinalOutput = fallback;
        return fallback;
    }

    private static async Task<LlmResponse> InvokeLlmAsync(ILlmService service, LlmRequest request, string role)
    {
        using var llmActivity = Telemetry.ActivitySource.StartActivity("llm.request", System.Diagnostics.ActivityKind.Client);
        if (llmActivity is { IsAllDataRequested: true })
        {
            llmActivity.SetTag("llm.model", request.Model);
            llmActivity.SetTag("llm.role", role);
        }

        try
        {
            LlmResponse response = await service.GenerateContentAsync(request).ConfigureAwait(false);
            if (llmActivity is { IsAllDataRequested: true } && response.Usage is not null)
            {
                llmActivity.SetTag("llm.prompt_tokens", response.Usage.PromptTokens);
                llmActivity.SetTag("llm.completion_tokens", response.Usage.CompletionTokens);
            }
            return response;
        }
        catch (Exception ex)
        {
            if (llmActivity is { IsAllDataRequested: true })
            {
                llmActivity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
            }
            throw;
        }
    }

    public IAsyncEnumerable<string> RunStreamingAsync(string prompt, ILlmService llmService, string? sessionId = null)
        => RunStreamingAsync(prompt, llmService, sessionId, CancellationToken.None);

    public async IAsyncEnumerable<string> RunStreamingAsync(
        string prompt,
        ILlmService llmService,
        string? sessionId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string output = await RunAsync(prompt, llmService, sessionId).ConfigureAwait(false);
        yield return output;
    }

    private LlmRequest CreateRequest(string model, bool includeTools, string? extraSystemNote)
    {
        string sysText = string.IsNullOrWhiteSpace(extraSystemNote)
            ? Instruction
            : (string.IsNullOrWhiteSpace(Instruction) ? extraSystemNote : $"{Instruction}\n\n{extraSystemNote}");

        var req = new LlmRequest
        {
            Model = model,
            SystemInstruction = string.IsNullOrWhiteSpace(sysText)
                ? null
                : new LlmContent { Role = "system", Parts = { new LlmPart { Text = sysText } } },
            Contents = new List<LlmContent>(History),
        };
        if (includeTools && Tools.Count > 0)
        {
            req.Tools = new List<ITool>(Tools);
        }
        return req;
    }

    private static LlmPart CreateFunctionResponsePart(LlmFunctionCall call, string resultText) => new()
    {
        FunctionResponse = new LlmFunctionResponse
        {
            Id = call.Id,
            Name = call.Name,
            Response = new JsonObject { ["result"] = resultText },
        }
    };

    private static bool LooksLikeToolError(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        string trimmed = output.TrimStart();
        return trimmed.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Failed:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("Build FAILED", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("error CS", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("error MSB", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeBuildFailure(string toolName, string output)
    {
        bool buildTool = toolName.Contains("build", StringComparison.OrdinalIgnoreCase) ||
                         toolName.Contains("compile", StringComparison.OrdinalIgnoreCase) ||
                         toolName.Contains("cmake", StringComparison.OrdinalIgnoreCase);
        if (buildTool) return true;

        return output.Contains("error CS", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("error MSB", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("Build FAILED", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("compilation failed", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("linker error", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeSchemaValidationError(string output) =>
        output.Contains("schema validation", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("SchemaValidationException", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("missing required", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("invalid JSON schema", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeDiff(string output) =>
        output.Contains("diff --git ", StringComparison.Ordinal) ||
        (output.Contains("--- ", StringComparison.Ordinal) && output.Contains("+++ ", StringComparison.Ordinal) && output.Contains("@@", StringComparison.Ordinal));

    private static string TrimPreview(string s, int maxLen = 180) =>
        s.Length > maxLen ? s[..(maxLen - 3)] + "..." : s;
}
