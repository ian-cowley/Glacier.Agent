# Glacier.Agent Architecture

![Glacier.Agent Architecture Blueprint](../assets/architecture.jpg)

`Glacier.Agent` builds autonomous runtime loops, MCP messaging, vector search, tokenization, CLI dispatch, and OS process containment natively on .NET 10 without reflection (`AgentSerializationContext`, `AgentMcpJsonContext`, `AdkJsonContext`).

---

## Subsystem Topology

```mermaid
flowchart TB
    Loop["AgentExecutionEngine (IAgentChatModel + Tool Registry)"] --> Swarm["MultiAgentSwarm + ActorSupervisor + AgentActor"]
    Loop --> MCP["McpServer / McpClient / McpToolAdapter (JSON-RPC 2.0)"]
    Loop --> Vec["HnswVectorIndex & IvfPqVectorIndex (AVX-512 / AVX2)"]
    Loop --> Tok["SimdRadixTrieTokenizer (AVX2 32B Child Match)"]
    Loop --> Sandbox["OsProcessSandbox (Win32 Job/AppContainer | Linux clone3/seccomp)"]
    Loop --> Sess["FileSessionProvider / MemorySessionProvider + AgentTelemetry"]
```

---

## Design Guarantees

1. **AOT-Safe Serialization:** All LLM payloads (`LlmContent`, `LlmPart`), MCP JSON-RPC envelopes (`McpToolCallResult`), and session transcripts serialize through compile-time `JsonSerializerContext` definitions.
2. **Thread-Safe Actor & Index Access:** `AgentActor` isolates mailbox state per actor using bounded `Channel` queues, while `HnswVectorIndex` coordinates concurrent reads and writes safely for span-based searches.
3. **Fail-Closed OS Containment:** `OsProcessSandbox` validates positive memory/process caps up front, restricts environment variable propagation (`s_fallbackEnvAllowlist`), caps captured output at `4 MB`, and enforces native OS namespace/Job isolation rather than silently falling back when isolation is required.
