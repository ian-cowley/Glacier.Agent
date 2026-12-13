# Glacier.Agent — Runtime, LLM Services & MCP Manual

---

## 1. Execution Engine (`AgentExecutionEngine`)

`Glacier.Agent.Runtime.AgentExecutionEngine` drives iterative tool-calling loops against any `IAgentChatModel`:

```csharp
using Glacier.Agent.Runtime;

using var engine = new AgentExecutionEngine("coordinator", chatModel);
engine.RegisterTool(DelegateAgentTool.Create(
    name: "clock",
    description: "Returns UTC time",
    parametersJsonSchema: "{}",
    handler: _ => DateTimeOffset.UtcNow.ToString("O")));

AgentResponse final = await engine.ExecuteLoopAsync("session-1", "What time is it?", maxSteps: 6);
```

Tool invocation supports both structured JSON (`{"tool":"...","arguments":{...}}`) and inline `<|tool_call|>` directives handled via `AgentToolRegistry`.

---

## 2. Reactive Actor Swarm (`AgentActor`, `ActorSupervisor`, `MultiAgentSwarm`)

- **`AgentActor`:** Channel-backed mailbox actor (`MailboxBackpressureStrategy.Wait`, `DropNewest`, etc.) supporting `Start()`, `SendAsync`, `TrySend`, and clean `Dispose()`.
- **`ActorSupervisor`:** Monitors registered child actors and applies fault-isolation supervision.
- **`MultiAgentSwarm`:** Registers actors (`RegisterActor`), routes targeted messages (`SendToAsync`), and broadcasts across all members (`BroadcastAsync`).

---

## 3. LLM Services, Tool-Call Parsing & Sessions

- **`OpenAiService` & `GeminiService`:** Implement `ILlmService` (`GenerateContentAsync`, `StreamGenerateContentAsync`) over `LlmRequest`, `LlmContent`, `LlmPart`, `LlmFunctionCall`, and `LlmFunctionResponse`.
  - `OpenAiService` integrates internal `QwenToolCallXmlParser` and `StreamingToolCallContentFilter` to strip leading `</think>` prefixes, buffer partial `<tool_call>` prefixes across streamed chunks, extract Qwen4 `<function=...><parameter=...>...</parameter></function>` XML calls or Qwen3 JSON fallback calls, and replace unpaired UTF-16 `\uD800..\uDFFF` escapes with `\ufffd` while keeping valid surrogate pairs intact.
- **`ConsultArchitectTool` (`Glacier.Agent.Tools`):** Implements `ITool` and `IAgentTool` for bounded escalation to a remote architect `ILlmService`. Configure via `ConsultArchitectOptions` (`Model`, `StaticSystemPrefix`, `Timeout`, `CircuitBreakerFailureThreshold`, `CircuitBreakerCooldown`, `RequireEscalationTrigger`, `EscalationPredicate`, `MinConsecutiveFailuresForDebuggingEscalation`). Returns Native AOT-serialized `ConsultArchitectResult` (`Status` in `"ok"`, `"skipped"`, `"circuit_open"`, `"timeout"`, `"error"`).
- **`LlmServiceChatModel`:** Adapts `ILlmService` into `IAgentChatModel` for `AgentExecutionEngine`.
- **`FileSessionProvider` & `MemorySessionProvider`:** Implement `ISessionProvider` (`GetHistoryAsync`, `SaveMessageAsync`). `FileSessionProvider` persists JSON transcripts atomically using `SemaphoreSlim` locking and source-generated `AdkJsonContext`.
- **`AgentTelemetry`:** Emits OpenTelemetry activities and token-usage counters.

---

## 4. Source-Generated MCP Client & Server (`Glacier.Agent.Mcp`)

Zero-reflection JSON-RPC 2.0 transport backed by `AgentMcpJsonContext`:

- **Transports:** `InMemoryMcpTransport` (in-process connected stream pairs for testing or embedded tooling) and `StreamMcpTransport` (stdio/pipe streaming).
- **`McpServer`:** Registers `McpTool` handlers via `RegisterTool` and dispatches `initialize`, `tools/list`, and `tools/call`.
- **`McpClient`:** Performs `InitializeAsync()`, lists remote tools, and executes `CallToolAsync(name, jsonArgs)`.
- **`McpToolAdapter`:** Wraps remote MCP tools as native `IAgentTool` instances inside `AgentExecutionEngine`.

---

## 5. Hardware-Gated MOAT Pipelines (`HardwareGatedMigrationPipeline`)

`HardwareGatedMigrationPipeline` executes a 5-role workflow (`Intake -> Planner -> Porter -> Reviewer -> HardwareValidator`) on top of `SequentialAgent` and `LoopAgent`.

```csharp
using Glacier.Agent;
using Glacier.Agent.Workflows;

using var skillStore = new FileMoatSkillStore("moat-skills.json");
var gates = new IHardwareValidationGate[]
{
    new MinimalDiffHygieneGate(),
    NumericalParityGate.FromArraySampler((ctx, ct) => ValueTask.FromResult((gpuOut, cpuRef)))
};

var pipeline = new HardwareGatedMigrationPipeline(
    "cuda-to-rocm",
    "Hardware-gated migration loop",
    intakeAgent,
    plannerAgent,
    porterAgent,
    reviewerAgent,
    gates,
    new MoatPipelineOptions { MaxRepairTurns = 4 },
    skillStore);

MoatMigrationResult result = await pipeline.ExecuteAsync(request, llmService);
```

- **`SandboxCompileGate`:** Runs real compiler commands in `OsProcessSandbox` and extracts structured diagnostics.
- **`TargetArchitectureGate`:** Validates required Wave32, Wave64, and Windows runtime targets and fails closed when targets are missing.
- **`NumericalParityGate`:** Computes `MaxAbsoluteError`, `MaxRelativeError`, `CosineSimilarity`, and finiteness checks on candidate tensors.
- **`MinimalDiffHygieneGate`:** Enforces file bounds, path ownership, and wavefront guard rules on candidate patches.
- **`IMoatSkillStore` & `MoatLessonExtractor`:** Captures verified failure-to-fix patterns and injects relevant lessons before planning.
