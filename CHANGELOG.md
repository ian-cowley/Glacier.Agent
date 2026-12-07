# Changelog

All notable changes to `Glacier.Agent` are documented here.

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
