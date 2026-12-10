using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Glacier.Agent.Llm;

/// <summary>
/// Response payload returned by <c>GET /v1/team</c> and <c>GET /v1/team?probe=1</c>.
/// </summary>
public sealed record StrixTeamStatus
{
    private string _teamName = string.Empty;
    private string _configPath = string.Empty;
    private string _defaultStrategy = string.Empty;
    private string _defaultNeuralese = string.Empty;
    private IReadOnlyList<StrixTeamMemberStatus> _members = [];

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("team_name")]
    public string TeamName { get => _teamName; set => _teamName = value ?? string.Empty; }

    [JsonPropertyName("config_path")]
    public string ConfigPath { get => _configPath; set => _configPath = value ?? string.Empty; }

    [JsonPropertyName("default_strategy")]
    public string DefaultStrategy { get => _defaultStrategy; set => _defaultStrategy = value ?? string.Empty; }

    [JsonPropertyName("default_neuralese")]
    public string DefaultNeuralese { get => _defaultNeuralese; set => _defaultNeuralese = value ?? string.Empty; }

    [JsonPropertyName("unhealthy_cooldown_sec")]
    public int UnhealthyCooldownSec { get; set; }

    [JsonPropertyName("secure_cluster_psk")]
    public bool SecureClusterPsk { get; set; }

    [JsonPropertyName("wire_bytes_saved_pct")]
    public double WireBytesSavedPct { get; set; }

    [JsonPropertyName("members")]
    public IReadOnlyList<StrixTeamMemberStatus> Members { get => _members; set => _members = value ?? []; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; } = true;

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonIgnore]
    public int StatusCode { get; set; } = 200;

    [JsonIgnore]
    public int EnabledCount => _members.Count(static m => m.Enabled);

    [JsonIgnore]
    public int HealthyCount => _members.Count(static m => m.Enabled && m.Healthy);

    [JsonIgnore]
    public int TotalInFlight => _members.Sum(static m => m.InFlight);

    [JsonIgnore]
    public bool HasPostQuantumTransport => _members.Any(static m => m.IsPostQuantum);
}

