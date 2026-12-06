namespace Glacier.Agent.Tools;

using System;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;

/// <summary>
/// Configuration options for <see cref="ConsultArchitectTool"/>.
/// </summary>
public sealed class ConsultArchitectOptions
{
    public const string DefaultToolName = "consult_architect";

    public const string DefaultStaticSystemPrefix =
        "You are a senior systems & software architect consulted over LAN for high-leverage verification. " +
        "Return concise, concrete verdicts: root cause, exact invariants or minimal patch, and clear pass/fail guidance. " +
        "Avoid boilerplate or full-file rewrites unless explicitly requested.";

    public string Model { get; set; } = string.Empty;
    public string StaticSystemPrefix { get; set; } = DefaultStaticSystemPrefix;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(45);
    public int CircuitBreakerFailureThreshold { get; set; } = 3;
    public TimeSpan CircuitBreakerCooldown { get; set; } = TimeSpan.FromSeconds(60);
    public int MaxOutputTokens { get; set; } = 1024;
    public float Temperature { get; set; } = 0.1f;
    public float? ReasoningEffort { get; set; }
    public int MinConsecutiveFailuresForDebuggingEscalation { get; set; } = 2;
    public bool RequireEscalationTrigger { get; set; }
    public Func<ConsultArchitectArgs, bool>? EscalationPredicate { get; set; }
    public string ToolName { get; set; } = DefaultToolName;
    public string? Description { get; set; }
}

/// <summary>
/// Input arguments for <see cref="ConsultArchitectTool"/>.
/// </summary>
public sealed class ConsultArchitectArgs
{
    public string? Question { get; set; }
    public string? ContextSnippet { get; set; }
    public string? Reason { get; set; }
    public int ConsecutiveFailures { get; set; }
    public string? ExpectedOutputFormat { get; set; }
}

