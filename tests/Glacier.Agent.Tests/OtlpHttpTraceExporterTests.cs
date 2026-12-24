using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Glacier.Agent.Tests;

public sealed class OtlpHttpTraceExporterTests
{
    [Fact]
    public async Task Exporter_CapturesSpansAndPostsValidOtlpJsonToPort4318()
    {
        string sourceName = $"Glacier.Agent.Test.{Guid.NewGuid():N}";
        using var source = new ActivitySource(sourceName);

        Uri? capturedUri = null;
        string? capturedMediaType = null;
        string? capturedBody = null;
        string? capturedHeader = null;

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedMediaType = req.Content?.Headers.ContentType?.MediaType;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            if (req.Headers.TryGetValues("x-glacier-test", out var vals))
            {
                capturedHeader = string.Join(",", vals);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var httpClient = new HttpClient(handler);
        using var exporter = new OtlpHttpTraceExporter(new OtlpTraceExporterOptions
        {
            Endpoint = "http://127.0.0.1:4318",
            ServiceName = "glacier-unit-test",
            ServiceVersion = "1.12.0",
            ActivitySources = [sourceName],
            Headers = new() { ["x-glacier-test"] = "ok" },
        }, httpClient);

        using (Activity? act = source.StartActivity("test.agent.run", ActivityKind.Internal))
        {
            Assert.NotNull(act);
            act!.SetTag("agent.name", "worker");
            act.SetTag("agent.turn", 3);
            act.SetTag("agent.escalated", true);
            act.SetTag("agent.score", 0.95);
            act.AddEvent(new ActivityEvent("lead_worker.escalation"));
            act.SetStatus(ActivityStatusCode.Error, "simulated error");
        }

        Assert.Equal(1, exporter.QueuedSpanCount);
        int exported = await exporter.FlushAsync();

        Assert.Equal(1, exported);
        Assert.Equal(0, exporter.QueuedSpanCount);
        Assert.Equal(1, exporter.ExportedSpanCount);
        Assert.Equal(0, exporter.FailedExportCount);
        Assert.Equal(new Uri("http://127.0.0.1:4318/v1/traces"), capturedUri);
        Assert.Equal("application/json", capturedMediaType);
        Assert.Equal("ok", capturedHeader);
        Assert.NotNull(capturedBody);

        using JsonDocument doc = JsonDocument.Parse(capturedBody!);
        JsonElement resourceSpan = doc.RootElement.GetProperty("resourceSpans")[0];
        JsonElement scopeSpan = resourceSpan.GetProperty("scopeSpans")[0];
        Assert.Equal(sourceName, scopeSpan.GetProperty("scope").GetProperty("name").GetString());

        JsonElement span = scopeSpan.GetProperty("spans")[0];
        Assert.Equal("test.agent.run", span.GetProperty("name").GetString());
        Assert.Equal(32, span.GetProperty("traceId").GetString()!.Length);
        Assert.Equal(16, span.GetProperty("spanId").GetString()!.Length);
        Assert.Equal(2, span.GetProperty("status").GetProperty("code").GetInt32());
        Assert.Equal("simulated error", span.GetProperty("status").GetProperty("message").GetString());
        Assert.True(span.GetProperty("attributes").GetArrayLength() >= 4);
        Assert.Equal("lead_worker.escalation", span.GetProperty("events")[0].GetProperty("name").GetString());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }
}