/// <summary>
/// Per-node status entry within <see cref="StrixTeamStatus.Members"/>.
/// </summary>
public sealed record StrixTeamMemberStatus
{
    private string _id = string.Empty;
    private string _role = string.Empty;
    private IReadOnlyList<string> _aliases = [];
    private string _backend = string.Empty;
    private string _transport = string.Empty;
    private string _baseUrl = string.Empty;
    private string _model = string.Empty;
    private string _description = string.Empty;
    private string _lastError = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get => _id; set => _id = value ?? string.Empty; }

    [JsonPropertyName("role")]
    public string Role { get => _role; set => _role = value ?? string.Empty; }

    [JsonPropertyName("aliases")]
    public IReadOnlyList<string> Aliases { get => _aliases; set => _aliases = value ?? []; }

    [JsonPropertyName("backend")]
    public string Backend { get => _backend; set => _backend = value ?? string.Empty; }

    [JsonPropertyName("transport")]
    public string Transport { get => _transport; set => _transport = value ?? string.Empty; }

    [JsonPropertyName("base_url")]
    public string BaseUrl { get => _baseUrl; set => _baseUrl = value ?? string.Empty; }

    [JsonPropertyName("model")]
    public string Model { get => _model; set => _model = value ?? string.Empty; }

    [JsonPropertyName("description")]
    public string Description { get => _description; set => _description = value ?? string.Empty; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; }

    [JsonPropertyName("healthy")]
    public bool Healthy { get; set; }

    [JsonPropertyName("in_flight")]
    public int InFlight { get; set; }

    [JsonPropertyName("max_concurrency")]
    public int MaxConcurrency { get; set; }

    [JsonPropertyName("timeout_sec")]
    public int TimeoutSec { get; set; }

    [JsonPropertyName("total_requests")]
    public long TotalRequests { get; set; }

    [JsonPropertyName("errors")]
    public long Errors { get; set; }

    [JsonPropertyName("last_latency_ms")]
    public double LastLatencyMs { get; set; }

    [JsonPropertyName("avg_latency_ms")]
    public double AvgLatencyMs { get; set; }

    [JsonPropertyName("ewma_latency_ms")]
    public double EwmaLatencyMs { get; set; }

    [JsonPropertyName("ewma_tok_s")]
    public double EwmaTokS { get; set; }

    [JsonPropertyName("raw_bytes_tx")]
    public long RawBytesTx { get; set; }

    [JsonPropertyName("wire_bytes_tx")]
    public long WireBytesTx { get; set; }

    [JsonPropertyName("raw_bytes_rx")]
    public long RawBytesRx { get; set; }

    [JsonPropertyName("wire_bytes_rx")]
    public long WireBytesRx { get; set; }

    [JsonPropertyName("wire_bytes_saved_pct")]
    public double WireBytesSavedPct { get; set; }

    [JsonPropertyName("cooldown_rem_ms")]
    public long CooldownRemMs { get; set; }

    [JsonPropertyName("last_error")]
    public string LastError { get => _lastError; set => _lastError = value ?? string.Empty; }

    [JsonIgnore]
    public bool IsPostQuantum =>
        string.Equals(_backend, "strixs", StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrEmpty(_transport) &&
         (_transport.Contains("strixs", StringComparison.OrdinalIgnoreCase) ||
          _transport.Contains("ML-KEM", StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Optional request body for <c>POST /v1/team/reload</c>.
/// </summary>
public sealed record StrixTeamReloadRequest
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

/// <summary>
/// Response payload returned by <c>POST /v1/team/reload</c>.
/// </summary>
public sealed record StrixTeamReloadResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("team_name")]
    public string? TeamName { get; set; }

    [JsonPropertyName("members")]
    public int Members { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonIgnore]
    public int StatusCode { get; set; } = 200;
}

/// <summary>
/// Chat message inside a <see cref="StrixTeamDispatchTask"/>.
/// </summary>
public sealed record StrixTeamMessage
{
    private string _role = "user";
    private string _content = string.Empty;

    [JsonPropertyName("role")]
    public string Role { get => _role; set => _role = value ?? "user"; }

    [JsonPropertyName("content")]
    public string Content { get => _content; set => _content = value ?? string.Empty; }

    public static StrixTeamMessage System(string content) => new() { Role = "system", Content = content };
    public static StrixTeamMessage User(string content) => new() { Role = "user", Content = content };
    public static StrixTeamMessage Assistant(string content) => new() { Role = "assistant", Content = content };
}

/// <summary>
/// High-level task specification used by <c>team_dispatch</c> tool arguments to construct <see cref="StrixTeamDispatchTask"/> items.
/// </summary>
public sealed record StrixTeamToolTaskInput
{
    private string _prompt = string.Empty;

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("prompt")]
    public string Prompt { get => _prompt; set => _prompt = value ?? string.Empty; }

    [JsonPropertyName("system")]
    public string? System { get; set; }

    [JsonPropertyName("member")]
    public string? Member { get; set; }

    [JsonPropertyName("prefer_member")]
    public string? PreferMember { get; set; }

    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("temperature")]
    public float? Temperature { get; set; }

    public StrixTeamDispatchTask ToDispatchTask(
        int fallbackIndex = 1,
        int? defaultMaxTokens = null,
        float? defaultTemperature = null)
    {
        var messages = new List<StrixTeamMessage>(string.IsNullOrWhiteSpace(System) ? 1 : 2);
        if (!string.IsNullOrWhiteSpace(System))
        {
            messages.Add(StrixTeamMessage.System(System.Trim()));
        }

        messages.Add(StrixTeamMessage.User(_prompt));

        string taskId = string.IsNullOrWhiteSpace(Id) ? $"task-{fallbackIndex}" : Id.Trim();
        string targetMember = string.IsNullOrWhiteSpace(Member) ? "auto" : Member.Trim();

        return new StrixTeamDispatchTask
        {
            Id = taskId,
            Member = targetMember,
            PreferMember = string.IsNullOrWhiteSpace(PreferMember) ? null : PreferMember.Trim(),
            MaxTokens = MaxTokens ?? defaultMaxTokens,
            Temperature = Temperature ?? defaultTemperature,
            Messages = messages
        };
    }
}

