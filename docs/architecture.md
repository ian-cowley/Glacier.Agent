# Glacier.Agent Architecture

![Glacier.Agent Architecture Blueprint](../assets/architecture.jpg)

`Glacier.Agent` builds autonomous runtime loops, MCP messaging, vector search, tokenization, CLI dispatch, and OS process containment natively on .NET 10 without reflection (`AgentSerializationContext`, `AgentMcpJsonContext`, `AdkJsonContext`).

---

## Subsystem Topology

```mermaid
flowchart TB
    Loop["AgentExecutionEngine (IAgentChatModel + Tool Registry)"] --> Swarm["MultiAgentSwarm + ActorSupervisor + AgentActor"]
    Loop --> LLM["OpenAiService (QwenToolCallXmlParser + StreamingToolCallContentFilter) / GeminiService"]
    Loop --> Arch["ConsultArchitectTool (Escalation Gate + Cooldown Circuit Breaker)"]
    Loop --> MCP["McpServer / McpClient / McpToolAdapter (JSON-RPC 2.0)"]
    Loop --> Vec["HnswVectorIndex & IvfPqVectorIndex (AVX-512 / AVX2)"]
    Loop --> Tok["SimdRadixTrieTokenizer (AVX2 32B Child Match)"]
    Loop --> Sandbox["OsProcessSandbox (Win32 Job/AppContainer | Linux clone3/seccomp)"]
    Loop --> Sess["FileSessionProvider / MemorySessionProvider + AgentTelemetry"]
    Moat["HardwareGatedMigrationPipeline (Intake -> Planner -> Porter -> Reviewer -> Validator)"] --> Gates["IHardwareValidationGate (Compile, Target, Parity, Diff Hygiene)"]
    Moat --> Skills["IMoatSkillStore (InMemory / File + MoatLessonExtractor)"]
    Gates --> Sandbox

    style Moat fill:#1f6feb,stroke:#58a6ff,color:#ffffff
    style Gates fill:#8957e5,stroke:#bc8cff,color:#ffffff
    style Skills fill:#238636,stroke:#3fb950,color:#ffffff
```

---

## Design Guarantees

1. **AOT-Safe Serialization:** All LLM payloads (`LlmContent`, `LlmPart`), `ConsultArchitectArgs` / `ConsultArchitectResult`, MCP JSON-RPC envelopes (`McpToolCallResult`), and session transcripts serialize through compile-time `JsonSerializerContext` definitions (`AgentSerializationContext`, `AgentMcpJsonContext`, `AdkJsonContext`).
2. **Streaming XML Suppression & Surrogate Safety:** `StreamingToolCallContentFilter` holds only proper prefixes of `<tool_call>` at chunk boundaries, parses both Qwen4 XML and Qwen3 JSON fallback blocks via `QwenToolCallXmlParser`, and normalizes lone UTF-16 escapes before `JsonNode.Parse`.
3. **Bounded Architect Escalation:** `ConsultArchitectTool` caches an immutable `StaticSystemPrefix` `LlmContent` instance across calls for remote KV prefix cache hits, rejects non-escalating requests before touching the wire when `RequireEscalationTrigger` is enabled, and isolates slow/down endpoints with a half-open probe circuit breaker (`CircuitBreakerFailureThreshold`, `CircuitBreakerCooldown`).
4. **Thread-Safe Actor & Index Access:** `AgentActor` isolates mailbox state per actor using bounded `Channel` queues, while `HnswVectorIndex` coordinates concurrent reads and writes safely for span-based searches.
5. **Fail-Closed OS Containment:** `OsProcessSandbox` validates positive memory/process caps up front, restricts environment variable propagation (`s_fallbackEnvAllowlist`), caps captured output at `4 MB`, and enforces native OS namespace/Job isolation rather than silently falling back when isolation is required.
6. **Hardware-Gated Migration & Compounding Skill Loop:** `HardwareGatedMigrationPipeline` composes `SequentialAgent`, `LoopAgent`, `VerificationCircuitBreaker`, and `CompositeHardwareGateHook` with zero reflection. `MoatLessonExtractor` distills validated failure-to-fix patterns into `IMoatSkillStore` via `AdkJsonContext`.
