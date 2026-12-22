# Glacier.Agent — OS Sandbox, Indexing, Tokenizer & CLI Manual

---

## 1. OS Process Sandbox (`OsProcessSandbox`)

`Glacier.Agent.Sandbox.OsProcessSandbox` implements `ISandboxExecutor`:

```csharp
using Glacier.Agent.Sandbox;

var sandbox = new OsProcessSandbox();
SandboxExecutionResult result = await sandbox.ExecuteAsync(new SandboxOptions
{
    ExecutablePath = "tool.exe",
    WorkingDirectory = workDir,
    Timeout = TimeSpan.FromSeconds(10),
    MemoryLimitBytes = 256 * 1024 * 1024,
    MaxProcesses = 4,
    EnableNamespaceIsolation = true
});
```

Platform enforcement:

- **Windows (`WindowsSandboxBackend`):** Win32 Job Objects with memory/process caps plus AppContainer / Low-IL isolation (or Restricted Tokens when network access is explicitly permitted).
- **Linux (`LinuxSandboxBackend`):** `clone3` / `unshare` namespaces, `pivot_root`, `seccomp-bpf`, and `prctl` / `cgroups` / `setrlimit` resource caps. Fails closed with `PlatformNotSupportedException` if namespace isolation is requested on unsupported hosts.
- **macOS (`MacOsSandboxBackend`):** Bundled `libglacier_sandbox.dylib` enforcing Seatbelt SBPL filesystem and network profiles, `setpgid` process-group containment, `rlimit(core)` zero-core-dump caps (`macOS:seatbelt(fs,net)+setpgid+rlimit(core)`), and fail-closed `glacier_macos_get_pgrp_usage` memory/process accounting (`14.88 ms` median, `16.41 ms` p95 spawn+teardown on Apple M6).

---

## 2. In-Process Vector Indexing (`Glacier.Agent.VectorIdx`)

- **`HnswVectorIndex`:** Thread-safe multi-layer Hierarchical Navigable Small World graph (`SquaredL2`, `Cosine`, `DotProduct`) using stack-allocated query buffers:
  ```csharp
  using var hnsw = new HnswVectorIndex(128, DistanceMetric.Cosine, m: 16, efConstruction: 64, efSearch: 32);
  hnsw.Add(1001, vectorSpan);
  int count = hnsw.Search(querySpan, outIds, outDistances, topK: 10);
  ```
- **`IvfPqVectorIndex`:** K-means trained Inverted File with Product Quantization (`Train(vectors, maxIterations)`, `Add`, `Search`).

---

## 3. Compressed SIMD Radix Trie Tokenizer (`SimdRadixTrieTokenizer`)

Encodes and decodes UTF-8 byte spans into token IDs (`Span<int>`) with unary-chain path compression, AVX2 32-byte parallel child key matching, and 256-byte byte-fallback overflow tables:

```csharp
var tokenizer = SimdRadixTrieTokenizer.CreateDefault();
int tokenCount = tokenizer.Encode(utf8Bytes, outputTokenSpan);
int bytesWritten = tokenizer.Decode(outputTokenSpan[..tokenCount], outputByteSpan);
```

Custom tries can be constructed via `SimdRadixTrieBuilder`.

---

## 4. Native AOT CLI Parser (`Glacier.Agent.CommandLine`)

`CliApp` and `CliCommand` parse subcommands, typed options, aliases, flags, and positional arguments with zero reflection:

```csharp
var app = new CliApp("my-tool", "Description");
app.AddCommand(new CliCommand("serve")
    .AddOption("port", "p", "Port", hasValue: true)
    .AddFlag("verbose", "v", "Verbose")
    .SetHandler(ctx => 0));
return app.Run(args);
```