/// <summary>
/// Single task entry in a <c>POST /v1/team/dispatch</c> request.
/// </summary>
public sealed record StrixTeamDispatchTask
{
    private string _id = string.Empty;
    private string _member = "auto";
    private IReadOnlyList<StrixTeamMessage> _messages = [];

    [JsonPropertyName("id")]
    public string Id { get => _id; set => _id = value ?? string.Empty; }

    [JsonPropertyName("member")]
    public string Member { get => _member; set => _member = string.IsNullOrWhiteSpace(value) ? "auto" : value; }

    [JsonPropertyName("prefer_member")]
    public string? PreferMember { get; set; }

    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("temperature")]
    public float? Temperature { get; set; }

    [JsonPropertyName("messages")]
    public IReadOnlyList<StrixTeamMessage> Messages { get => _messages; set => _messages = value ?? []; }
}

/// <summary>
/// Request payload for <c>POST /v1/team/dispatch</c>.
/// </summary>
public sealed record StrixTeamDispatchRequest
{
    private IReadOnlyList<StrixTeamDispatchTask> _tasks = [];

    [JsonPropertyName("tasks")]
    public IReadOnlyList<StrixTeamDispatchTask> Tasks { get => _tasks; set => _tasks = value ?? []; }

    [JsonPropertyName("synthesize")]
    public bool Synthesize { get; set; } = true;

    [JsonPropertyName("synthesizer")]
    public string? Synthesizer { get; set; }

    [JsonPropertyName("synthesis_prompt")]
    public string? SynthesisPrompt { get; set; }

    [JsonPropertyName("synthesis_max_tokens")]
    public int? SynthesisMaxTokens { get; set; }

    [JsonPropertyName("synthesis_temperature")]
    public float? SynthesisTemperature { get; set; }

    [JsonPropertyName("neuralese")]
    public string? Neuralese { get; set; }

    [JsonPropertyName("hedge_ms")]
    public int? HedgeMs { get; set; }

    [JsonPropertyName("stream")]
    public bool? Stream { get; set; }

    public static StrixTeamDispatchRequest FromTaskInputs(
        IReadOnlyList<StrixTeamToolTaskInput> tasks,
        bool synthesize = true,
        string? synthesizer = null,
        string? synthesisPrompt = null,
        string? neuralese = null,
        int? hedgeMs = null,
        int? defaultMaxTokens = null,
        float? defaultTemperature = null,
        bool? stream = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var mapped = new List<StrixTeamDispatchTask>(tasks.Count);
        for (int i = 0; i < tasks.Count; i++)
        {
            if (tasks[i] is null)
            {
                continue;
            }

            mapped.Add(tasks[i].ToDispatchTask(i + 1, defaultMaxTokens, defaultTemperature));
        }

        return new StrixTeamDispatchRequest
        {
            Tasks = mapped,
            Synthesize = synthesize,
            Synthesizer = string.IsNullOrWhiteSpace(synthesizer) ? null : synthesizer.Trim(),
            SynthesisPrompt = string.IsNullOrWhiteSpace(synthesisPrompt) ? null : synthesisPrompt.Trim(),
            Neuralese = string.IsNullOrWhiteSpace(neuralese) ? null : neuralese.Trim(),
            HedgeMs = hedgeMs,
            Stream = stream
        };
    }
}

/// <summary>
/// Token usage metrics for a dispatched worker task or synthesis step.
/// </summary>
public sealed record StrixTeamTokenUsage
{
    [JsonPropertyName("prompt_tokens")]
    public int PromptTokens { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    public int TotalTokens { get; set; }
}

/// <summary>
/// Per-task result inside <see cref="StrixTeamDispatchResponse.Tasks"/>.
/// </summary>
public sealed record StrixTeamDispatchTaskResult
{
    private string _id = string.Empty;
    private string _member = string.Empty;
    private string _content = string.Empty;
    private string _error = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get => _id; set => _id = value ?? string.Empty; }

