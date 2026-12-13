# Glacier.Agent MCP Transport & Server Setup

`Glacier.Agent` includes a zero-reflection Model Context Protocol (MCP) client and server stack in `Glacier.Agent.Mcp`, backed by source-generated JSON contexts (`AgentMcpJsonContext`) for full Native AOT compatibility.

## 1. Transports & Core Types

| Type | Namespace | Role |
| :--- | :--- | :--- |
| `StreamMcpTransport` | `Glacier.Agent.Mcp` | Newline-delimited UTF-8 JSON-RPC 2.0 transport over stdio, pipes, or `NetworkStream` |
| `InMemoryMcpTransport` | `Glacier.Agent.Mcp` | In-process connected stream pair (`CreateConnectedPair()`) for embedded tooling and tests |
| `McpServer` | `Glacier.Agent.Mcp` | Multi-worker server handling `initialize`, `ping`, `tools/list`, `tools/call`, `resources/list`, `resources/read`, `prompts/list`, and `prompts/get` |
| `McpClient` | `Glacier.Agent.Mcp` | Client calling `Start()`, `InitializeAsync()`, `ListToolsAsync()`, and `CallToolAsync(...)` |
| `McpToolAdapter` | `Glacier.Agent.Tools` | Wraps remote `McpClient` tools as native `IAgentTool` instances inside `AgentExecutionEngine` |

## 2. Build a Stdio MCP Server

Build `Glacier.Agent` in Release mode or publish a console host that binds `McpServer` to standard input and output:

```powershell
dotnet build src/Glacier.Agent/Glacier.Agent.csproj -c Release
```

```csharp
using Glacier.Agent.Mcp;
using Glacier.Agent.Runtime;

var transport = new StreamMcpTransport(Console.OpenStandardInput(), Console.OpenStandardOutput());
await using var server = new McpServer(transport, name: "glacier-agent-mcp", version: "1.1.0");

server.RegisterTool(DelegateAgentTool.Create(
    name: "ping",
    description: "Health check returning server readiness.",
    parameterJsonSchema: """{"type":"object"}""",
    handler: _ => """{"status":"ok"}"""));

server.Start();
await Task.Delay(Timeout.Infinite);
```

## 3. Configure an MCP Client

Point any stdio MCP client (`mcp_config.json` or Claude Desktop) at your compiled host executable or DLL:

```json
{
  "mcpServers": {
    "glacier-agent": {
      "command": "dotnet",
      "args": [
        "C:/path/to/MyAgentMcpHost/bin/Release/net10.0/MyAgentMcpHost.dll"
      ]
    }
  }
}
```

## 4. Connect Remote MCP Servers to `AgentExecutionEngine`

Use `McpClient` and `McpToolAdapter` to expose tools from sibling Glacier MCP hosts (`Glacier.Vector.Host`, `Glacier.Graph.Host`, or custom stdio servers) directly to an agent loop:

```csharp
await using var client = new McpClient(new StreamMcpTransport(serverStdout, serverStdin));
client.Start();
await client.InitializeAsync();

foreach (McpTool tool in await client.ListToolsAsync())
{
    engine.RegisterTool(new McpToolAdapter(client, tool));
}
```
