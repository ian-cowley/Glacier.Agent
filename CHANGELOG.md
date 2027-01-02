# Changelog

All notable changes to `Glacier.Agent` are documented here.

## v1.13.0 (2026-12-30)

- **Pillar 23 `BenchSlip` Worktree Suite, Lead/Worker Escalation & OTLP Spans (`PR #49`, `PR #51`):** Added 24-task isolated Git worktree A/B suite with automatic rejection gate and AOT JSONL reporting; recipe-driven Lead/Worker escalation (`max_consecutive_tool_failures`, `max_build_retries`, `schema_validation_fail`) with structured diffs and failure logs; correlated OTLP/HTTP spans (`agent.turn`, `llm.request`, `mcp.call`, `escalation.triggered`) with zero-allocation no-op `CreateFromEnvironment()`.
- **Offline HTML Trace Workbench & `BenchSlipHarness` (`PR #42`, `PR #44`, `PR #46`):** Added offline interactive HTML trace and CodeGraph workbench renderer, `BenchSlipHarness`, `ChecklistFirstAgent` with AOT serialization, YAML recipes, `LeadWorkerAgent`, `OtlpHttpTraceExporter`, and `SearchSmugglingLinter`.
- **Search-Smuggling Query Linter (`SearchSmugglingLinter`, `Glacier.Agent.Verification`):** Audits model-generated search queries against user prompt and prior hypothesis text for unprompted numeric claims, confirmation-biased phrasing, and lexical leakage; provides a pluggable `BeforeToolCall` hook supporting audit-only, rewrite-to-neutral, and fail-closed block modes.
- **Declarative YAML/JSON Recipes (`AgentRecipe`, `AgentRecipeLoader`, `Glacier.Agent.Recipes`):** Zero-dependency YAML subset parser/writer and AOT JSON loader supporting block scalars, typed `parameters` (`{{var}}` substitution), `tags`, and out-of-process `mcp_servers` bindings.
- **Lead/Worker Auto-Escalation (`LeadWorkerAgent`, `Glacier.Agent.Workflows`):** Plans with a Lead model, executes on a fast Worker model, detects repeated/consecutive tool failures, and automatically escalates back to the Lead for recovery guidance (with `FromRecipe` and optional `SearchSmugglingOptions` integration).
- **Native AOT OTLP/HTTP Trace Exporter (`OtlpHttpTraceExporter`, `Glacier.Agent`):** Zero-reflection `Utf8JsonWriter` exporter subscribing to `ActivitySource` spans and posting OTLP/HTTP JSON batches to `/v1/traces` (default `http://127.0.0.1:4318`) with automatic loopback/LAN proxy bypass.
- **BenchSlip A/B Harness & Checklist-First Workflow (`BenchSlipHarness`, `ChecklistFirstAgent`):** Empirical pass-rate vs. token/latency A/B benchmarking (`PruneBloat`, `AdoptCandidate`, `KeepBaseline`, `TradeoffReview`) and two-phase acceptance-checklist planning with optional remediation rounds.

## v1.12.0 (2026-12-21)

- **macOS `osx-arm64` Seatbelt Sandbox (`MacOsSandboxBackend`):** Added `MacOsNativeMethods.cs`, `MacOsSandboxBackend.cs`, `Native/glacier_sandbox.c` macOS support, bundled `libglacier_sandbox.dylib`, `OsProcessSandbox.cs` dispatch, and `MacOsSandboxTests.cs`.
- **Naming Alignment:** Updated `Glacier.Strix` references to `Glacier.Engine` across `LlmAbstractions.cs`, `QwenToolCallXmlParser.cs`, `StrixTeamClient.cs`, `StrixTeamDispatchTool.cs`, and `StrixTeamClientTests.cs`.
- **Hardening Since `v1.11.0`:** Hardened Linux and Windows sandbox isolation (`WindowsSandboxBackend.cs`, `WindowsNativeMethods.cs`, rebuilt `libglacier_sandbox.so`), allowed mode 2 fallback on `EPERM`/`EACCES` before `pivot_root`, and guarded the `McpClient.cs` loop.
- **NuGet Dependency Bumps:** `Glacier.Clavier` `1.2.2 -> 1.3.0`, `Glacier.MemEx` `1.6.1 -> 1.6.3`.
- **Verified Apple M6 Benchmark** (`MTLGPUFamilyApple11`, `macOS 27.3.0`, `.NET 10.0.16`, Release, `DOTNET_GCHeapHardLimit=0x200000000`):
  - `sbpl_spawn_teardown` (`/usr/bin/true`, 10 runs): median `13.50 ms` (`13.4954 ms`, mechanism `macOS:seatbelt(fs,net)+setpgid+rlimit(core)`).

## v1.11.0 (2026-12-14)

- **Native AOT Multimodal Message Payloads (`Glacier.Agent.Llm`):**
  - Added `LlmInlineData` (`MimeType`, `Base64Data`, `DecodeBytes()`), `LlmPart.InlineData` (omitted from JSON when null), and `LlmContent.UserWithInlineData(text, mimeType, rawBytes)`, registered in source-generated `AdkJsonContext` (`AgentSerializationContext.cs`).
- **Local OpenAI Multimodal Tool Suite (`LocalMediaToolSuite`, `Glacier.Agent.Tools`):**
  - Added zero-new-dependency `LocalMediaToolSuite` exposing four `ITool` tools (`generate_image`, `speak_text`, `transcribe_audio`, `embed_media`) over any OpenAI-compatible media server (such as `Glacier.Serve`), backed by `LocalMediaToolOptions`, typed AOT wire/tool DTOs (`GenerateImageToolArgs`, `SpeakTextToolArgs`, `TranscribeAudioToolArgs`, `EmbedMediaToolArgs`, `LocalMediaToolResponse`), and automatic loopback proxy bypass (`LocalMediaToolSuite.IsLoopbackUri`).
