# Glacier.Agent Empirical Benchmarks

All measurements on this page were executed in `Release` mode (`-c Release`) using `benchmarks/Glacier.Agent.Benchmarks`.

---

## Reference Workstation

- **CPU:** AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512)
- **Discrete GPU:** NVIDIA GeForce RTX 4060 Laptop GPU (8 GB VRAM, `sm_89`)
- **Integrated GPU:** AMD Radeon 890M Graphics (RDNA 3.5)
- **RAM:** 31 GB
- **OS:** Windows 11 (`10.0.26300.0`)
- **Runtime:** `.NET 10.0.15` (`.NET SDK 11.0.100`, Release x64)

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
| Tokenizer | `SimdRadixTrieTokenizer.Encode` | `1,000,000` iters (`209` tokens/iter = `209,000,000` tokens) | `862 ms` total (`242,397,448 tokens/sec`) |
| CLI Dispatch | `CliApp.Run` cold / warm | `serve --model gpt-4 -p 8080 -v config.json` (`200,000` warm iters) | `2.348 ms` cold / `985,659 dispatches/sec` warm |
| Vector Search | `HnswVectorIndex.Search` | `5,000` 128-dim vectors, `topK=10`, `10,000` queries | `63,625 queries/sec` (`15.7 us/query`) |
| Vector Search | `IvfPqVectorIndex.Search` | `5,000` 128-dim vectors (`8` subvectors, `16` clusters), `10,000` queries | `17,681 queries/sec` (`56.6 us/query`) |
| Actor Bus | `AgentActor.TrySend` | `500,000` queued `AgentMessage` sends | `7,522,496 msgs/sec` |