    [JsonPropertyName("member")]
    public string Member { get => _member; set => _member = value ?? string.Empty; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("hedged")]
    public bool Hedged { get; set; }

    [JsonPropertyName("latency_ms")]
    public double LatencyMs { get; set; }

    [JsonPropertyName("content")]
    public string Content { get => _content; set => _content = value ?? string.Empty; }

    [JsonPropertyName("compact_content")]
    public string? CompactContent { get; set; }

    [JsonPropertyName("reasoning_content")]
    public string? ReasoningContent { get; set; }

    [JsonPropertyName("usage")]
    public StrixTeamTokenUsage? Usage { get; set; }

    [JsonPropertyName("error")]
    public string Error { get => _error; set => _error = value ?? string.Empty; }
}

/// <summary>
/// Synthesis step output inside <see cref="StrixTeamDispatchResponse.Synthesis"/>.
/// </summary>
public sealed record StrixTeamSynthesisResult
{
    private string _member = string.Empty;
    private string _content = string.Empty;
    private string _error = string.Empty;

    [JsonPropertyName("member")]
    public string Member { get => _member; set => _member = value ?? string.Empty; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("latency_ms")]
    public double LatencyMs { get; set; }

    [JsonPropertyName("content")]
    public string Content { get => _content; set => _content = value ?? string.Empty; }

    [JsonPropertyName("reasoning_content")]
    public string? ReasoningContent { get; set; }

    [JsonPropertyName("usage")]
    public StrixTeamTokenUsage? Usage { get; set; }

    [JsonPropertyName("error")]
    public string Error { get => _error; set => _error = value ?? string.Empty; }
}

/// <summary>
/// Per-task NSL v1 Neuralese compaction telemetry.
/// </summary>
public sealed record StrixTeamNeuraleseTaskMetrics
{
    private string _id = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get => _id; set => _id = value ?? string.Empty; }

    [JsonPropertyName("raw_chars")]
    public int RawChars { get; set; }

    [JsonPropertyName("compact_chars")]
    public int CompactChars { get; set; }

    [JsonPropertyName("est_raw_tokens")]
    public int EstRawTokens { get; set; }

    [JsonPropertyName("est_compact_tokens")]
    public int EstCompactTokens { get; set; }

    [JsonPropertyName("char_reduction_pct")]
    public double CharReductionPct { get; set; }

    [JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; set; }
}

/// <summary>
/// Aggregate NSL v1 Neuralese &amp; encrypted wire compression telemetry returned by <c>POST /v1/team/dispatch</c>.
/// </summary>
public sealed record StrixTeamNeuraleseMetrics
{
    private string _mode = "off";
    private IReadOnlyList<StrixTeamNeuraleseTaskMetrics> _perTask = [];

    [JsonPropertyName("mode")]
    public string Mode { get => _mode; set => _mode = value ?? "off"; }

    [JsonPropertyName("active")]
    public bool Active { get; set; }

    [JsonPropertyName("task_count")]
    public int TaskCount { get; set; }

    [JsonPropertyName("raw_worker_chars")]
    public int RawWorkerChars { get; set; }

    [JsonPropertyName("compact_worker_chars")]
    public int CompactWorkerChars { get; set; }

    [JsonPropertyName("est_raw_tokens")]
    public int EstRawTokens { get; set; }

    [JsonPropertyName("est_compact_tokens")]
    public int EstCompactTokens { get; set; }

    [JsonPropertyName("char_saved_pct")]
    public double CharSavedPct { get; set; }

    [JsonPropertyName("est_tokens_saved_pct")]
    public double EstTokensSavedPct { get; set; }

    [JsonPropertyName("worker_completion_tokens")]
    public int WorkerCompletionTokens { get; set; }

    [JsonPropertyName("worker_prompt_tokens")]
    public int WorkerPromptTokens { get; set; }

    [JsonPropertyName("raw_bytes_tx")]
    public long RawBytesTx { get; set; }

    [JsonPropertyName("wire_bytes_tx")]
    public long WireBytesTx { get; set; }