- **Loopback & Private-LAN HTTP Proxy Isolation (`GlacierAgentHttpClientFactory`):**
  - Added shared `GlacierAgentHttpClientFactory` with `LocalBypassWebProxy` bypassing `HTTP_PROXY` for loopback (`localhost`, `127.0.0.1`, `::1`), `.local` mDNS, and private RFC1918 / link-local / IPv6 ULA LAN hosts while keeping system proxy routing for public endpoints; wired into `OpenAiService` (including NPU discovery probes) and `StrixTeamClient`.
- **Tests:**
  - Added `LocalMediaToolSuiteTests` (`204/204` tests passing) covering `LlmPart.InlineData` AOT round-trips, loopback URI classification, and all four media tools over loopback (plus live E2E verification against `Glacier.Serve`).

## v1.10.0 (2026-12-13)

- **MOAT 5-Agent Hardware-Gated Migration Pipeline (`Glacier.Agent.Workflows`):**
  - Added `HardwareGatedMigrationPipeline` (`IAgent`) orchestrating `Intake -> Planner` (`SequentialAgent`) and `Porter -> Reviewer -> HardwareValidator` (`LoopAgent` + `VerificationCircuitBreaker`).
  - Added `IMoatSkillStore`, `InMemoryMoatSkillStore`, `FileMoatSkillStore`, and `MoatLessonExtractor` for failure-to-skill lesson distillation and compounding recall.
- **Pluggable Hardware Validation Gates (`Glacier.Agent`):**
  - Added `IHardwareValidationGate`, `DelegateHardwareValidationGate`, and `CompositeHardwareGateHook` (`IVerificationHook`).
  - Added `SandboxCompileGate` (`OsProcessSandbox`), `TargetArchitectureGate` (Wave32/Wave64/Windows runtime probes), `NumericalParityGate` (max abs/rel error, cosine similarity, finiteness), and `MinimalDiffHygieneGate` (scope and wavefront guard checks).
  - Registered all pipeline, gate, and skill DTOs in `AdkJsonContext` and `AdkIndentedJsonContext` for zero-reflection Native AOT serialization, and added `Telemetry` counters for MOAT stages, gate checks, and extracted lessons.
- **NPU Discovery Proxy Isolation (`OpenAiService`):**
  - Bypassed `HTTP_PROXY` for loopback NPU discovery probes (`127.0.0.1` / `localhost`) when callers omit an explicit `HttpClient`.
- **Benchmarks & Tests:**
  - Added `MoatPipelineAndGatesTests` (`8` unit and integration tests; `201/201` total tests passing) and `MoatPipelineBenchmark` in `Glacier.Agent.Benchmarks`.

## v1.9.0 (2026-12-10)

- **Streaming SSE Multi-Node Dispatch & Diverse-Model Routing (`StrixTeamClient`, `StrixTeamModels`, `StrixTeamDispatchTool`, `AgentSerializationContext`):**
  - Added `StrixTeamClient.DispatchStreamAsync` consuming `"stream": true` SSE events (`dispatch_start`, `worker_done`, `synthesis_start`, `complete`) with graceful `application/json` fallback and full Native AOT `AdkJsonContext` serialization (`StrixTeamStreamEvent`, `StrixTeamStreamWorkerEntry`).
  - Added `PreferMember` (`prefer_member`) routing hints on `StrixTeamToolTaskInput` / `StrixTeamToolTask` and uniform `SharedContextProvider` / `OnStreamEvent` support in `StrixTeamDispatchTool`.
  - Aligned `Glacier.MemEx` (`1.6.1`).

## v1.8.0 (2026-12-09)

- **Entropy-Pruned Tool Output Compaction (`ToolOutputCompactor`, `AgentExecutionEngine`):** Added opt-in `ToolOutputCompactionOptions` and `ToolOutputCompactor` backed by `Glacier.Bundle 1.2.0` (`CompactionStrategy.EntropyPrune` + `AdaptiveMarkovSurprisalScorer`) wired into `AgentExecutionEngine.ExecuteLoopAsync` so oversized tool outputs retain error lines and unique identifiers while pruning repetitive log noise.

## v1.7.1

- Aligned `Glacier.MemEx` `1.3.1` (pulling `Glacier.Inference` `1.12.0` and `Glacier.Rag` `1.4.6`).

## v1.7.0

- **Architect Consultation Tool (`ConsultArchitectTool`):** Added `ConsultArchitectTool`, `ConsultArchitectOptions`, `ConsultArchitectArgs`, and `ConsultArchitectResult` for structured escalation to a LAN/remote architect model with timeout bounds, failure-threshold circuit breaking, and configurable escalation predicates, wired into Native AOT `AgentSerializationContext`.

## v1.6.0

- Added `QwenToolCallXmlParser`, `StreamingToolCallContentFilter` (streaming `<tool_call>` XML suppression and structured emission), Qwen4 XML directive parsing, balanced JSON extraction, and RFC 8259 surrogate-pair / lone-surrogate sanitization across `OpenAiService` and `AgentExecutionEngine`.
- Aligned `Glacier.Clavier` (`1.2.2`) and `Glacier.MemEx` (`1.3.0`) package dependencies.

## v1.5.4 / v1.5.3

- Enforced fail-closed Linux namespace isolation policy in `OsProcessSandbox` / `LinuxSandboxBackend`.
- Aligned `Glacier.Clavier` (`1.2.1`) and `Glacier.MemEx` (`1.2.3`) dependencies.
- Maintained full Native AOT and trim-analyzer cleanliness across `AgentMcpJsonContext` and `AgentSerializationContext`.
