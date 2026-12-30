using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Glacier.Agent.Serialization;

namespace Glacier.Agent.Recipes;

/// <summary>
/// Zero-dependency, Native AOT-safe loader, validator, YAML serializer, and prompt renderer
/// for Git-versioned <see cref="AgentRecipe"/> files (<c>.yaml</c>, <c>.yml</c>, <c>.json</c>).
/// </summary>
public static partial class AgentRecipeLoader
{
    public static AgentRecipe LoadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Recipe path must not be empty.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException($"Recipe file not found: '{path}'.", path);

        string content = File.ReadAllText(path, Encoding.UTF8);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".json" => JsonSerializer.Deserialize(content, AdkJsonContext.Default.AgentRecipe)
                       ?? throw new InvalidDataException($"Recipe JSON '{path}' deserialized to null."),
            ".yaml" or ".yml" => ParseYaml(content),
            _ => throw new NotSupportedException($"Unsupported recipe extension '{ext}'. Use .yaml, .yml, or .json."),
        };
    }

    public static AgentRecipe ParseYaml(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var recipe = new AgentRecipe();
        string[] lines = yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        string section = string.Empty;
        string subSection = string.Empty;
        int sectionItemIndent = -1;
        RecipeParameterSpec? curParam = null;
        RecipeMcpServerSpec? curMcp = null;

        int i = 0;
        while (i < lines.Length)
        {
            string raw = lines[i];
            string stripped = StripComment(raw);
            if (string.IsNullOrWhiteSpace(stripped))
            {
                i++;
                continue;
            }

            int indent = CountIndent(stripped);
            string trimmed = stripped.Trim();

            // Top-level keys
            if (indent == 0 && !trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                subSection = string.Empty;
                curParam = null;
                curMcp = null;
                sectionItemIndent = -1;

                if (!TrySplitKeyValue(trimmed, out string key, out string val))
                {
                    i++;
                    continue;
                }

                string normKey = key.ToLowerInvariant();
                if (val is "|" or ">")
                {
                    string block = ReadBlockScalar(lines, ref i, indent, fold: val == ">");
                    AssignTopScalar(recipe, normKey, block);
                    section = string.Empty;
                    continue;
                }

                if (val.Length == 0 && normKey is "tags" or "parameters" or "mcp_servers")
                {
                    section = normKey;
                    i++;
                    continue;
                }

                section = string.Empty;
                AssignTopScalar(recipe, normKey, Unquote(val));
                i++;
                continue;
            }

            // Inside list/object sections
            if (section == "tags" && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                recipe.Tags.Add(Unquote(trimmed[2..].Trim()));
                i++;
                continue;
            }

            if (section == "parameters")
            {
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    curParam = new RecipeParameterSpec();
                    recipe.Parameters.Add(curParam);
                    sectionItemIndent = indent;
                    string afterDash = trimmed[2..].Trim();
                    if (TrySplitKeyValue(afterDash, out string pk, out string pv))
                        AssignParamProperty(curParam, pk, Unquote(pv));
                }
                else if (curParam is not null && TrySplitKeyValue(trimmed, out string pk, out string pv))
                {
                    AssignParamProperty(curParam, pk, Unquote(pv));
                }
                i++;
                continue;
            }

            if (section == "mcp_servers")
            {
                if (trimmed.StartsWith("- ", StringComparison.Ordinal) &&
                    (sectionItemIndent < 0 || indent <= sectionItemIndent))
                {
                    curMcp = new RecipeMcpServerSpec();
                    recipe.McpServers.Add(curMcp);
                    sectionItemIndent = indent;
                    subSection = string.Empty;
                    string afterDash = trimmed[2..].Trim();
                    if (TrySplitKeyValue(afterDash, out string mk, out string mv))
                        AssignMcpProperty(curMcp, mk, Unquote(mv));
                }
                else if (curMcp is not null)
                {
                    if (subSection == "args" && trimmed.StartsWith("- ", StringComparison.Ordinal))
                    {
                        curMcp.Args.Add(Unquote(trimmed[2..].Trim()));
                    }
                    else if (subSection == "env" && !trimmed.StartsWith("- ", StringComparison.Ordinal) &&
                             indent > sectionItemIndent + 2 && TrySplitKeyValue(trimmed, out string ek, out string ev))
                    {
                        curMcp.Env[ek] = Unquote(ev);
                    }
                    else if (TrySplitKeyValue(trimmed, out string mk, out string mv))
                    {
                        string normMk = mk.ToLowerInvariant();
                        if (mv.Length == 0 && normMk is "args" or "env")
                        {
                            subSection = normMk;
                        }
                        else
                        {
                            subSection = string.Empty;
                            AssignMcpProperty(curMcp, normMk, Unquote(mv));
                        }
                    }
                }
                i++;
                continue;
            }

            i++;
        }

        return recipe;
    }

    public static string ToYaml(AgentRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var sb = new StringBuilder();
        sb.Append("version: ").AppendLine(QuoteIfNeeded(recipe.Version));
        sb.Append("name: ").AppendLine(QuoteIfNeeded(recipe.Name));
        if (!string.IsNullOrEmpty(recipe.Description))
            sb.Append("description: ").AppendLine(QuoteIfNeeded(recipe.Description));
        if (!string.IsNullOrEmpty(recipe.Model))
            sb.Append("model: ").AppendLine(QuoteIfNeeded(recipe.Model));
        if (!string.IsNullOrEmpty(recipe.LeadModel))
            sb.Append("lead_model: ").AppendLine(QuoteIfNeeded(recipe.LeadModel));
        if (!string.IsNullOrEmpty(recipe.WorkerModel))
            sb.Append("worker_model: ").AppendLine(QuoteIfNeeded(recipe.WorkerModel));

        sb.Append("max_turns: ").AppendLine(recipe.MaxTurns.ToString(CultureInfo.InvariantCulture));
        sb.Append("timeout_seconds: ").AppendLine(recipe.TimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        sb.Append("escalation_failure_threshold: ").AppendLine(recipe.EscalationFailureThreshold.ToString(CultureInfo.InvariantCulture));
        if (recipe.MaxConsecutiveToolFailures.HasValue)
            sb.Append("max_consecutive_tool_failures: ").AppendLine(recipe.MaxConsecutiveToolFailures.Value.ToString(CultureInfo.InvariantCulture));
        if (recipe.MaxBuildRetries.HasValue)
            sb.Append("max_build_retries: ").AppendLine(recipe.MaxBuildRetries.Value.ToString(CultureInfo.InvariantCulture));
        if (recipe.SchemaValidationFail.HasValue)
            sb.Append("schema_validation_fail: ").AppendLine(recipe.SchemaValidationFail.Value ? "true" : "false");
        sb.Append("max_escalations: ").AppendLine(recipe.MaxEscalations.ToString(CultureInfo.InvariantCulture));
        sb.Append("enable_search_smuggling_guard: ").AppendLine(recipe.EnableSearchSmugglingGuard ? "true" : "false");

        if (!string.IsNullOrEmpty(recipe.Instruction))
        {
            sb.AppendLine("instruction: |");
            foreach (string line in recipe.Instruction.Replace("\r\n", "\n").Split('\n'))
                sb.Append("  ").AppendLine(line);
        }

        if (!string.IsNullOrEmpty(recipe.Prompt))
        {
            sb.AppendLine("prompt: |");
            foreach (string line in recipe.Prompt.Replace("\r\n", "\n").Split('\n'))
                sb.Append("  ").AppendLine(line);
        }

        if (recipe.Tags.Count > 0)
        {
            sb.AppendLine("tags:");
            foreach (string tag in recipe.Tags)
                sb.Append("  - ").AppendLine(QuoteIfNeeded(tag));
        }

        if (recipe.Parameters.Count > 0)
        {
            sb.AppendLine("parameters:");
            foreach (RecipeParameterSpec p in recipe.Parameters)
            {
                sb.Append("  - name: ").AppendLine(QuoteIfNeeded(p.Name));
                if (!string.IsNullOrEmpty(p.Description))
                    sb.Append("    description: ").AppendLine(QuoteIfNeeded(p.Description));
                sb.Append("    required: ").AppendLine(p.Required ? "true" : "false");
                if (p.DefaultValue is not null)
                    sb.Append("    default: ").AppendLine(QuoteIfNeeded(p.DefaultValue));
            }
        }

        if (recipe.McpServers.Count > 0)
        {
            sb.AppendLine("mcp_servers:");
            foreach (RecipeMcpServerSpec m in recipe.McpServers)
            {
                sb.Append("  - name: ").AppendLine(QuoteIfNeeded(m.Name));
                sb.Append("    command: ").AppendLine(QuoteIfNeeded(m.Command));
                sb.Append("    enabled: ").AppendLine(m.Enabled ? "true" : "false");
                if (m.Args.Count > 0)
                {
                    sb.AppendLine("    args:");
                    foreach (string arg in m.Args)
                        sb.Append("      - ").AppendLine(QuoteIfNeeded(arg));
                }
                if (m.Env.Count > 0)
                {
                    sb.AppendLine("    env:");
                    foreach (var kv in m.Env)
                        sb.Append("      ").Append(kv.Key).Append(": ").AppendLine(QuoteIfNeeded(kv.Value));
                }
            }
        }

        return sb.ToString();
    }

    public static List<string> Validate(AgentRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(recipe.Name))
            errors.Add("Recipe 'name' is required.");
        if (string.IsNullOrWhiteSpace(recipe.Prompt))
            errors.Add("Recipe 'prompt' is required.");
        if (recipe.MaxTurns <= 0)
            errors.Add("Recipe 'max_turns' must be positive.");
        if (recipe.TimeoutSeconds <= 0)
            errors.Add("Recipe 'timeout_seconds' must be positive.");
        if (recipe.EscalationFailureThreshold <= 0)
            errors.Add("Recipe 'escalation_failure_threshold' must be positive.");
        if (recipe.MaxConsecutiveToolFailures is <= 0)
            errors.Add("Recipe 'max_consecutive_tool_failures' must be positive.");
        if (recipe.MaxBuildRetries is <= 0)
            errors.Add("Recipe 'max_build_retries' must be positive.");
        if (recipe.MaxEscalations < 0)
            errors.Add("Recipe 'max_escalations' cannot be negative.");

        var seenParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RecipeParameterSpec p in recipe.Parameters)
        {
            if (string.IsNullOrWhiteSpace(p.Name))
                errors.Add("Parameter entry is missing 'name'.");
            else if (!seenParams.Add(p.Name))
                errors.Add($"Duplicate parameter name '{p.Name}'.");
        }

        foreach (RecipeMcpServerSpec m in recipe.McpServers)
        {
            if (!m.Enabled) continue;
            if (string.IsNullOrWhiteSpace(m.Name))
                errors.Add("Enabled MCP server entry is missing 'name'.");
            if (string.IsNullOrWhiteSpace(m.Command))
                errors.Add($"Enabled MCP server '{m.Name}' is missing 'command'.");
        }

        return errors;
    }

    public static string RenderPrompt(AgentRecipe recipe, IDictionary<string, string>? values = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (values is not null)
        {
            foreach (var kv in values)
                resolved[kv.Key] = kv.Value;
        }

        foreach (RecipeParameterSpec p in recipe.Parameters)
        {
            if (resolved.ContainsKey(p.Name)) continue;
            if (p.DefaultValue is not null)
            {
                resolved[p.Name] = p.DefaultValue;
            }
            else if (p.Required)
            {
                throw new ArgumentException($"Missing required recipe parameter '{p.Name}' for recipe '{recipe.Name}'.");
            }
        }

        string rendered = TemplateVarRegex().Replace(recipe.Prompt, match =>
        {
            string key = match.Groups[1].Value.Trim();
            if (resolved.TryGetValue(key, out string? replacement))
                return replacement;
            throw new ArgumentException($"Unresolved template placeholder '{{{{{key}}}}}' in recipe '{recipe.Name}'.");
        });

        return rendered;
    }

    private static void AssignTopScalar(AgentRecipe r, string key, string value)
    {
        switch (key)
        {
            case "version": r.Version = value; break;
            case "name": r.Name = value; break;
            case "description": r.Description = value; break;
            case "prompt": r.Prompt = value; break;
            case "instruction": r.Instruction = value; break;
            case "model": r.Model = value; break;
            case "lead_model" or "leadmodel": r.LeadModel = value; break;
            case "worker_model" or "workermodel": r.WorkerModel = value; break;
            case "max_turns" or "maxturns":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mt)) r.MaxTurns = mt;
                break;
            case "timeout_seconds" or "timeoutseconds":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ts)) r.TimeoutSeconds = ts;
                break;
            case "escalation_failure_threshold" or "escalationfailurethreshold":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int eft)) r.EscalationFailureThreshold = eft;
                break;
            case "max_consecutive_tool_failures" or "maxconsecutivetoolfailures":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mctf)) r.MaxConsecutiveToolFailures = mctf;
                break;
            case "max_build_retries" or "maxbuildretries":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mbr)) r.MaxBuildRetries = mbr;
                break;
            case "schema_validation_fail" or "schemavalidationfail":
                if (bool.TryParse(value, out bool svf)) r.SchemaValidationFail = svf;
                break;
            case "max_escalations" or "maxescalations":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int me)) r.MaxEscalations = me;
                break;
            case "enable_search_smuggling_guard" or "enablesearchsmugglingguard":
                if (bool.TryParse(value, out bool guard)) r.EnableSearchSmugglingGuard = guard;
                break;
        }
    }

    private static void AssignParamProperty(RecipeParameterSpec p, string key, string value)
    {
        switch (key.ToLowerInvariant())
        {
            case "name": p.Name = value; break;
            case "description": p.Description = value; break;
            case "required":
                if (bool.TryParse(value, out bool req)) p.Required = req;
                break;
            case "default" or "defaultvalue": p.DefaultValue = value; break;
        }
    }

    private static void AssignMcpProperty(RecipeMcpServerSpec m, string key, string value)
    {
        switch (key.ToLowerInvariant())
        {
            case "name": m.Name = value; break;
            case "command": m.Command = value; break;
            case "enabled":
                if (bool.TryParse(value, out bool en)) m.Enabled = en;
                break;
        }
    }

    private static string ReadBlockScalar(string[] lines, ref int index, int parentIndent, bool fold)
    {
        var collected = new List<string>();
        int blockIndent = -1;
        index++;

        while (index < lines.Length)
        {
            string line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                collected.Add(string.Empty);
                index++;
                continue;
            }

            int indent = CountIndent(line);
            if (indent <= parentIndent)
                break;

            if (blockIndent < 0) blockIndent = indent;
            int slice = Math.Min(blockIndent, line.Length);
            collected.Add(line[slice..]);
            index++;
        }

        while (collected.Count > 0 && collected[^1].Length == 0)
            collected.RemoveAt(collected.Count - 1);

        return fold
            ? string.Join(' ', collected.Select(static s => s.Trim()).Where(static s => s.Length > 0))
            : string.Join('\n', collected);
    }

    private static bool TrySplitKeyValue(string trimmed, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        int colon = trimmed.IndexOf(':');
        if (colon <= 0) return false;
        key = trimmed[..colon].Trim();
        value = trimmed[(colon + 1)..].Trim();
        return key.Length > 0;
    }

    private static string StripComment(string line)
    {
        bool inSingle = false;
        bool inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle && (i == 0 || line[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return line[..i];
        }
        return line;
    }

    private static int CountIndent(string line)
    {
        int count = 0;
        foreach (char c in line)
        {
            if (c == ' ') count++;
            else if (c == '\t') count += 2;
            else break;
        }
        return count;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal);
        }
        return value;
    }

    private static string QuoteIfNeeded(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        if (value.Contains(':') || value.Contains('#') || value.Contains('"') || value.StartsWith(' ') || value.EndsWith(' '))
            return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        return value;
    }

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_-]*)\s*\}\}")]
    private static partial Regex TemplateVarRegex();
}