/// <summary>
/// Structured outcome emitted by <see cref="ConsultArchitectTool"/>.
/// </summary>
public sealed class ConsultArchitectResult
{
    public string Status { get; set; } = "ok";
    public string? Verdict { get; set; }
    public string? Model { get; set; }
    public double LatencyMs { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public bool FallbackRecommended { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Escalation-gated LAN/remote architect consultation tool with byte-identical KV prefix stability,
/// strict request timeout enforcement, and a half-open cooldown circuit breaker.
/// </summary>
public sealed class ConsultArchitectTool : ITool, IAgentTool
{
    private static readonly string CachedSchemaJson = CreateParametersSchema().ToJsonString();

    private readonly ILlmService _remoteService;
    private readonly ConsultArchitectOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly LlmContent _cachedSystemInstruction;
    private readonly Lock _cbLock = new();

    private int _consecutiveFailures;
    private DateTimeOffset? _openUntilUtc;
    private bool _halfOpenProbeInFlight;

    public string Name { get; }
    public string Description { get; }
    public string ParameterJsonSchema => CachedSchemaJson;

    public int ConsecutiveFailures
    {
        get
        {
            lock (_cbLock)
            {
                return _consecutiveFailures;
            }
        }
    }

    public bool IsCircuitOpen
    {
        get
        {
            lock (_cbLock)
            {
                return _openUntilUtc.HasValue && _timeProvider.GetUtcNow() < _openUntilUtc.Value;
            }
        }
    }

    public ConsultArchitectTool(
        ILlmService remoteService,
        ConsultArchitectOptions options,
        TimeProvider? timeProvider = null)
    {
        _remoteService = remoteService ?? throw new ArgumentNullException(nameof(remoteService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Model);
        if (_options.Timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Timeout must be positive.");
        if (_options.CircuitBreakerFailureThreshold <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "CircuitBreakerFailureThreshold must be positive.");
        if (_options.CircuitBreakerCooldown < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "CircuitBreakerCooldown cannot be negative.");

        _timeProvider = timeProvider ?? TimeProvider.System;
        Name = string.IsNullOrWhiteSpace(_options.ToolName) ? ConsultArchitectOptions.DefaultToolName : _options.ToolName;
        Description = string.IsNullOrWhiteSpace(_options.Description)
            ? "Escalates complex architecture, SIMD/GPU, concurrency, long-context, or repeated-failure debugging questions to a specialized remote architect model."
            : _options.Description;

        // Keep exact byte-identical system prompt across all calls so remote KV prefix caches hit ~100%.
        string prefix = string.IsNullOrEmpty(_options.StaticSystemPrefix)
            ? ConsultArchitectOptions.DefaultStaticSystemPrefix
            : _options.StaticSystemPrefix;
        _cachedSystemInstruction = new LlmContent
        {
            Role = "system",
            Parts = { new LlmPart { Text = prefix } }
        };
    }

    public JsonNode GetParametersSchema() => CreateParametersSchema();

    Task<string> ITool.ExecuteAsync(string arguments)
        => ExecuteInternalAsync(arguments, CancellationToken.None);

    async ValueTask<string> IAgentTool.ExecuteAsync(string argumentsJson, CancellationToken ct)
        => await ExecuteInternalAsync(argumentsJson, ct).ConfigureAwait(false);

    public async Task<ConsultArchitectResult> ConsultAsync(string argumentsJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return new ConsultArchitectResult
            {
                Status = "error",
                Model = _options.Model,
                FallbackRecommended = true,
                ErrorMessage = "Arguments JSON cannot be empty."
            };
        }

        ConsultArchitectArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(argumentsJson, AdkJsonContext.Default.ConsultArchitectArgs);
        }
        catch (JsonException ex)
        {
            return new ConsultArchitectResult
            {
                Status = "error",
                Model = _options.Model,
                FallbackRecommended = true,
                ErrorMessage = $"Invalid consult arguments JSON: {ex.Message}"
            };
        }

        if (args == null || string.IsNullOrWhiteSpace(args.Question))
        {
            return new ConsultArchitectResult
            {
                Status = "error",
                Model = _options.Model,
                FallbackRecommended = true,
                ErrorMessage = "Consult 'question' must be provided and non-empty."
            };
        }

        if (_options.RequireEscalationTrigger && !ShouldEscalate(args))
        {
            return new ConsultArchitectResult
            {
                Status = "skipped",
                Model = _options.Model,
                FallbackRecommended = true,
                ErrorMessage = "Escalation criteria not met (trivial request; handle locally)."
            };
        }

        if (!TryEnterCircuit(out bool isHalfOpenProbe))
        {
            return new ConsultArchitectResult
            {
                Status = "circuit_open",
                Model = _options.Model,
                FallbackRecommended = true,
                ErrorMessage = "Architect consult circuit breaker is open; handle locally until cooldown expires."
            };
        }

        var sw = Stopwatch.StartNew();
        using var timeoutCts = new CancellationTokenSource(_options.Timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            var request = new LlmRequest
            {
                Model = _options.Model,
                SystemInstruction = _cachedSystemInstruction,
                Contents = { LlmContent.User(BuildUserPrompt(args)) },
                Temperature = _options.Temperature,
                MaxTokens = _options.MaxOutputTokens,
                ReasoningEffort = _options.ReasoningEffort
            };

            LlmResponse response = await _remoteService.GenerateContentAsync(request)
                .WaitAsync(linkedCts.Token)
                .ConfigureAwait(false);

            sw.Stop();
            RecordSuccess();

            return new ConsultArchitectResult
            {
                Status = "ok",
                Verdict = response.Content ?? string.Empty,
                Model = _options.Model,
                LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                PromptTokens = response.Usage?.PromptTokens ?? 0,
                CompletionTokens = response.Usage?.CompletionTokens ?? 0,
                FallbackRecommended = false
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ReleaseHalfOpenProbeIfNeeded(isHalfOpenProbe);
            throw;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            RecordFailure();
            return new ConsultArchitectResult
            {
                Status = "timeout",
                Model = _options.Model,
                LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                FallbackRecommended = true,
                ErrorMessage = $"Remote architect consult timed out after {_options.Timeout.TotalSeconds:F1}s."
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            RecordFailure();
            return new ConsultArchitectResult
            {
                Status = "error",
                Model = _options.Model,
                LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                FallbackRecommended = true,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<string> ExecuteInternalAsync(string argumentsJson, CancellationToken ct)
    {
        var result = await ConsultAsync(argumentsJson, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(result, AdkJsonContext.Default.ConsultArchitectResult);
    }

    private bool ShouldEscalate(ConsultArchitectArgs args)
    {
        if (_options.EscalationPredicate != null)
            return _options.EscalationPredicate(args);

        if (args.ConsecutiveFailures >= _options.MinConsecutiveFailuresForDebuggingEscalation)
            return true;

        string? reason = args.Reason?.Trim().ToLowerInvariant();
        return reason is "architecture" or "concurrency" or "simd" or "long_context" or "verification" or "explicit";
    }

    private bool TryEnterCircuit(out bool isHalfOpenProbe)
    {
        lock (_cbLock)
        {
            isHalfOpenProbe = false;
            if (!_openUntilUtc.HasValue)
                return true;

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (now < _openUntilUtc.Value)
                return false;

            if (_halfOpenProbeInFlight)
                return false;

            _halfOpenProbeInFlight = true;
            isHalfOpenProbe = true;
            return true;
        }
    }

    private void ReleaseHalfOpenProbeIfNeeded(bool isHalfOpenProbe)
    {
        if (!isHalfOpenProbe) return;
        lock (_cbLock)
        {
            _halfOpenProbeInFlight = false;
        }
    }

    private void RecordSuccess()
    {
        lock (_cbLock)
        {
            _consecutiveFailures = 0;
            _openUntilUtc = null;
            _halfOpenProbeInFlight = false;
        }
    }

    private void RecordFailure()
    {
        lock (_cbLock)
        {
            _halfOpenProbeInFlight = false;
            _consecutiveFailures++;
            if (_consecutiveFailures >= _options.CircuitBreakerFailureThreshold)
            {
                _openUntilUtc = _timeProvider.GetUtcNow() + _options.CircuitBreakerCooldown;
            }
        }
    }

    private static string BuildUserPrompt(ConsultArchitectArgs args)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(args.Reason))
        {
            sb.Append("Reason: ").AppendLine(args.Reason.Trim());
        }
        if (args.ConsecutiveFailures > 0)
        {
            sb.Append("ConsecutiveFailures: ").Append(args.ConsecutiveFailures).AppendLine();
        }
        sb.AppendLine("Question:");
        sb.AppendLine(args.Question!.Trim());

        if (!string.IsNullOrWhiteSpace(args.ContextSnippet))
        {
            sb.AppendLine();
            sb.AppendLine("Context:");
            sb.AppendLine(args.ContextSnippet.Trim());
        }

        if (!string.IsNullOrWhiteSpace(args.ExpectedOutputFormat))
        {
            sb.AppendLine();
            sb.Append("ExpectedOutputFormat: ").AppendLine(args.ExpectedOutputFormat.Trim());
        }

        return sb.ToString();
    }

    private static JsonNode CreateParametersSchema() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["question"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Specific architectural, debugging, concurrency, or verification question for the remote architect model."
            },
            ["contextSnippet"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Focused code, compiler error, or design context."
            },
            ["reason"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Escalation category such as architecture, concurrency, simd, long_context, verification, explicit, or general."
            },
            ["consecutiveFailures"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Number of consecutive local failures before escalating."
            },
            ["expectedOutputFormat"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Optional concise output format instruction."
            }
        },
        ["required"] = new JsonArray("question")
    };
}
