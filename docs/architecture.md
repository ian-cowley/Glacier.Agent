# Glacier.Agent Architecture

![Glacier.Agent Architecture Blueprint](../assets/architecture.jpg)

`Glacier.Agent` builds autonomous runtime loops, MCP messaging, vector search, tokenization, CLI dispatch, and OS process containment natively on .NET 10 without reflection (`AgentSerializationContext`, `AgentMcpJsonContext`, `AdkJsonContext`).

---

## Subsystem Topology

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
flowchart TB
    Loop["AgentExecutionEngine (IAgentChatModel + Tool Registry)"] --> Swarm["MultiAgentSwarm + ActorSupervisor + AgentActor"]
    Loop --> LLM["OpenAiService (QwenToolCallXmlParser + StreamingToolCallContentFilter) / GeminiService"]
    Loop --> Arch["ConsultArchitectTool (Escalation Gate + Cooldown Circuit Breaker)"]
    Loop --> MCP["McpServer / McpClient / McpToolAdapter (JSON-RPC 2.0)"]
    Loop --> Vec["HnswVectorIndex & IvfPqVectorIndex (AVX-512 / AVX2)"]
    Loop --> Tok["SimdRadixTrieTokenizer (AVX2 32B Child Match)"]
    Loop --> Sandbox["OsProcessSandbox (Win32 Job/AppContainer | Linux clone3/seccomp | macOS Seatbelt)"]
    Loop --> Sess["FileSessionProvider / MemorySessionProvider + AgentTelemetry"]
    Moat["HardwareGatedMigrationPipeline (Intake -> Planner -> Porter -> Reviewer -> Validator)"] --> Gates["IHardwareValidationGate (Compile, Target, Parity, Diff Hygiene)"]
    Moat --> Skills["IMoatSkillStore (InMemory / File + MoatLessonExtractor)"]
    Gates --> Sandbox

    style Moat fill:#181a20,stroke:#06b6d4,stroke-width:1.5px,color:#e5e7eb
    style Gates fill:#1e2028,stroke:#22d3ee,stroke-width:1.5px,color:#e5e7eb
    style Skills fill:#131419,stroke:#0891b2,stroke-width:1.5px,color:#e5e7eb
```

---

## Design Guarantees

1. **AOT-Safe Serialization:** All LLM payloads (`LlmContent`, `LlmPart`), `ConsultArchitectArgs` / `ConsultArchitectResult`, MCP JSON-RPC envelopes (`McpToolCallResult`), and session transcripts serialize through compile-time `JsonSerializerContext` definitions (`AgentSerializationContext`, `AgentMcpJsonContext`, `AdkJsonContext`).
2. **Streaming XML Suppression & Surrogate Safety:** `StreamingToolCallContentFilter` holds only proper prefixes of `<tool_call>` at chunk boundaries, parses both Qwen4 XML and Qwen3 JSON fallback blocks via `QwenToolCallXmlParser`, and normalizes lone UTF-16 escapes before `JsonNode.Parse`.
3. **Bounded Architect Escalation:** `ConsultArchitectTool` caches an immutable `StaticSystemPrefix` `LlmContent` instance across calls for remote KV prefix cache hits, rejects non-escalating requests before touching the wire when `RequireEscalationTrigger` is enabled, and isolates slow/down endpoints with a half-open probe circuit breaker (`CircuitBreakerFailureThreshold`, `CircuitBreakerCooldown`).
4. **Thread-Safe Actor & Index Access:** `AgentActor` isolates mailbox state per actor using bounded `Channel` queues, while `HnswVectorIndex` coordinates concurrent reads and writes safely for span-based searches.
5. **Fail-Closed OS Containment:** `OsProcessSandbox` validates positive memory/process caps up front, restricts environment variable propagation (`s_fallbackEnvAllowlist`), caps captured output at `4 MB`, and enforces native OS containment (Win32 Job/AppContainer, Linux `clone3`/`seccomp-bpf`, or macOS `libglacier_sandbox.dylib` Seatbelt SBPL) rather than silently falling back when isolation is required.
6. **Hardware-Gated Migration & Compounding Skill Loop:** `HardwareGatedMigrationPipeline` composes `SequentialAgent`, `LoopAgent`, `VerificationCircuitBreaker`, and `CompositeHardwareGateHook` with zero reflection. `MoatLessonExtractor` distills validated failure-to-fix patterns into `IMoatSkillStore` via `AdkJsonContext`.
