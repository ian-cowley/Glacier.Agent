using System.Text;
using Glacier.Agent.Mcp;
using Glacier.Agent.Runtime;
using Glacier.Agent.Tokenizer;
using Glacier.Agent.VectorIdx;

Console.WriteLine("=== Glacier.Agent Offline Subsystem Demo ===");

// 1. Compressed SIMD radix-trie tokenizer round-trip
var tokenizer = SimdRadixTrieTokenizer.CreateDefault();
const string sampleText = "Glacier.Agent coordinates zero-reflection MCP tools and HNSW search.";
byte[] utf8 = Encoding.UTF8.GetBytes(sampleText);
Span<int> tokens = stackalloc int[256];
int tokenCount = tokenizer.Encode(utf8, tokens);

Span<byte> decoded = stackalloc byte[256];
int byteCount = tokenizer.Decode(tokens[..tokenCount], decoded);
string roundTrip = Encoding.UTF8.GetString(decoded[..byteCount]);
Console.WriteLine($"[Tokenizer] Encoded {utf8.Length} bytes -> {tokenCount} tokens; round-trip match: {roundTrip == sampleText}");

// 2. In-process HNSW vector index search
using var hnsw = new HnswVectorIndex(dimension: 4, DistanceMetric.Cosine, m: 16, efConstruction: 64, efSearch: 32);
hnsw.Add(1001, new float[] { 1.0f, 0.0f, 0.0f, 0.0f });
hnsw.Add(1002, new float[] { 0.0f, 1.0f, 0.0f, 0.0f });
hnsw.Add(1003, new float[] { 0.8f, 0.2f, 0.0f, 0.0f });

Span<long> hitIds = stackalloc long[2];
Span<float> hitDistances = stackalloc float[2];
int hits = hnsw.Search(new float[] { 0.95f, 0.05f, 0.0f, 0.0f }, hitIds, hitDistances, topK: 2);
Console.WriteLine($"[HNSW] Top hit: id={hitIds[0]}, dist={hitDistances[0]:F4} (returned {hits} hits)");

// 3. Zero-reflection in-memory MCP server + client over Native AOT JSON-RPC 2.0
var (clientTransport, serverTransport) = InMemoryMcpTransport.CreateConnectedPair();
await using var server = new McpServer(serverTransport, name: "glacier-agent-demo", version: "1.0.0");

var ledgerTool = DelegateAgentTool.Create(
    name: "status_check",
    description: "Returns local subsystem readiness.",
    parameterJsonSchema: """{"type":"object","properties":{"component":{"type":"string"}}}""",
    handler: args => $"{{\"ok\":true,\"args\":{args}}}");

server.RegisterTool(ledgerTool);
server.Start();

await using var client = new McpClient(clientTransport);
client.Start();
await client.InitializeAsync();
McpToolCallResult result = await client.CallToolAsync("status_check", """{"component":"hnsw"}""");
Console.WriteLine($"[MCP] status_check -> isError={result.IsError}, text={result.Content[0].Text}");
