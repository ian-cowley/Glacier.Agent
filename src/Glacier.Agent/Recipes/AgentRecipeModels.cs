using System.Collections.Generic;

namespace Glacier.Agent.Recipes;

/// <summary>
/// Git-versioned declarative workflow recipe defining instructions, prompt template,
/// model routing (single or Lead/Worker), timeouts, parameters, and MCP server bindings.
/// </summary>
public sealed class AgentRecipe
{
    public string Version { get; set; } = "1.0";
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string Instruction { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? LeadModel { get; set; }
    public string? WorkerModel { get; set; }
    public int MaxTurns { get; set; } = 12;
    public int TimeoutSeconds { get; set; } = 300;
    public int EscalationFailureThreshold { get; set; } = 2;
    public int? MaxConsecutiveToolFailures { get; set; }
    public int? MaxBuildRetries { get; set; }
    public bool? SchemaValidationFail { get; set; }
    public int MaxEscalations { get; set; } = 3;
    public bool EnableSearchSmugglingGuard { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<RecipeParameterSpec> Parameters { get; set; } = [];
    public List<RecipeMcpServerSpec> McpServers { get; set; } = [];
}

/// <summary>
/// Declared input parameter referenced in <see cref="AgentRecipe.Prompt"/> via <c>{{name}}</c>.
/// </summary>
public sealed class RecipeParameterSpec
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool Required { get; set; } = true;
    public string? DefaultValue { get; set; }
}

/// <summary>
/// Declared out-of-process MCP extension server bound to an <see cref="AgentRecipe"/>.
/// </summary>
public sealed class RecipeMcpServerSpec
{
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new();
    public bool Enabled { get; set; } = true;
}
