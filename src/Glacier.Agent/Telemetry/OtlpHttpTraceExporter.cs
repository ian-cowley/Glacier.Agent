using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;

namespace Glacier.Agent;

/// <summary>
/// Configuration options for <see cref="OtlpHttpTraceExporter"/> (OTLP/HTTP JSON, default port <c>4318</c>).
/// </summary>
public sealed class OtlpTraceExporterOptions
{
    public const string DefaultEndpoint = "http://127.0.0.1:4318";

    public string Endpoint { get; set; } =
        Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") is { Length: > 0 } envEp
            ? envEp
            : DefaultEndpoint;

    public string ServiceName { get; set; } =
        Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") is { Length: > 0 } envSvc
            ? envSvc
            : "glacier-agent";

    public string ServiceVersion { get; set; } = ResolveDefaultVersion();
    public string[] ActivitySources { get; set; } = ["Glacier.Agent"];
    public int MaxBatchSize { get; set; } = 64;
    public int MaxQueueSize { get; set; } = 1024;
    public TimeSpan ExportTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public Dictionary<string, string>? Headers { get; set; }

    private static string ResolveDefaultVersion()
    {
        Version? v = typeof(OtlpTraceExporterOptions).Assembly.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.12.0";
    }
}

/// <summary>
/// Zero-reflection, Native AOT-safe OTLP/HTTP JSON trace exporter (<c>POST /v1/traces</c>)
/// subscribing to <see cref="ActivitySource"/> spans via <see cref="ActivityListener"/>.
/// Automatically bypasses system HTTP proxies for loopback/LAN collectors via <see cref="GlacierAgentHttpClientFactory"/>.
/// </summary>
public sealed class OtlpHttpTraceExporter : IDisposable
{
    private readonly OtlpTraceExporterOptions _options;
    private readonly Uri _tracesUri;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ActivityListener _listener;
    private readonly HashSet<string> _sourceNames;
    private readonly Lock _queueLock = new();
    private readonly Queue<Activity> _queue = new();

    private long _exportedSpanCount;
    private long _failedExportCount;
    private bool _disposed;

    public Uri TracesEndpoint => _tracesUri;

    /// <summary>
    /// Creates an <see cref="OtlpHttpTraceExporter"/> only when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// is configured in the environment; otherwise returns <see langword="null"/> with zero
    /// listener or HTTP client allocation overhead.
    /// </summary>
    public static OtlpHttpTraceExporter? CreateFromEnvironment(
        OtlpTraceExporterOptions? baseOptions = null,
        HttpClient? httpClient = null)
    {
        string? envEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        if (string.IsNullOrWhiteSpace(envEndpoint))
        {
            return null;
        }

        OtlpTraceExporterOptions opts = baseOptions ?? new OtlpTraceExporterOptions();
        opts.Endpoint = envEndpoint;
        return new OtlpHttpTraceExporter(opts, httpClient);
    }

    public int QueuedSpanCount
    {
        get
        {
            lock (_queueLock)
            {
                return _queue.Count;
            }
        }
    }

    public long ExportedSpanCount => Interlocked.Read(ref _exportedSpanCount);
    public long FailedExportCount => Interlocked.Read(ref _failedExportCount);

