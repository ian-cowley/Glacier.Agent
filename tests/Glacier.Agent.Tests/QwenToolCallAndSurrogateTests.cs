namespace Glacier.Agent.Tests;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Runtime;
using Xunit;

public sealed class QwenToolCallAndSurrogateTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_fn(request));
    }

    private sealed class DummyTool : Glacier.Agent.Tools.ITool
    {
        public string Name => "read_file";
        public string Description => "Reads a file";
        public System.Text.Json.Nodes.JsonNode GetParametersSchema() =>
            System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"limit\":{\"type\":\"integer\"}}}")!;
        public Task<string> ExecuteAsync(string arguments) => Task.FromResult("{}");
    }

    [Fact]
    public async Task OpenAiService_StreamGenerateContentAsync_SuppressesSplitXmlToolCallAndEmitsStructuredCall()
    {
        // Split <tool_call> and </tool_call> across token deltas + split UTF-8 multi-byte sequence across SSE stream bytes!
        string sse =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Checking file <to\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ol_call>\\n<function=read_file>\\n<parameter=path>\\nREADME.md\\n</parameter>\\n<parameter=limit>\\n42\\n</parameter>\\n</function>\\n</to\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ol_call> Done 😀\"}}]}\n\n" +
            "data: [DONE]\n\n";

        byte[] sseBytes = Encoding.UTF8.GetBytes(sse);
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(sseBytes)
        });
        using var client = new HttpClient(handler);
        var service = new OpenAiService("http://127.0.0.1:8086", httpClient: client);

        var req = new LlmRequest
        {
            Model = "qwen4-35b-a3b",
            Contents = { LlmContent.User("Read README.md") },
            Tools = { new DummyTool() }
        };

        var prose = new StringBuilder();
        var calls = new List<LlmFunctionCall>();

        await foreach (var chunk in service.StreamGenerateContentAsync(req))
        {
            if (!string.IsNullOrEmpty(chunk.Content))
                prose.Append(chunk.Content);
            if (chunk.FunctionCalls is { Count: > 0 })
                calls.AddRange(chunk.FunctionCalls);
        }

        Assert.Equal("Checking file  Done 😀", prose.ToString());
        Assert.Single(calls);
        Assert.Equal("read_file", calls[0].Name);
        Assert.Equal("README.md", calls[0].Args?["path"]?.GetValue<string>());
        Assert.Equal(42L, calls[0].Args?["limit"]?.GetValue<long>());
    }

    [Fact]
    public async Task OpenAiService_StreamGenerateContentAsync_DecodesRfc8259SurrogatePairsAndSurvivesLoneSurrogates()
    {
        // Chunk 1: valid RFC 8259 surrogate pair \uD83D\uDE00 + trailing lone surrogate \uD800
        // Chunk 2: surrogate pair split across tool_calls[].function.arguments deltas
        string sse =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hi \\uD83D\\uDE00 \\uD800\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"\\\\uD83D\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\\uDE80.md\\\"}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });
        using var client = new HttpClient(handler);
        var service = new OpenAiService("http://127.0.0.1:8086", httpClient: client);

        var req = new LlmRequest
        {
            Model = "qwen4-35b-a3b",
            Contents = { LlmContent.User("emoji") },
            Tools = { new DummyTool() }
        };

        var prose = new StringBuilder();
        var calls = new List<LlmFunctionCall>();

        await foreach (var chunk in service.StreamGenerateContentAsync(req))
        {
            if (!string.IsNullOrEmpty(chunk.Content))
                prose.Append(chunk.Content);
            if (chunk.FunctionCalls is { Count: > 0 })
                calls.AddRange(chunk.FunctionCalls);
        }

        Assert.Equal("Hi 😀 \uFFFD", prose.ToString());
        Assert.Single(calls);
        Assert.Equal("🚀.md", calls[0].Args?["path"]?.GetValue<string>());
    }

    [Fact]
    public void AgentExecutionEngine_ParseModelOrStructuredDirective_SupportsQwen4XmlAndBalancedTrailingBraces()
    {
        string raw = "reasoning text\n</think>\n<tool_call>\n<function=search>\n<parameter=query>\nhello } world\n</parameter>\n</function>\n</tool_call>";
        var decision = AgentExecutionEngine.ParseModelOrStructuredDirective(raw, isRawModelOutput: true);

        Assert.False(decision.IsCompleted);
        Assert.Equal("search", decision.ToolName);
        using var doc = JsonDocument.Parse(decision.ToolArgumentsJson!);
        Assert.Equal("hello } world", doc.RootElement.GetProperty("query").GetString());

        // Balanced JSON extraction ignores trailing stray '}' outside object
        var balanced = QwenToolCallXmlParser.TryParseJsonBalanced("{\"a\":1,\"b\":\"}\"} trailing }");
        Assert.NotNull(balanced);
        Assert.Equal(1, balanced!["a"]!.GetValue<int>());
        Assert.Equal("}", balanced["b"]!.GetValue<string>());
    }
}
