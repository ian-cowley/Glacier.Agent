![Glacier.Agent Banner](assets/banner.jpg)

# Glacier.Agent

[![NuGet CI](https://github.com/ian-cowley/Glacier.Agent/actions/workflows/publish-nuget.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Agent/actions/workflows/publish-nuget.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)
![NativeAOT](https://img.shields.io/badge/NativeAOT-Compatible-brightgreen.svg)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Agent` is a pure C# autonomous agent runtime library for .NET 10+ with full Native AOT and trimmer compatibility. It pairs an LLM tool-execution loop and multi-agent actor swarm with an OS-isolated process sandbox, compressed SIMD radix-trie tokenizer, in-process HNSW and IVF-PQ vector indexing, source-generated MCP client/server transport, and disk session storage.

---

## Install

```bash
dotnet add package Glacier.Agent
```

Or build and test from source:

```bash
git clone https://github.com/ian-cowley/Glacier.Agent.git
cd Glacier.Agent
dotnet test Glacier.Agent.slnx -c Release
```

---

## Quick Start

Tokenize UTF-8 text and index embeddings in-process:

```csharp
using System.Text;
using Glacier.Agent.Tokenizer;
using Glacier.Agent.VectorIdx;

var tokenizer = SimdRadixTrieTokenizer.CreateDefault();
byte[] utf8 = Encoding.UTF8.GetBytes("public sealed class AgentEngine { }");
Span<int> tokens = stackalloc int[128];
int count = tokenizer.Encode(utf8, tokens);

using var hnsw = new HnswVectorIndex(dimension: 128, DistanceMetric.Cosine, m: 16, efConstruction: 64, efSearch: 32);
hnsw.Add(id: 1001, vectorSpan);
Span<long> hitIds = stackalloc long[10];
Span<float> hitDistances = stackalloc float[10];
int hits = hnsw.Search(querySpan, hitIds, hitDistances, topK: 10);
```

Run an autonomous tool loop or attach an in-memory/stdio MCP server:

```csharp
using Glacier.Agent.Mcp;
using Glacier.Agent.Runtime;

using var engine = new AgentExecutionEngine("coordinator", chatModel);
engine.RegisterTool(DelegateAgentTool.Create("calculator", "Math evaluator", "{}", args => "42"));
AgentResponse final = await engine.ExecuteLoopAsync("session-1", "Compute 6 * 7", maxSteps: 6);

var (clientTransport, serverTransport) = InMemoryMcpTransport.CreateConnectedPair();
await using var server = new McpServer(serverTransport);
server.RegisterTool(new McpTool("fetch_data", "Fetches record"), (args, ct) =>
    ValueTask.FromResult(McpToolCallResult.Success("{\"status\":\"ok\"}")));
server.Start();

await using var client = new McpClient(clientTransport);
await client.InitializeAsync();
var toolResult = await client.CallToolAsync("fetch_data", "{}");
```

---

## What You Can Do

- **Autonomous Loops, Escalation & Actor Swarms (`Glacier.Agent.Runtime`, `Tools`):** Run multi-step `IAgentChatModel` tool loops (`AgentExecutionEngine`), escalate blockers via Native AOT `ConsultArchitectTool` (`ConsultArchitectOptions` with circuit-breaker & escalation predicates), isolate message-driven `AgentActor` loops under `ActorSupervisor`, and coordinate agents through `MultiAgentSwarm`.
- **Hardware-Gated MOAT Pipelines (`Glacier.Agent.Workflows`, `Verification`):** Orchestrate `Intake -> Planner -> Porter -> Reviewer -> HardwareValidator` loops with `HardwareGatedMigrationPipeline`. Validate real builds, Wave32/Wave64 targets, numerical parity, and minimal-diff hygiene through `IHardwareValidationGate` and `IMoatSkillStore`.
- **LLM Clients, Sessions & Telemetry (`Llm`, `Sessions`, `Telemetry`):** Call OpenAI-compatible or Gemini APIs (`OpenAiService`, `GeminiService`, `LlmServiceChatModel`) with streaming Qwen4 `<tool_call>` XML suppression/extraction (`StreamingToolCallContentFilter` / `QwenToolCallXmlParser`), balanced JSON extraction, and RFC 8259 surrogate-pair sanitization; persist conversation transcripts (`FileSessionProvider`, `MemorySessionProvider`) and emit OpenTelemetry spans (`AgentTelemetry`).
- **OS Process Sandboxing (`Glacier.Agent.Sandbox`):** Execute untrusted tools inside Win32 Job Objects / AppContainer on Windows and `clone3`/`unshare` namespaces + `pivot_root` + `seccomp-bpf` on Linux (failing closed when namespace isolation is required on unsupported hosts).
- **MCP, CLI & Vector Subsystems:** Connect MCP tools without reflection (`McpClient`, `McpServer`, `McpToolAdapter`), build Native AOT command parsers (`CliApp`), tokenize with AVX2 radix tries (`SimdRadixTrieTokenizer`), and search `HnswVectorIndex` / `IvfPqVectorIndex`.

---

## Platform & Compatibility

- **Runtime:** .NET 10 (`net10.0`), `IsAotCompatible=true`, `EnableTrimAnalyzer=true`.
- **Sandboxing:** Native Windows (`WindowsSandboxBackend`) and Linux (`LinuxSandboxBackend`); non-Windows/non-Linux hosts throw `PlatformNotSupportedException` when `EnableNamespaceIsolation` is enabled.

---

## Benchmarks

Measured in `Release` on Windows 11 with an AMD Ryzen AI 9 HX 370 (Zen 5, AVX-512). Reproduce with `dotnet run --project benchmarks/Glacier.Agent.Benchmarks/Glacier.Agent.Benchmarks.csproj -c Release`:

| Component | Workload | Throughput | Mean Latency |
| :--- | :--- | ---: | ---: |
| `SimdRadixTrieTokenizer.Encode` | 1,000,000 iterations (209 tokens/iter) | 276,185,271 tokens/s | 756 ms total |
| `CliApp.Run` | Cold / warm dispatch (`200,000` iters) | 1,037,239 dispatches/s | 2.369 ms cold |
| `HnswVectorIndex.Search` | `5,000` 128-dim vectors, `topK=10` | 60,210 queries/s | 16.6 us/query |
| `IvfPqVectorIndex.Search` | `5,000` 128-dim vectors, `topK=10` | 19,948 queries/s | 50.1 us/query |
| `AgentActor.TrySend` | `500,000` mailbox messages | 15,310,606 msgs/s | — |
| `QwenToolCallXmlParser.ExtractToolCalls` | 2-call XML + JSON payload | 313,056 ops/s | 3.194 us/op |
| `StreamingToolCallContentFilter` | 10 split chunks/message | 4,917,001 chunks/s | 203.4 ns/chunk |
| `ConsultArchitectTool` fast paths | Escalation skip / circuit open | 1.35M / 1.31M calls/s | 0.742 / 0.763 us |
| `NumericalParityGate.ComputeMetrics` | `4,096`-float parity check (BDN `56 B` alloc) | 80,143 checks/s | 4.851 us (BDN) |
| `HardwareGatedMigrationPipeline` | Full 5-role pipeline + gates + skill store | 16,032 runs/s | 31.578 us (BDN) |

See [the full benchmark suite](docs/benchmarks.md) for reproduction commands and hardware specifications.

---

## Documentation

- [User Manual Index](docs/manual.md)
  - [Agent Runtime, LLM Services & MCP](docs/manual/runtime-and-mcp.md)
  - [OS Sandbox, Vector Indexing, Tokenizer & CLI](docs/manual/sandbox-and-indexing.md)
- [Architecture](docs/architecture.md) — Runtime topology, mailbox supervision, sandbox guarantees, and AOT serialization
- [Benchmarks](docs/benchmarks.md) — Workstation specs and empirical Release metrics
- [Changelog](CHANGELOG.md) — Version history (`v1.10.0`)

---

## License & Credits

Licensed under the [MIT License](LICENSE).

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
