# Glacier.Agent Empirical Benchmarks

All measurements on this page were executed in `Release` mode (`-c Release`) using `benchmarks/Glacier.Agent.Benchmarks`.

---

## Reference Hardware

### Workstation 1 — Windows 11 x64 (`AVX-512`)
- **CPU:** AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512)
- **Discrete GPU:** NVIDIA GeForce RTX 4060 Laptop GPU (8 GB VRAM, `sm_89`)
- **Integrated GPU:** AMD Radeon 890M Graphics (RDNA 3.5)
- **RAM:** 31 GB
- **OS:** Windows 11 (`10.0.26300.0`)
- **Runtime:** `.NET 10.0.15` (`.NET SDK 11.0.100`, Release x64)

### Workstation 2 — Apple Silicon M6 (`osx-arm64`)
- **SoC / CPU:** Apple M6 (12 cores: 2 Super + 4 Performance + 6 Efficiency)
- **Unified Memory & OS:** `32 GiB` UMA, `macOS 27.3.0` (`Arm64`)
- **Runtime:** `.NET 10.0.16` (Release `Arm64`, bundled `libglacier_sandbox.dylib`)

---

## How to Reproduce

Run the direct Release benchmark suite:

```bash
dotnet run --project benchmarks/Glacier.Agent.Benchmarks/Glacier.Agent.Benchmarks.csproj -c Release
```

Or run BenchmarkDotNet (`--bdn`):

```bash
dotnet run --project benchmarks/Glacier.Agent.Benchmarks/Glacier.Agent.Benchmarks.csproj -c Release -- --bdn --filter *
```

---

## Measured Results

| Subsystem | Benchmark Case | Scope | Measured Result |
| :--- | :--- | :--- | :--- |
| Tokenizer | `SimdRadixTrieTokenizer.Encode` | `1,000,000` iters (`209` tokens/iter = `209,000,000` tokens) | `756 ms` total (`276,185,271 tokens/sec`) |
| CLI Dispatch | `CliApp.Run` cold / warm | `serve --model gpt-4 -p 8080 -v config.json` (`200,000` warm iters) | `2.369 ms` cold / `1,037,239 dispatches/sec` warm |
| Vector Search | `HnswVectorIndex.Search` | `5,000` 128-dim vectors, `topK=10`, `10,000` queries | `60,210 queries/sec` (`16.6 us/query`) |
| Vector Search | `IvfPqVectorIndex.Search` | `5,000` 128-dim vectors (`8` subvectors, `16` clusters), `10,000` queries | `19,948 queries/sec` (`50.1 us/query`) |
| Actor Bus | `AgentActor.TrySend` | `500,000` queued `AgentMessage` sends | `15,310,606 msgs/sec` |

---

## Tool-Call Parsing, Streaming Filter & Architect Escalation (Release)

Measured in `Release` (`net10.0`, `100,000` iterations after `2,000`-iteration warmup, `GC.GetAllocatedBytesForCurrentThread()`):

| Component | Workload | Latency | Throughput | Allocations |
| :--- | :--- | ---: | ---: | ---: |
| `QwenToolCallXmlParser.ExtractToolCalls` | 2-call message (Qwen4 XML + Qwen3 JSON fallback) | `3.194 us/op` | `313,056 ops/s` | `3,904 B/op` |
| `QwenToolCallXmlParser.SanitizeLoneSurrogates` | Mixed valid surrogate pair + lone surrogates | `0.386 us/op` | `2,591,513 ops/s` | `344 B/op` |
| `StreamingToolCallContentFilter` | `10` split token chunks/msg (`<tool_call>` held/suppressed) | `203.4 ns/chunk` (`2.034 us/msg`) | `4,917,001 chunks/s` | `3,728 B/msg` |
| `ConsultArchitectTool` (`skipped`) | Escalation predicate reject fast-path (`RequireEscalationTrigger=true`) | `0.742 us/call` | `1,347,894 calls/s` | `288 B/call` |
| `ConsultArchitectTool` (`circuit_open`) | Open circuit-breaker fast-path (no remote dispatch) | `0.763 us/call` | `1,310,281 calls/s` | `304 B/call` |

---

## MOAT Hardware-Gated Pipeline & Validation Gates (Release)

Measured in `Release` (`net10.0`, `.NET SDK 11.0.101`, AMD Ryzen AI 9 HX 370) via direct loop and BenchmarkDotNet `v0.15.8` (`ShortRun`, `InProcessEmitToolchain`):

| Component | Direct Throughput | Direct Latency | BDN Mean | BDN Allocated |
| :--- | ---: | ---: | ---: | ---: |
| `NumericalParityGate.ComputeMetrics` (`4,096` floats) | `80,143 checks/s` | `12.48 us/check` | `4,851.4 ns` | `56 B` |
| `MinimalDiffHygieneGate.AnalyzePatch` | `230,819 checks/s` | `4.33 us/check` | `587.3 ns` | `3,376 B` |
| `InMemoryMoatSkillStore.QueryRelevantAsync` (`50` lessons) | `69,546 queries/s` | `14.38 us/query` | `4,810.9 ns` | `14,080 B` |
| `HardwareGatedMigrationPipeline.ExecuteAsync` (5-role + 2 gates) | `16,032 runs/s` | `62.37 us/run` | `31,578.0 ns` | `71,175 B` |

---

## Apple Silicon M6 macOS Seatbelt Process Sandbox (`MacOsSandboxBackend`, `v1.12.0`)

Measured in `Release` (`1` warmup / `10` timed runs, `.NET 10.0.16` `Arm64`, `macOS 27.3.0`) executing `/usr/bin/true` through `OsProcessSandbox` and `libglacier_sandbox.dylib` alongside the Windows Job Object / AppContainer and Linux `clone3` / `seccomp-bpf` backends:

| Benchmark | Target | Median (ms) | Mean (ms) | p95 (ms) | Native Mechanism |
| :--- | :--- | ---: | ---: | ---: | :--- |
| `sbpl_spawn_teardown` | `/usr/bin/true (10 runs)` | **14.88** (`14.8819`) | `14.9443` | **16.41** (`16.4136`) | `libglacier_sandbox.dylib` (`macOS:seatbelt(fs,net)+setpgid+rlimit(core)`) |