    [JsonPropertyName("raw_bytes_rx")]
    public long RawBytesRx { get; set; }

    [JsonPropertyName("wire_bytes_rx")]
    public long WireBytesRx { get; set; }

    [JsonPropertyName("wire_compression_ratio")]
    public double WireCompressionRatio { get; set; }

    [JsonPropertyName("per_task")]
    public IReadOnlyList<StrixTeamNeuraleseTaskMetrics> PerTask { get => _perTask; set => _perTask = value ?? []; }
}

/// <summary>
/// Response payload returned by <c>POST /v1/team/dispatch</c>.
/// </summary>
public sealed record StrixTeamDispatchResponse
{
    private IReadOnlyList<StrixTeamDispatchTaskResult> _tasks = [];

    [JsonPropertyName("ok")]
    public bool Ok { get; set; } = true;

    [JsonPropertyName("team")]
    public string? Team { get; set; }

    [JsonPropertyName("synthesize")]
    public bool Synthesize { get; set; }

    [JsonPropertyName("worker_wall_ms")]
    public double WorkerWallMs { get; set; }

    [JsonPropertyName("worker_sum_ms")]
    public double WorkerSumMs { get; set; }

    [JsonPropertyName("total_wall_ms")]
    public double TotalWallMs { get; set; }

    [JsonPropertyName("sum_task_ms")]
    public double SumTaskMs { get; set; }

    [JsonPropertyName("speedup")]
    public double Speedup { get; set; }

    [JsonPropertyName("tasks")]
    public IReadOnlyList<StrixTeamDispatchTaskResult> Tasks { get => _tasks; set => _tasks = value ?? []; }

    [JsonPropertyName("synthesis")]
    public StrixTeamSynthesisResult? Synthesis { get; set; }

    [JsonPropertyName("neuralese")]
    public StrixTeamNeuraleseMetrics? Neuralese { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonIgnore]
    public int StatusCode { get; set; } = 200;

    [JsonIgnore]
    public bool AllTasksSucceeded => _tasks.Count > 0 && _tasks.All(static t => t.Ok);

    [JsonIgnore]
    public string? EffectiveContent =>
        Synthesis is { Ok: true } && !string.IsNullOrEmpty(Synthesis.Content)
            ? Synthesis.Content
            : (_tasks.Count == 1 && _tasks[0].Ok ? _tasks[0].Content : null);
}

/// <summary>
/// Event type emitted during SSE streaming <c>POST /v1/team/dispatch</c>.
/// </summary>
public enum StrixTeamStreamEventKind
{
    DispatchStart,
    WorkerDone,
    SynthesisStart,
    Complete,
    Error
}

public sealed record StrixTeamStreamStartTask
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("member")]
    public string Member { get; set; } = string.Empty;
}

public sealed record StrixTeamStreamStartPayload
{
    [JsonPropertyName("team")]
    public string? Team { get; set; }

    [JsonPropertyName("task_count")]
    public int TaskCount { get; set; }

    [JsonPropertyName("tasks")]
    public IReadOnlyList<StrixTeamStreamStartTask> Tasks { get; set; } = [];
}

public sealed record StrixTeamStreamWorkerDonePayload
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("member")]
    public string Member { get; set; } = string.Empty;

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("hedged")]
    public bool Hedged { get; set; }

    [JsonPropertyName("latency_ms")]
    public double LatencyMs { get; set; }

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}

public sealed record StrixTeamStreamSynthesisStartPayload
{
    [JsonPropertyName("member")]
    public string Member { get; set; } = string.Empty;
}

public sealed record StrixTeamStreamEvent(
    StrixTeamStreamEventKind Kind,
    string EventName,
    string? TaskId = null,
    string? Member = null,
    bool Ok = true,
    bool Hedged = false,
    double LatencyMs = 0.0,
    string? Content = null,
    string? Error = null,
    int TaskCount = 0,
    IReadOnlyList<StrixTeamStreamStartTask>? Tasks = null,
    StrixTeamDispatchResponse? FinalResponse = null,
    string? RawJson = null);
