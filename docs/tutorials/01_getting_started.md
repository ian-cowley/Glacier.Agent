# Tutorial 01: Getting Started with Glacier.Agent

Build an in-process `.NET 10` agent tool loop backed by an in-memory Model Context Protocol (MCP) server and zero-allocation vector search.

## What You Build

You create a console app that registers a C# delegate tool on `AgentExecutionEngine`, connects an `McpServer` and `McpClient` over an in-memory stream pair, and indexes embeddings with `HnswVectorIndex`.

## Step 1: Create the Project

```powershell
dotnet new console -n AgentQuickstart
cd AgentQuickstart
dotnet add package Glacier.Agent
```

## Step 2: Run an In-Memory MCP Server and HNSW Vector Index

Copy this code into `Program.cs` to exercise the zero-reflection MCP transport, SIMD radix-trie tokenizer, and `HnswVectorIndex` without external LLM keys:

```csharp
using System.Text;
using Glacier.Agent.Mcp;
using Glacier.Agent.Tokenizer;
using Glacier.Agent.VectorIdx;

// 1. Tokenize UTF-8 bytes with AVX2 radix-trie compression
var tokenizer = SimdRadixTrieTokenizer.CreateDefault();
byte[] utf8 = Encoding.UTF8.GetBytes("Glacier.Agent runs tools inside isolated processes.");
Span<int> tokenIds = stackalloc int[128];
int tokenCount = tokenizer.Encode(utf8, tokenIds);
Console.WriteLine($"Encoded {tokenCount} tokens.");

// 2. Index and search embeddings in-process
using var hnsw = new HnswVectorIndex(dimension: 4, DistanceMetric.Cosine, m: 16, efConstruction: 64, efSearch: 32);
float[] v1 = [1f, 0f, 0f, 0f];
float[] v2 = [0f, 1f, 0f, 0f];
hnsw.Add(1001, v1);
hnsw.Add(1002, v2);

Span<long> hitIds = stackalloc long[2];
Span<float> hitDistances = stackalloc float[2];
int found = hnsw.Search(v1, hitIds, hitDistances, topK: 2);
Console.WriteLine($"Top vector hit: id={hitIds[0]}, dist={hitDistances[0]:F4} (found={found})");

// 3. Connect an in-memory MCP server and client with Native AOT JSON-RPC 2.0
var (clientTransport, serverTransport) = InMemoryMcpTransport.CreateConnectedPair();
await using var server = new McpServer(serverTransport);
server.RegisterTool(
    new McpTool("utc_time", "Returns the current UTC timestamp"),
    (args, ct) => ValueTask.FromResult(McpToolCallResult.Success($"{{\"utc\":\"{DateTimeOffset.UtcNow:O}\"}}")));
server.Start();

await using var client = new McpClient(clientTransport);
await client.InitializeAsync();
McpToolCallResult toolResult = await client.CallToolAsync("utc_time", "{}");
Console.WriteLine($"MCP result: {toolResult.Content[0].Text}");
```

## Step 3: Run the Program and Sample Demo

```powershell
dotnet run -c Release
```

You can also run the offline subsystem demo directly from the repository:

```powershell
dotnet run --project samples/Glacier.Agent.Demo/Glacier.Agent.Demo.csproj -c Release
```

When connecting to a live OpenAI-compatible or Gemini model, wrap `OpenAiService` or `GeminiService` in `LlmServiceChatModel` and pass it to `new AgentExecutionEngine("coordinator", chatModel)` with `DelegateAgentTool` or `McpToolAdapter`.

## Next Steps

- Read [MCP Transport & Server Setup](../mcp.md) for stdio `StreamMcpTransport`, `mcp_config.json`, and `McpToolAdapter`.
- Read the [Runtime, LLM Services & MCP Manual](../manual/runtime-and-mcp.md) for `AgentExecutionEngine`, `AgentActor`, `MultiAgentSwarm`, `ConsultArchitectTool`, and `HardwareGatedMigrationPipeline`.
- Read the [Sandbox, Vector Indexing, Tokenizer & CLI Manual](../manual/sandbox-and-indexing.md) for Win32 Job / Linux `clone3` + `seccomp-bpf` isolation.
- Review [Architecture](../architecture.md) for Native AOT serialization contexts and fail-closed sandbox guarantees.
- Inspect the [Sample Demo Source](../../samples/Glacier.Agent.Demo/Program.cs).