    public OtlpHttpTraceExporter(OtlpTraceExporterOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new OtlpTraceExporterOptions();
        if (_options.MaxBatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBatchSize must be positive.");
        if (_options.MaxQueueSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxQueueSize must be positive.");
        if (_options.ExportTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ExportTimeout must be positive.");

        _tracesUri = NormalizeTracesEndpoint(_options.Endpoint);
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = GlacierAgentHttpClientFactory.CreateClient(_options.ExportTimeout);
            _ownsHttpClient = true;
        }

        _sourceNames = new HashSet<string>(
            _options.ActivitySources is { Length: > 0 } ? _options.ActivitySources : ["Glacier.Agent"],
            StringComparer.Ordinal);

        _listener = new ActivityListener
        {
            ShouldListenTo = source => _sourceNames.Contains(source.Name),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = EnqueueSpan,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>
    /// Flushes all currently queued spans in batches to the configured OTLP/HTTP <c>/v1/traces</c> endpoint.
    /// Returns the number of spans successfully acknowledged by the collector.
    /// </summary>
    public async Task<int> FlushAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int sentTotal = 0;

        while (true)
        {
            List<Activity> batch;
            lock (_queueLock)
            {
                if (_queue.Count == 0) break;
                int take = Math.Min(_options.MaxBatchSize, _queue.Count);
                batch = new List<Activity>(take);
                for (int i = 0; i < take; i++)
                {
                    batch.Add(_queue.Dequeue());
                }
            }

            string payload = SerializeOtlpTracesJson(batch, _options.ServiceName, _options.ServiceVersion);
            using var request = new HttpRequestMessage(HttpMethod.Post, _tracesUri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };

            if (_options.Headers is not null)
            {
                foreach (var kv in _options.Headers)
                {
                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }

            try
            {
                using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    sentTotal += batch.Count;
                    Interlocked.Add(ref _exportedSpanCount, batch.Count);
                    Telemetry.OtlpSpansExportedCounter.Add(batch.Count);
                }
                else
                {
                    Interlocked.Increment(ref _failedExportCount);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Interlocked.Increment(ref _failedExportCount);
                if (cancellationToken.IsCancellationRequested) break;
            }
        }

        return sentTotal;
    }

    /// <summary>
    /// Serializes a list of completed <see cref="Activity"/> spans into OTLP/HTTP JSON using <see cref="Utf8JsonWriter"/>.
    /// </summary>
    public static string SerializeOtlpTracesJson(
        IReadOnlyList<Activity> spans,
        string serviceName = "glacier-agent",
        string serviceVersion = "1.12.0")
    {
        ArgumentNullException.ThrowIfNull(spans);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartArray("resourceSpans");
            w.WriteStartObject();

            w.WriteStartObject("resource");
            w.WriteStartArray("attributes");
            WriteStringAttribute(w, "service.name", serviceName);
            WriteStringAttribute(w, "service.version", serviceVersion);
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartArray("scopeSpans");
            foreach (var scopeGroup in spans.GroupBy(static s => s.Source.Name, StringComparer.Ordinal))
            {
                w.WriteStartObject();
                w.WriteStartObject("scope");
                w.WriteString("name", scopeGroup.Key);
                w.WriteEndObject();

                w.WriteStartArray("spans");
                foreach (Activity span in scopeGroup)
                {
                    WriteSpan(w, span);
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private void EnqueueSpan(Activity activity)
    {
        if (_disposed) return;
        lock (_queueLock)
        {
            while (_queue.Count >= _options.MaxQueueSize)
            {
                _queue.Dequeue();
            }
            _queue.Enqueue(activity);
        }
    }

    private static void WriteSpan(Utf8JsonWriter w, Activity span)
    {
        w.WriteStartObject();
        w.WriteString("traceId", span.TraceId.ToHexString());
        w.WriteString("spanId", span.SpanId.ToHexString());
        if (span.ParentSpanId != default)
        {
            w.WriteString("parentSpanId", span.ParentSpanId.ToHexString());
        }
        w.WriteString("name", span.DisplayName);
        w.WriteNumber("kind", MapSpanKind(span.Kind));

        long startNs = ToUnixNanoseconds(span.StartTimeUtc);
        long durationNs = (long)(span.Duration.TotalMilliseconds * 1_000_000.0);
        if (durationNs < 0) durationNs = 0;
        long endNs = startNs + durationNs;

        w.WriteString("startTimeUnixNano", startNs.ToString(CultureInfo.InvariantCulture));
        w.WriteString("endTimeUnixNano", endNs.ToString(CultureInfo.InvariantCulture));

        w.WriteStartArray("attributes");
        foreach (var tag in span.TagObjects)
        {
            WriteTagAttribute(w, tag.Key, tag.Value);
        }
        w.WriteEndArray();

        if (span.Events.Any())
        {
            w.WriteStartArray("events");
            foreach (ActivityEvent evt in span.Events)
            {
                w.WriteStartObject();
                w.WriteString("name", evt.Name);
                w.WriteString("timeUnixNano", ToUnixNanoseconds(evt.Timestamp.UtcDateTime).ToString(CultureInfo.InvariantCulture));
                w.WriteStartArray("attributes");
                foreach (var etag in evt.Tags)
                {
                    WriteTagAttribute(w, etag.Key, etag.Value);
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        w.WriteStartObject("status");
        int statusCode = span.Status switch
        {
            ActivityStatusCode.Ok => 1,
            ActivityStatusCode.Error => 2,
            _ => 0,
        };
        w.WriteNumber("code", statusCode);
        if (!string.IsNullOrEmpty(span.StatusDescription))
        {
            w.WriteString("message", span.StatusDescription);
        }
        w.WriteEndObject();

        w.WriteEndObject();
    }

    private static void WriteTagAttribute(Utf8JsonWriter w, string key, object? value)
    {
        if (value is null) return;
        w.WriteStartObject();
        w.WriteString("key", key);
        w.WriteStartObject("value");
        switch (value)
        {
            case bool b:
                w.WriteBoolean("boolValue", b);
                break;
            case int i:
                w.WriteString("intValue", i.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                w.WriteString("intValue", l.ToString(CultureInfo.InvariantCulture));
                break;
            case float f:
                if (float.IsFinite(f)) w.WriteNumber("doubleValue", f);
                else w.WriteString("stringValue", f.ToString(CultureInfo.InvariantCulture));
                break;
            case double d:
                if (double.IsFinite(d)) w.WriteNumber("doubleValue", d);
                else w.WriteString("stringValue", d.ToString(CultureInfo.InvariantCulture));
                break;
            default:
                w.WriteString("stringValue", value.ToString() ?? string.Empty);
                break;
        }
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteStringAttribute(Utf8JsonWriter w, string key, string value)
    {
        w.WriteStartObject();
        w.WriteString("key", key);
        w.WriteStartObject("value");
        w.WriteString("stringValue", value);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static int MapSpanKind(ActivityKind kind) => kind switch
    {
        ActivityKind.Server => 2,
        ActivityKind.Client => 3,
        ActivityKind.Producer => 4,
        ActivityKind.Consumer => 5,
        _ => 1, // Internal
    };

    private static long ToUnixNanoseconds(DateTime utcTime)
    {
        DateTime utc = utcTime.Kind == DateTimeKind.Utc ? utcTime : utcTime.ToUniversalTime();
        long ticksSinceEpoch = utc.Ticks - DateTime.UnixEpoch.Ticks;
        return ticksSinceEpoch * 100L;
    }

    private static Uri NormalizeTracesEndpoint(string endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        string trimmed = endpoint.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += "/v1/traces";
        }
        return new Uri(trimmed, UriKind.Absolute);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
