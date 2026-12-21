namespace Glacier.Agent.Llm;

using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Glacier.Agent.Tools;

public interface ILlmService
{
    Task<LlmResponse> GenerateContentAsync(LlmRequest request);
    IAsyncEnumerable<LlmResponse> StreamGenerateContentAsync(LlmRequest request);
}

public class LlmRequestOptions
{
    /// <summary>
    /// Optional sticky agent or session identifier sent via the <c>X-Agent-Id</c> HTTP header
    /// so team routers such as Glacier.Engine pin requests to a warm GPU KV prefix cache.
    /// </summary>
    public string? AgentId { get; set; }
}

public class LlmRequest
{
    public string Model { get; set; } = string.Empty;
    public LlmContent? SystemInstruction { get; set; }
    public List<LlmContent> Contents { get; set; } = new();
    public List<ITool> Tools { get; set; } = new();
    public float? Temperature { get; set; }
    public int? MaxTokens { get; set; }
    public float? ReasoningEffort { get; set; }
    public string? AgentId { get; set; }
    public LlmRequestOptions? Options { get; set; }
}

public class LlmContent
{
    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("parts")]
    public List<LlmPart> Parts { get; set; } = new();

    public static LlmContent User(string text) => new() { Role = "user", Parts = { new LlmPart { Text = text } } };
    public static LlmContent Model(string text) => new() { Role = "model", Parts = { new LlmPart { Text = text } } };

    public static LlmContent UserWithInlineData(string text, string mimeType, ReadOnlySpan<byte> rawBytes) => new()
    {
        Role = "user",
        Parts =
        {
            new LlmPart { Text = text },
            new LlmPart { InlineData = new LlmInlineData(mimeType, rawBytes) }
        }
    };
}

/// <summary>
/// Inline Base64-encoded multimodal binary payload (image, audio, video, or document)
/// embedded inside an <see cref="LlmPart"/> with full Native AOT serialization support.
/// </summary>
public sealed class LlmInlineData
{
    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = string.Empty;

    [JsonPropertyName("data")]
    public string Base64Data { get; set; } = string.Empty;

    public LlmInlineData()
    {
    }

    public LlmInlineData(string mimeType, ReadOnlySpan<byte> rawBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);
        MimeType = mimeType;
        Base64Data = Convert.ToBase64String(rawBytes);
    }

    public byte[] DecodeBytes() => string.IsNullOrEmpty(Base64Data)
        ? Array.Empty<byte>()
        : Convert.FromBase64String(Base64Data);
}

public class LlmPart
{
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    [JsonPropertyName("inlineData")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmInlineData? InlineData { get; set; }

    [JsonPropertyName("functionCall")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmFunctionCall? FunctionCall { get; set; }

    [JsonPropertyName("functionResponse")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmFunctionResponse? FunctionResponse { get; set; }
}

public class LlmFunctionCall
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public JsonNode? Args { get; set; }
}

public class LlmFunctionResponse
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("response")]
    public JsonNode? Response { get; set; }
}

public class LlmUsage
{
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens => PromptTokens + CompletionTokens;
}

public class LlmResponse
{
    public string? Content { get; set; }
    public List<LlmFunctionCall>? FunctionCalls { get; set; }
    public LlmUsage? Usage { get; set; }

    /// <summary>
    /// Optional Strix team member identifier captured from the <c>X-Strix-Member</c> response header.
    /// </summary>
    public string? StrixMember { get; set; }
}
