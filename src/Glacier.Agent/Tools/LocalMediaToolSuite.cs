namespace Glacier.Agent.Tools;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Serialization;

/// <summary>
/// Configuration options for <see cref="LocalMediaToolSuite"/> connecting to any local or remote
/// OpenAI-compatible media server (e.g. <c>Glacier.Serve</c>) with automatic loopback HTTP proxy bypass.
/// </summary>
public sealed class LocalMediaToolOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:8080";
    public string? ApiKey { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);
    public string DefaultImageModel { get; set; } = "flux-schnell";
    public string DefaultTtsModel { get; set; } = "kitten-tts";
    public string DefaultVoice { get; set; } = "af_heart";
    public string DefaultSttModel { get; set; } = "whisper-1";
    public string DefaultEmbeddingModel { get; set; } = "embeddinggemma-2";
}

public sealed class GenerateImageToolArgs
{
    public string? Prompt { get; set; }
    public string? Size { get; set; }
    public string? Model { get; set; }
    public string? ResponseFormat { get; set; }
    public int? N { get; set; }
}

public sealed class SpeakTextToolArgs
{
    public string? Input { get; set; }
    public string? Voice { get; set; }
    public string? Model { get; set; }
    public string? ResponseFormat { get; set; }
    public float? Speed { get; set; }
}

public sealed class TranscribeAudioToolArgs
{
    public string? AudioBase64 { get; set; }
    public string? FileName { get; set; }
    public string? MimeType { get; set; }
    public string? Model { get; set; }
    public string? Language { get; set; }
    public string? ResponseFormat { get; set; }
}

public sealed class EmbedMediaToolArgs
{
    public string? InputText { get; set; }
    public string? MediaBase64 { get; set; }
    public string? MimeType { get; set; }
    public string? Model { get; set; }
    public int? Dimensions { get; set; }
}

public sealed class LocalMediaToolResponse
{
    public string Status { get; set; } = "ok";
    public string Tool { get; set; } = string.Empty;
    public string? MimeType { get; set; }
    public string? Base64Data { get; set; }
    public string? Text { get; set; }
    public string? Url { get; set; }
    public float[]? Embedding { get; set; }
    public int? Dimensions { get; set; }
    public string? Model { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class OpenAiImageGenerationWireRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("n")]
    public int N { get; set; } = 1;

    [JsonPropertyName("size")]
    public string Size { get; set; } = "512x512";

    [JsonPropertyName("response_format")]
    public string ResponseFormat { get; set; } = "b64_json";
}

public sealed class OpenAiSpeechWireRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("input")]
    public string Input { get; set; } = string.Empty;

    [JsonPropertyName("voice")]
    public string Voice { get; set; } = string.Empty;

    [JsonPropertyName("response_format")]
    public string ResponseFormat { get; set; } = "wav";

    [JsonPropertyName("speed")]
    public float Speed { get; set; } = 1.0f;
}

public sealed class OpenAiEmbeddingWireRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("input")]
    public string Input { get; set; } = string.Empty;

    [JsonPropertyName("dimensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Dimensions { get; set; }
}

/// <summary>
/// Zero-new-dependency Native AOT suite of OpenAI-compatible local multimodal agent tools
/// (<c>generate_image</c>, <c>speak_text</c>, <c>transcribe_audio</c>, <c>embed_media</c>)
/// with automatic loopback HTTP proxy bypass.
/// </summary>
public sealed class LocalMediaToolSuite : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Uri _baseUri;
    private readonly LocalMediaToolOptions _options;
    private bool _disposed;

    public ITool GenerateImage { get; }
    public ITool SpeakText { get; }
    public ITool TranscribeAudio { get; }
    public ITool EmbedMedia { get; }
    public IReadOnlyList<ITool> AllTools { get; }

    public LocalMediaToolSuite(LocalMediaToolOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new LocalMediaToolOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.BaseUrl);
        if (!Uri.TryCreate(_options.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out Uri? parsed))
            throw new ArgumentException($"Invalid BaseUrl: '{_options.BaseUrl}'.", nameof(options));

        _baseUri = parsed;
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CreateHttpClient(_baseUri, _options.Timeout, _options.ApiKey);
            _ownsHttpClient = true;
        }

        GenerateImage = new GenerateImageTool(this);
        SpeakText = new SpeakTextTool(this);
        TranscribeAudio = new TranscribeAudioTool(this);
        EmbedMedia = new EmbedMediaTool(this);
        AllTools = [GenerateImage, SpeakText, TranscribeAudio, EmbedMedia];
    }

    /// <summary>
    /// Returns true if <paramref name="uri"/> points to a local loopback interface (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>).
    /// </summary>
    public static bool IsLoopbackUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.IsLoopback)
            return true;
        string host = uri.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(host, "::1", StringComparison.Ordinal)
            || (IPAddress.TryParse(host, out IPAddress? ip) && IPAddress.IsLoopback(ip));
    }

    internal static HttpClient CreateHttpClient(Uri baseUri, TimeSpan timeout, string? apiKey)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = !IsLoopbackUri(baseUri),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(120)
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        return client;
    }

    private Uri BuildEndpoint(string relativePath) => new(_baseUri, relativePath.TrimStart('/'));

    private static string SerializeResponse(LocalMediaToolResponse resp) =>
        JsonSerializer.Serialize(resp, AdkJsonContext.Default.LocalMediaToolResponse);

    private static string ErrorJson(string toolName, string message) =>
        SerializeResponse(new LocalMediaToolResponse
        {
            Status = "error",
            Tool = toolName,
            ErrorMessage = message
        });

    private async Task<string> ExecuteGenerateImageAsync(string arguments, CancellationToken ct)
    {
        const string toolName = "generate_image";
        ObjectDisposedException.ThrowIf(_disposed, this);

        GenerateImageToolArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(arguments, AdkJsonContext.Default.GenerateImageToolArgs);
        }
        catch (Exception ex)
        {
            return ErrorJson(toolName, $"Invalid JSON arguments: {ex.Message}");
        }

        if (args == null || string.IsNullOrWhiteSpace(args.Prompt))
            return ErrorJson(toolName, "Missing required parameter 'prompt'.");

        string model = string.IsNullOrWhiteSpace(args.Model) ? _options.DefaultImageModel : args.Model;
        string format = string.IsNullOrWhiteSpace(args.ResponseFormat) ? "b64_json" : args.ResponseFormat;
        var wire = new OpenAiImageGenerationWireRequest
        {
            Model = model,
            Prompt = args.Prompt,
            N = Math.Clamp(args.N ?? 1, 1, 4),
            Size = string.IsNullOrWhiteSpace(args.Size) ? "512x512" : args.Size,
            ResponseFormat = format
        };

        string payload = JsonSerializer.Serialize(wire, AdkJsonContext.Default.OpenAiImageGenerationWireRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint("v1/images/generations"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using HttpResponseMessage resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return ErrorJson(toolName, $"HTTP {(int)resp.StatusCode}: {body}");

        string? b64 = null;
        string? url = null;
        using (JsonDocument doc = JsonDocument.Parse(body))
        {
            if (doc.RootElement.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0)
            {
                JsonElement first = data[0];
                if (first.TryGetProperty("b64_json", out JsonElement b64El) && b64El.ValueKind == JsonValueKind.String)
                    b64 = b64El.GetString();
                if (first.TryGetProperty("url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String)
                    url = urlEl.GetString();
            }
        }

        return SerializeResponse(new LocalMediaToolResponse
        {
            Status = "ok",
            Tool = toolName,
            Model = model,
            MimeType = "image/png",
            Base64Data = b64,
            Url = url
        });
    }

    private async Task<string> ExecuteSpeakTextAsync(string arguments, CancellationToken ct)
    {
        const string toolName = "speak_text";
        ObjectDisposedException.ThrowIf(_disposed, this);

        SpeakTextToolArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(arguments, AdkJsonContext.Default.SpeakTextToolArgs);
        }
        catch (Exception ex)
        {
            return ErrorJson(toolName, $"Invalid JSON arguments: {ex.Message}");
        }

        if (args == null || string.IsNullOrWhiteSpace(args.Input))
            return ErrorJson(toolName, "Missing required parameter 'input'.");

        string model = string.IsNullOrWhiteSpace(args.Model) ? _options.DefaultTtsModel : args.Model;
        string voice = string.IsNullOrWhiteSpace(args.Voice) ? _options.DefaultVoice : args.Voice;
        string format = string.IsNullOrWhiteSpace(args.ResponseFormat) ? "wav" : args.ResponseFormat;

        var wire = new OpenAiSpeechWireRequest
        {
            Model = model,
            Input = args.Input,
            Voice = voice,
            ResponseFormat = format,
            Speed = args.Speed is > 0f ? args.Speed.Value : 1.0f
        };

        string payload = JsonSerializer.Serialize(wire, AdkJsonContext.Default.OpenAiSpeechWireRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint("v1/audio/speech"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using HttpResponseMessage resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return ErrorJson(toolName, $"HTTP {(int)resp.StatusCode}: {Encoding.UTF8.GetString(bytes)}");

        string mime = resp.Content.Headers.ContentType?.MediaType
            ?? (string.Equals(format, "mp3", StringComparison.OrdinalIgnoreCase) ? "audio/mpeg" : "audio/wav");

        return SerializeResponse(new LocalMediaToolResponse
        {
            Status = "ok",
            Tool = toolName,
            Model = model,
            MimeType = mime,
            Base64Data = Convert.ToBase64String(bytes)
        });
    }

    private async Task<string> ExecuteTranscribeAudioAsync(string arguments, CancellationToken ct)
    {
        const string toolName = "transcribe_audio";
        ObjectDisposedException.ThrowIf(_disposed, this);

        TranscribeAudioToolArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(arguments, AdkJsonContext.Default.TranscribeAudioToolArgs);
        }
        catch (Exception ex)
        {
            return ErrorJson(toolName, $"Invalid JSON arguments: {ex.Message}");
        }

        if (args == null || string.IsNullOrWhiteSpace(args.AudioBase64))
            return ErrorJson(toolName, "Missing required parameter 'audioBase64'.");

        byte[] audioBytes;
        try
        {
            audioBytes = Convert.FromBase64String(args.AudioBase64);
        }
        catch (FormatException ex)
        {
            return ErrorJson(toolName, $"Invalid Base64 audio payload: {ex.Message}");
        }

        string model = string.IsNullOrWhiteSpace(args.Model) ? _options.DefaultSttModel : args.Model;
        string fileName = string.IsNullOrWhiteSpace(args.FileName) ? "audio.wav" : args.FileName;
        string mimeType = string.IsNullOrWhiteSpace(args.MimeType) ? "audio/wav" : args.MimeType;

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(audioBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(model), "model");
        if (!string.IsNullOrWhiteSpace(args.Language))
            form.Add(new StringContent(args.Language), "language");
        if (!string.IsNullOrWhiteSpace(args.ResponseFormat))
            form.Add(new StringContent(args.ResponseFormat), "response_format");

        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint("v1/audio/transcriptions"))
        {
            Content = form
        };

        using HttpResponseMessage resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return ErrorJson(toolName, $"HTTP {(int)resp.StatusCode}: {body}");

        string transcript = body;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("text", out JsonElement textEl) &&
                textEl.ValueKind == JsonValueKind.String)
            {
                transcript = textEl.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Plain-text response format
        }

        return SerializeResponse(new LocalMediaToolResponse
        {
            Status = "ok",
            Tool = toolName,
            Model = model,
            Text = transcript
        });
    }

    private async Task<string> ExecuteEmbedMediaAsync(string arguments, CancellationToken ct)
    {
        const string toolName = "embed_media";
        ObjectDisposedException.ThrowIf(_disposed, this);

        EmbedMediaToolArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(arguments, AdkJsonContext.Default.EmbedMediaToolArgs);
        }
        catch (Exception ex)
        {
            return ErrorJson(toolName, $"Invalid JSON arguments: {ex.Message}");
        }

        if (args == null || (string.IsNullOrWhiteSpace(args.InputText) && string.IsNullOrWhiteSpace(args.MediaBase64)))
            return ErrorJson(toolName, "Must provide either 'inputText' or 'mediaBase64'.");

        string model = string.IsNullOrWhiteSpace(args.Model) ? _options.DefaultEmbeddingModel : args.Model;
        string inputPayload;
        if (!string.IsNullOrWhiteSpace(args.MediaBase64))
        {
            string mime = string.IsNullOrWhiteSpace(args.MimeType) ? "application/octet-stream" : args.MimeType;
            inputPayload = $"data:{mime};base64,{args.MediaBase64}";
        }
        else
        {
            inputPayload = args.InputText!;
        }

        var wire = new OpenAiEmbeddingWireRequest
        {
            Model = model,
            Input = inputPayload,
            Dimensions = args.Dimensions is > 0 ? args.Dimensions : null
        };

        string payload = JsonSerializer.Serialize(wire, AdkJsonContext.Default.OpenAiEmbeddingWireRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint("v1/embeddings"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using HttpResponseMessage resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return ErrorJson(toolName, $"HTTP {(int)resp.StatusCode}: {body}");

        float[]? vector = null;
        using (JsonDocument doc = JsonDocument.Parse(body))
        {
            if (doc.RootElement.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("embedding", out JsonElement embEl) &&
                embEl.ValueKind == JsonValueKind.Array)
            {
                int len = embEl.GetArrayLength();
                vector = new float[len];
                int idx = 0;
                foreach (JsonElement item in embEl.EnumerateArray())
                {
                    vector[idx++] = item.ValueKind == JsonValueKind.Number
                        ? item.GetSingle()
                        : float.Parse(item.GetRawText(), CultureInfo.InvariantCulture);
                }
            }
        }

        if (vector == null)
            return ErrorJson(toolName, "Embedding endpoint response did not contain data[0].embedding.");

        return SerializeResponse(new LocalMediaToolResponse
        {
            Status = "ok",
            Tool = toolName,
            Model = model,
            Embedding = vector,
            Dimensions = vector.Length
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private sealed class GenerateImageTool(LocalMediaToolSuite suite) : ITool
    {
        public string Name => "generate_image";
        public string Description => "Generates an image via a local OpenAI-compatible /v1/images/generations endpoint and returns Base64 PNG data.";
        public JsonNode GetParametersSchema() => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "Text prompt describing the image to generate." },
                ["size"] = new JsonObject { ["type"] = "string", ["description"] = "Image dimensions such as 512x512 or 1024x1024." },
                ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional image generation model identifier." },
                ["responseFormat"] = new JsonObject { ["type"] = "string", ["description"] = "Response format ('b64_json' or 'url')." },
                ["n"] = new JsonObject { ["type"] = "integer", ["description"] = "Number of images to generate (1..4)." }
            },
            ["required"] = new JsonArray("prompt")
        };

        public Task<string> ExecuteAsync(string arguments) => suite.ExecuteGenerateImageAsync(arguments, CancellationToken.None);
    }

    private sealed class SpeakTextTool(LocalMediaToolSuite suite) : ITool
    {
        public string Name => "speak_text";
        public string Description => "Synthesizes spoken audio via a local OpenAI-compatible /v1/audio/speech endpoint and returns Base64 audio bytes.";
        public JsonNode GetParametersSchema() => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["input"] = new JsonObject { ["type"] = "string", ["description"] = "Text to synthesize into speech." },
                ["voice"] = new JsonObject { ["type"] = "string", ["description"] = "Voice identifier (e.g. 'af_heart')." },
                ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional TTS model identifier." },
                ["responseFormat"] = new JsonObject { ["type"] = "string", ["description"] = "Audio container format ('wav' or 'mp3')." },
                ["speed"] = new JsonObject { ["type"] = "number", ["description"] = "Speech rate multiplier (default 1.0)." }
            },
            ["required"] = new JsonArray("input")
        };

        public Task<string> ExecuteAsync(string arguments) => suite.ExecuteSpeakTextAsync(arguments, CancellationToken.None);
    }

    private sealed class TranscribeAudioTool(LocalMediaToolSuite suite) : ITool
    {
        public string Name => "transcribe_audio";
        public string Description => "Transcribes Base64-encoded audio via a local OpenAI-compatible /v1/audio/transcriptions endpoint.";
        public JsonNode GetParametersSchema() => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["audioBase64"] = new JsonObject { ["type"] = "string", ["description"] = "Base64-encoded WAV/MP3/PCM audio bytes." },
                ["fileName"] = new JsonObject { ["type"] = "string", ["description"] = "File name hint (default 'audio.wav')." },
                ["mimeType"] = new JsonObject { ["type"] = "string", ["description"] = "MIME type (default 'audio/wav')." },
                ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional STT model identifier." },
                ["language"] = new JsonObject { ["type"] = "string", ["description"] = "Optional BCP-47/ISO-639-1 language code." }
            },
            ["required"] = new JsonArray("audioBase64")
        };

        public Task<string> ExecuteAsync(string arguments) => suite.ExecuteTranscribeAudioAsync(arguments, CancellationToken.None);
    }

    private sealed class EmbedMediaTool(LocalMediaToolSuite suite) : ITool
    {
        public string Name => "embed_media";
        public string Description => "Computes a dense vector embedding for text or Base64-encoded media via a local OpenAI-compatible /v1/embeddings endpoint.";
        public JsonNode GetParametersSchema() => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["inputText"] = new JsonObject { ["type"] = "string", ["description"] = "Text content to embed." },
                ["mediaBase64"] = new JsonObject { ["type"] = "string", ["description"] = "Optional Base64-encoded image/audio payload to embed." },
                ["mimeType"] = new JsonObject { ["type"] = "string", ["description"] = "MIME type when mediaBase64 is supplied (e.g. 'image/png', 'audio/wav')." },
                ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional embedding model identifier." },
                ["dimensions"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional Matryoshka output dimensionality (e.g. 256, 512, 768)." }
            }
        };

        public Task<string> ExecuteAsync(string arguments) => suite.ExecuteEmbedMediaAsync(arguments, CancellationToken.None);
    }
}
