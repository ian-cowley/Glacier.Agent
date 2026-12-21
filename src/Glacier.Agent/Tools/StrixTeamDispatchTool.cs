using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;

namespace Glacier.Agent.Tools;

/// <summary>
/// Lifecycle phase emitted by <see cref="StrixTeamDispatchTool"/> via <see cref="StrixTeamDispatchEvent"/>.
/// </summary>
public enum StrixTeamDispatchEventKind
{
    Started,
    Completed,
    Failed
}

/// <summary>
/// Activity notification emitted when <see cref="StrixTeamDispatchTool"/> starts, completes, or fails a parallel dispatch.
/// </summary>
public sealed record StrixTeamDispatchEvent(
    StrixTeamDispatchEventKind Kind,
    string Summary,
    int TaskCount,
    StrixTeamDispatchRequest? Request = null,
    StrixTeamDispatchResponse? Response = null,
    string? Error = null,
    DateTimeOffset TimestampUtc = default);

/// <summary>
/// Configuration options for <see cref="StrixTeamDispatchTool"/>.
/// </summary>
public sealed class StrixTeamDispatchToolOptions
{
    public const string DefaultToolName = "team_dispatch";

    public string ToolName { get; set; } = DefaultToolName;
    public string? Description { get; set; }
    public bool DefaultSynthesize { get; set; } = true;
    public string DefaultSynthesizer { get; set; } = "fastest";
    public string? DefaultSynthesisPrompt { get; set; }
    public string DefaultNeuralese { get; set; } = "shorthand";
    public int DefaultHedgeMs { get; set; }
    public int? DefaultMaxTokens { get; set; } = 320;
    public float? DefaultTemperature { get; set; } = 0.2f;
    public int MaxTasksPerDispatch { get; set; } = 8;
    public Func<string, string>? SharedContextProvider { get; set; }
    public Action<StrixTeamDispatchEvent>? OnDispatchActivity { get; set; }
    public Action<StrixTeamStreamEvent>? OnStreamEvent { get; set; }
}

/// <summary>
/// JSON arguments payload parsed by <see cref="StrixTeamDispatchTool"/>.
/// </summary>
public sealed class StrixTeamDispatchToolArgs
{
    [JsonPropertyName("tasks")]
    public List<StrixTeamToolTaskInput>? Tasks { get; set; }

    [JsonPropertyName("synthesize")]
    public bool? Synthesize { get; set; }

    [JsonPropertyName("synthesizer")]
    public string? Synthesizer { get; set; }

    [JsonPropertyName("synthesis_prompt")]
    public string? SynthesisPrompt { get; set; }

    [JsonPropertyName("neuralese")]
    public string? Neuralese { get; set; }

    [JsonPropertyName("hedge_ms")]
    public int? HedgeMs { get; set; }

    [JsonPropertyName("shared_context")]
    public string? SharedContext { get; set; }
}

/// <summary>
/// NativeAOT-safe agent tool (<c>team_dispatch</c>) that fans out parallel subtasks across a
/// Glacier.Engine Team / Swarm with optional Neuralese compression and lead/fastest synthesis.
/// </summary>
public sealed class StrixTeamDispatchTool : ITool, IAgentTool
{
    private static readonly string CachedSchemaJson = CreateParametersSchema().ToJsonString();

    private readonly StrixTeamClient _client;
    private readonly StrixTeamDispatchToolOptions _options;
    private readonly Action<StrixTeamDispatchEvent>? _onDispatchActivity;
    private readonly Action<StrixTeamStreamEvent>? _onStreamEvent;

    public string Name { get; }
    public string Description { get; }
    public string ParameterJsonSchema => CachedSchemaJson;

    public Action<StrixTeamDispatchEvent>? OnDispatchActivity { get; set; }
    public Action<StrixTeamStreamEvent>? OnStreamEvent { get; set; }

    public StrixTeamDispatchTool(
        StrixTeamClient client,
        StrixTeamDispatchToolOptions? options = null,
        Action<StrixTeamDispatchEvent>? onDispatchActivity = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? new StrixTeamDispatchToolOptions();
        _onDispatchActivity = onDispatchActivity ?? _options.OnDispatchActivity;
        OnDispatchActivity = _onDispatchActivity;
        _onStreamEvent = _options.OnStreamEvent;
        OnStreamEvent = _onStreamEvent;

        Name = string.IsNullOrWhiteSpace(_options.ToolName)
            ? StrixTeamDispatchToolOptions.DefaultToolName
            : _options.ToolName.Trim();

        Description = string.IsNullOrWhiteSpace(_options.Description)
            ? "Dispatches multiple independent subtasks in parallel across the Glacier.Engine multi-node GPU team with optional Neuralese shorthand compression and synthesis."
            : _options.Description;
    }

