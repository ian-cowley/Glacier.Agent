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

## 3. LLM Services, Multimodal Tools & Sessions

- **`OpenAiService`, `StrixTeamClient` & `GeminiService`:** Implement `ILlmService` (`GenerateContentAsync`, `StreamGenerateContentAsync`) over `LlmRequest`, `LlmContent`, `LlmPart`, `LlmInlineData`, `LlmFunctionCall`, and `LlmFunctionResponse`.
  - `LlmPart.InlineData` carries Base64-encoded binary payloads (`LlmInlineData(mimeType, rawBytes)` / `DecodeBytes()`) for images, audio, video, or documents under source-generated `AdkJsonContext`, with `LlmContent.UserWithInlineData(text, mimeType, rawBytes)` as the shorthand builder. Plain text parts omit `inlineData` on the wire.
  - `OpenAiService` integrates internal `QwenToolCallXmlParser` and `StreamingToolCallContentFilter` to strip leading `</think>` prefixes, buffer partial `<tool_call>` prefixes across streamed chunks, extract Qwen4 `<function=...><parameter=...>...</parameter></function>` XML calls or Qwen3 JSON fallback calls, and replace unpaired UTF-16 `\uD800..\uDFFF` escapes with `\ufffd` while keeping valid surrogate pairs intact.
  - When callers do not supply a custom `HttpClient`, both `OpenAiService` (including local NPU discovery probes) and `StrixTeamClient` construct their transport through `GlacierAgentHttpClientFactory`. Its `LocalBypassWebProxy` routes public endpoints through the configured system/environment proxy while bypassing `HTTP_PROXY` for loopback (`localhost`, `127.0.0.1`, `::1`), `.local` mDNS hosts, and private RFC1918 / link-local / IPv6 ULA LAN addresses (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `169.254.0.0/16`, `fc00::/7`, `fe80::/10`).
- **`LocalMediaToolSuite` (`Glacier.Agent.Tools`):** Zero-new-dependency Native AOT tool suite connecting agents to any local or remote OpenAI-compatible multimodal server (such as `Glacier.Serve`) with automatic loopback proxy bypass (`LocalMediaToolSuite.IsLoopbackUri`). Exposes four `ITool` instances via `AllTools` (and named properties):
  - `generate_image` (`POST /v1/images/generations`, `GenerateImageToolArgs`)
  - `speak_text` (`POST /v1/audio/speech`, `SpeakTextToolArgs`)
  - `transcribe_audio` (`POST /v1/audio/transcriptions`, `TranscribeAudioToolArgs`)
  - `embed_media` (`POST /v1/embeddings`, `EmbedMediaToolArgs`)

```csharp
using Glacier.Agent.Tools;

using var mediaTools = new LocalMediaToolSuite(new LocalMediaToolOptions
{
    BaseUrl = "http://127.0.0.1:8080",
    DefaultImageModel = "flux-schnell",
    DefaultTtsModel = "kitten-tts",
    DefaultSttModel = "whisper-1",
    DefaultEmbeddingModel = "embeddinggemma-2"
});

// Register all four ITool instances (generate_image, speak_text, transcribe_audio, embed_media)
// All request/response DTOs serialize via source-generated AdkJsonContext.
string ttsJson = await mediaTools.SpeakText.ExecuteAsync("""{"input":"Hello from Glacier","voice":"af_heart"}""");
```

- **`ConsultArchitectTool` (`Glacier.Agent.Tools`):** Implements `ITool` and `IAgentTool` for bounded escalation to a remote architect `ILlmService`. Configure via `ConsultArchitectOptions` (`Model`, `StaticSystemPrefix`, `Timeout`, `CircuitBreakerFailureThreshold`, `CircuitBreakerCooldown`, `RequireEscalationTrigger`, `EscalationPredicate`, `MinConsecutiveFailuresForDebuggingEscalation`). Returns Native AOT-serialized `ConsultArchitectResult` (`Status` in `"ok"`, `"skipped"`, `"circuit_open"`, `"timeout"`, `"error"`).
- **`LlmServiceChatModel`:** Adapts `ILlmService` into `IAgentChatModel` for `AgentExecutionEngine`.
- **`FileSessionProvider` & `MemorySessionProvider`:** Implement `ISessionProvider` (`GetHistoryAsync`, `SaveMessageAsync`). `FileSessionProvider` persists JSON transcripts atomically using `SemaphoreSlim` locking and source-generated `AdkJsonContext`.
- **`AgentTelemetry`:** Emits OpenTelemetry activities and token-usage counters.

---

## 4. Source-Generated MCP Client & Server (`Glacier.Agent.Mcp`)

Zero-reflection JSON-RPC 2.0 transport backed by `AgentMcpJsonContext`:

- **Transports:** `InMemoryMcpTransport` (in-process connected stream pairs for testing or embedded tooling) and `StreamMcpTransport` (stdio/pipe streaming).
- **`McpServer`:** Registers `McpTool` handlers via `RegisterTool` and dispatches `initialize`, `tools/list`, and `tools/call`.
- **`McpClient`:** Runs `InitializeAsync()`, lists remote tools, and executes `CallToolAsync(name, jsonArgs)`.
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
