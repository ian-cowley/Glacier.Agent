![Glacier.Agent Banner](assets/banner.jpg)

# Glacier.Agent

[![NuGet CI](https://github.com/ian-cowley/Glacier.Agent/actions/workflows/publish-nuget.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Agent/actions/workflows/publish-nuget.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-06b6d4.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Agent` (`v1.12.0`) is an autonomous agent runtime library for `.NET 10+` that puts tool execution, multi-agent coordination, vector recall, tokenization, MCP transport, and OS process sandboxing inside one library. You can run deterministic tool loops, connect stdio or in-memory MCP servers, and isolate untrusted tool processes without juggling Python frameworks or Node sidecars.

Every subsystem avoids reflection and compiles cleanly under Native AOT (`IsAotCompatible=true`, `EnableTrimAnalyzer=true`), backed by source-generated JSON (`AgentSerializationContext`, `AgentMcpJsonContext`, `AdkJsonContext`). Hot paths stay compact in memory: `SimdRadixTrieTokenizer` encodes at `276M tokens/s` with AVX2, `HnswVectorIndex` queries `60.2k QPS` on stack buffers, and `OsProcessSandbox` enforces Win32 Job Objects/AppContainer, Linux `clone3`/`seccomp-bpf`, or macOS Seatbelt SBPL (`libglacier_sandbox.dylib`) isolation fail-closed.

![Glacier.Agent Architecture](assets/architecture.jpg)

## Quick Start

```bash
dotnet add package Glacier.Agent
```

Run an autonomous tool loop and wire an in-memory MCP tool server:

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

## Capabilities & Highlights

- **Tool Loops, Swarms & Multimodal Tools (`Runtime`, `Tools`):** Drive multi-step `IAgentChatModel` loops (`AgentExecutionEngine`), isolate mailbox actors (`AgentActor`, `ActorSupervisor`, `MultiAgentSwarm`), invoke local OpenAI-compatible media servers via `LocalMediaToolSuite` (`generate_image`, `speak_text`, `transcribe_audio`, `embed_media`), and gate architect escalation via `ConsultArchitectTool` (`0.742 us` skip fast-path).
- **Hardware-Gated MOAT Pipelines (`Workflows`, `Verification`):** Run 5-role `HardwareGatedMigrationPipeline` loops guarded by `SandboxCompileGate`, `TargetArchitectureGate`, `NumericalParityGate`, `MinimalDiffHygieneGate`, and `IMoatSkillStore`.
- **LLM Clients, Inline Media & Proxy Isolation (`Llm`, `Sessions`, `Telemetry`):** Call OpenAI-compatible or Gemini APIs with AOT `LlmInlineData`/`LlmPart.InlineData` binary attachments, streaming `<tool_call>` XML extraction (`QwenToolCallXmlParser`, `203.4 ns/chunk`), surrogate-pair repair, automatic loopback/LAN `HTTP_PROXY` bypass (`GlacierAgentHttpClientFactory` in `OpenAiService` and `StrixTeamClient`), disk session logs (`FileSessionProvider`), and OpenTelemetry spans (`AgentTelemetry`, `OtlpHttpTraceExporter` over OTLP/HTTP `:4318`).
- **Declarative Recipes, Lead/Worker Escalation & Search Guardrails (`Recipes`, `Workflows`, `Verification`):** Load Git-versioned YAML/JSON `AgentRecipe` workflows (`AgentRecipeLoader`), run auto-escalating `LeadWorkerAgent` topologies (Lead planning + automatic re-plan after consecutive worker errors), wrap agents with `ChecklistFirstAgent` (acceptance checklist before execution + remediation), benchmark skill/rule overhead with `BenchSlipHarness`, and lint search queries for hypothesis leakage (`SearchSmugglingLinter`).
- **OS Sandboxing, MCP, Tokenizer & Vectors:** Isolate untrusted subprocesses (`OsProcessSandbox` across Windows Job Objects/AppContainer, Linux `clone3`/`seccomp-bpf`, and macOS Seatbelt SBPL `libglacier_sandbox.dylib`), bridge reflection-free MCP tools (`McpClient`, `McpServer`), encode UTF-8 via `SimdRadixTrieTokenizer`, and search `HnswVectorIndex` / `IvfPqVectorIndex`.

## Benchmarks

Measured in `Release` on AMD Ryzen AI 9 HX 370 (Windows 11, `.NET 10.0.15`) and Apple M6 (`macOS 27.3.0`, `.NET 10.0.16` `Arm64`):

| Component | Workload | Throughput | Latency |
| :--- | :--- | ---: | ---: |
| `SimdRadixTrieTokenizer.Encode` | `1,000,000` iters (`209` tokens/iter) | `276,185,271 tokens/s` | `756 ms` total |
| `AgentActor.TrySend` | `500,000` mailbox messages | `15,310,606 msgs/s` | — |
| `StreamingToolCallContentFilter` | `10` split chunks/message | `4,917,001 chunks/s` | `203.4 ns/chunk` |
| `HnswVectorIndex.Search` | `5,000` 128D vectors, `topK=10` | `60,210 queries/s` | `16.6 us/query` |
| `HardwareGatedMigrationPipeline` | 5-role loop + gates + skill store | `16,032 runs/s` | `31.578 us` (BDN) |
| `OsProcessSandbox` (`MacOsSandboxBackend`) | Apple M6 Seatbelt SBPL `/usr/bin/true` (`10` runs) | `macOS:seatbelt(fs,net)+setpgid+rlimit(core)` | **14.88 ms** median (`16.41 ms` p95) |

## Go Deeper

- [Getting Started Tutorial](docs/tutorials/01_getting_started.md) — First tokenizer, HNSW index, and in-memory MCP server
- [User Manual Index](docs/manual.md) — [Runtime, LLM Services & MCP](docs/manual/runtime-and-mcp.md) · [OS Sandbox, Vector Indexing, Tokenizer & CLI](docs/manual/sandbox-and-indexing.md)
- [MCP Transport & Server Setup](docs/mcp.md) — Stdio and in-memory JSON-RPC 2.0 servers, `mcp_config.json`, and `McpToolAdapter`
- [Architecture](docs/architecture.md) — Subsystem topology, mailbox supervision, sandbox guarantees, and AOT serialization
- [Benchmarks](docs/benchmarks.md) — Workstation specs and full BenchmarkDotNet metrics
- [Sample Demo](samples/Glacier.Agent.Demo/Program.cs) · [Changelog](CHANGELOG.md)

## Part of the Glacier Ecosystem

`Glacier.Agent` anchors agent orchestration in the **[Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem)** and composes directly with sibling libraries:

- [Glacier.MemEx](https://github.com/ian-cowley/Glacier.MemEx) — ACT-R episodic memory and sleep consolidation for long-running agents
- [Glacier.Clavier](https://github.com/ian-cowley/Glacier.Clavier) — Sub-millisecond System-1 routing and conformal escalation before calling an LLM
- [Glacier.Rag](https://github.com/ian-cowley/Glacier.Rag) — In-process vector + knowledge-graph retrieval
- [Glacier.Cli](https://github.com/ian-cowley/Glacier.Cli) — `glacier agent` terminal runner wired to `AgentExecutionEngine`

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · Developed with Antigravity (Google DeepMind) and Claude · [MIT License](LICENSE)

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