    public JsonNode GetParametersSchema() => CreateParametersSchema();

    Task<string> ITool.ExecuteAsync(string arguments)
        => ExecuteInternalAsync(arguments, CancellationToken.None);

    async ValueTask<string> IAgentTool.ExecuteAsync(string argumentsJson, CancellationToken ct)
        => await ExecuteInternalAsync(argumentsJson, ct).ConfigureAwait(false);

    public async Task<StrixTeamDispatchResponse> DispatchFromJsonAsync(
        string argumentsJson,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return EmitFailure("Arguments JSON cannot be empty.", 0);
        }

        StrixTeamDispatchToolArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(argumentsJson, AdkJsonContext.Default.StrixTeamDispatchToolArgs);
        }
        catch (JsonException ex)
        {
            return EmitFailure($"Invalid team_dispatch arguments JSON: {ex.Message}", 0);
        }

        if (args?.Tasks is null || args.Tasks.Count == 0)
        {
            return EmitFailure("'tasks' must be a non-empty array of task objects.", 0);
        }

        int maxTasks = Math.Max(1, _options.MaxTasksPerDispatch);
        if (args.Tasks.Count > maxTasks)
        {
            return EmitFailure($"Too many tasks ({args.Tasks.Count}); maximum allowed per dispatch is {maxTasks}.", args.Tasks.Count);
        }

        string? sharedContext = !string.IsNullOrWhiteSpace(args.SharedContext) ? args.SharedContext.Trim() : null;
        if (string.IsNullOrWhiteSpace(sharedContext) && _options.SharedContextProvider is not null)
        {
            try
            {
                string combinedQuery = string.Join(" ", args.Tasks.ConvertAll(static t => t?.Prompt ?? string.Empty));
                string? provided = _options.SharedContextProvider(combinedQuery);
                if (!string.IsNullOrWhiteSpace(provided))
                {
                    sharedContext = provided.Trim();
                }
            }
            catch
            {
                // Shared context enrichment is best-effort.
            }
        }

        var validInputs = new List<StrixTeamToolTaskInput>(args.Tasks.Count);
        for (int i = 0; i < args.Tasks.Count; i++)
        {
            var item = args.Tasks[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Prompt))
            {
                return EmitFailure($"Task at index {i} must include a non-empty 'prompt'.", args.Tasks.Count);
            }

            if (!string.IsNullOrWhiteSpace(sharedContext) &&
                !item.Prompt.Contains("[SHARED WORKSPACE CONTEXT]", StringComparison.Ordinal) &&
                !item.Prompt.Contains("Active Workspace Snapshot:", StringComparison.Ordinal))
            {
                item = item with { Prompt = $"[SHARED WORKSPACE CONTEXT]\n{sharedContext}\n\n[TASK]\n{item.Prompt.Trim()}" };
            }

            validInputs.Add(item);
        }

        bool synthesize = args.Synthesize ?? _options.DefaultSynthesize;
        string? synthesizer = !string.IsNullOrWhiteSpace(args.Synthesizer)
            ? args.Synthesizer.Trim()
            : _options.DefaultSynthesizer;
        string? synthesisPrompt = !string.IsNullOrWhiteSpace(args.SynthesisPrompt)
            ? args.SynthesisPrompt.Trim()
            : _options.DefaultSynthesisPrompt;
        string? neuralese = !string.IsNullOrWhiteSpace(args.Neuralese)
            ? args.Neuralese.Trim()
            : _options.DefaultNeuralese;
        int? hedgeMs = args.HedgeMs ?? (_options.DefaultHedgeMs > 0 ? _options.DefaultHedgeMs : null);

        var request = StrixTeamDispatchRequest.FromTaskInputs(
            validInputs,
            synthesize: synthesize,
            synthesizer: synthesizer,
            synthesisPrompt: synthesisPrompt,
            neuralese: neuralese,
            hedgeMs: hedgeMs,
            defaultMaxTokens: _options.DefaultMaxTokens,
            defaultTemperature: _options.DefaultTemperature);

        string startSummary = $"Dispatching {request.Tasks.Count} parallel task(s) (neuralese: {request.Neuralese ?? "auto"}, synth: {(request.Synthesize ? (request.Synthesizer ?? "fastest") : "off")})";
        EmitEvent(new StrixTeamDispatchEvent(
            StrixTeamDispatchEventKind.Started,
            startSummary,
            request.Tasks.Count,
            Request: request,
            TimestampUtc: DateTimeOffset.UtcNow));

        StrixTeamDispatchResponse response;
        Action<StrixTeamStreamEvent>? streamListener = OnStreamEvent ?? _onStreamEvent;
        try
        {
            response = streamListener is not null
                ? await _client.DispatchStreamAsync(request, streamListener, ct).ConfigureAwait(false)
                : await _client.DispatchAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            EmitEvent(new StrixTeamDispatchEvent(
                StrixTeamDispatchEventKind.Failed,
                $"Cancelled dispatch of {request.Tasks.Count} task(s).",
                request.Tasks.Count,
                Request: request,
                Error: "Cancelled.",
                TimestampUtc: DateTimeOffset.UtcNow));
            throw;
        }

        if (response.Ok)
        {
            int okCount = 0;
            foreach (var task in response.Tasks)
            {
                if (task.Ok) okCount++;
            }

            string doneSummary = $"Completed {okCount}/{response.Tasks.Count} task(s) in {response.TotalWallMs:F0}ms ({response.Speedup:F2}x speedup)";
            EmitEvent(new StrixTeamDispatchEvent(
                StrixTeamDispatchEventKind.Completed,
                doneSummary,
                request.Tasks.Count,
                Request: request,
                Response: response,
                TimestampUtc: DateTimeOffset.UtcNow));
        }
        else
        {
            EmitEvent(new StrixTeamDispatchEvent(
                StrixTeamDispatchEventKind.Failed,
                $"Dispatch failed: {response.Error ?? "unknown error"}",
                request.Tasks.Count,
                Request: request,
                Response: response,
                Error: response.Error,
                TimestampUtc: DateTimeOffset.UtcNow));
        }

        return response;
    }

    private async Task<string> ExecuteInternalAsync(string argumentsJson, CancellationToken ct)
    {
        var response = await DispatchFromJsonAsync(argumentsJson, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(response, AdkJsonContext.Default.StrixTeamDispatchResponse);
    }

    private StrixTeamDispatchResponse EmitFailure(string error, int taskCount)
    {
        var response = new StrixTeamDispatchResponse
        {
            Ok = false,
            StatusCode = 400,
            Error = error
        };

        EmitEvent(new StrixTeamDispatchEvent(
            StrixTeamDispatchEventKind.Failed,
            error,
            taskCount,
            Response: response,
            Error: error,
            TimestampUtc: DateTimeOffset.UtcNow));

        return response;
    }

    private void EmitEvent(StrixTeamDispatchEvent evt)
    {
        Action<StrixTeamDispatchEvent>? callback = OnDispatchActivity ?? _onDispatchActivity;
        if (callback is null)
        {
            return;
        }

        try
        {
            callback(evt);
        }
        catch
        {
            // Never let UI/telemetry listener failures interrupt tool execution.
        }
    }

    private static JsonNode CreateParametersSchema() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["tasks"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "Parallel subtasks to execute across healthy Strix team workers.",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Short identifier for the subtask."
                        },
                        ["prompt"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "User prompt for this subtask."
                        },
                        ["system"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional system instruction for this subtask."
                        },
                        ["member"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional target member id, role, or 'auto'."
                        },
                        ["prefer_member"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional preferred member id when member is 'auto'; falls back cleanly if busy/offline."
                        },
                        ["max_tokens"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "Optional max output tokens for this subtask."
                        }
                    },
                    ["required"] = new JsonArray("id", "prompt")
                }
            },
            ["synthesize"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Whether to synthesize all worker outputs into one cohesive final answer (default true)."
            },
            ["synthesizer"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Target member or strategy for synthesis ('fastest', 'lead', or member id)."
            },
            ["synthesis_prompt"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional custom system instruction for the synthesis step."
            },
            ["neuralese"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Neuralese compaction mode: 'shorthand', 'auto', or 'off'."
            },
            ["shared_context"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional shared context prefix prepended uniformly across all tasks for KV prefix caching."
            }
        },
        ["required"] = new JsonArray("tasks")
    };
}
