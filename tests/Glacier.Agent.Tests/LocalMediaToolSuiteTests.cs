namespace Glacier.Agent.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;
using Glacier.Agent.Tools;
using Xunit;

public sealed class LocalMediaToolSuiteTests
{
    [Fact]
    public void LlmPart_InlineData_AotJsonRoundTrip_PreservesMimeAndBinaryPayload()
    {
        byte[] samplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x42, 0x7F, 0xFF];
        LlmContent content = LlmContent.UserWithInlineData("Inspect this image", "image/png", samplePng);

        string json = JsonSerializer.Serialize(content, AdkJsonContext.Default.LlmContent);
        Assert.Contains("\"inlineData\"", json);
        Assert.Contains("\"mimeType\":\"image/png\"", json);

        LlmContent? decoded = JsonSerializer.Deserialize(json, AdkJsonContext.Default.LlmContent);
        Assert.NotNull(decoded);
        Assert.Equal("user", decoded.Role);
        Assert.Equal(2, decoded.Parts.Count);
        Assert.Equal("Inspect this image", decoded.Parts[0].Text);
        Assert.Null(decoded.Parts[0].InlineData);
        Assert.NotNull(decoded.Parts[1].InlineData);
        Assert.Equal("image/png", decoded.Parts[1].InlineData!.MimeType);
        Assert.Equal(samplePng, decoded.Parts[1].InlineData!.DecodeBytes());

        // Plain text part omits inlineData cleanly
        string textOnlyJson = JsonSerializer.Serialize(LlmContent.User("hello"), AdkJsonContext.Default.LlmContent);
        Assert.DoesNotContain("inlineData", textOnlyJson);
    }

    [Fact]
    public void LocalMediaToolSuite_IsLoopbackUri_IdentifiesLoopbackAndRemoteHosts()
    {
        Assert.True(LocalMediaToolSuite.IsLoopbackUri(new Uri("http://127.0.0.1:8080/")));
        Assert.True(LocalMediaToolSuite.IsLoopbackUri(new Uri("http://localhost:8080/")));
        Assert.True(LocalMediaToolSuite.IsLoopbackUri(new Uri("http://[::1]:8080/")));
        Assert.False(LocalMediaToolSuite.IsLoopbackUri(new Uri("https://api.openai.com/")));
    }

    [Fact]
    public async Task LocalMediaToolSuite_AllFourTools_RoundTripOverLoopbackServerBypassingProxy()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03, 0x04];
        byte[] fakeWav = Encoding.ASCII.GetBytes("RIFF____WAVEfmt ");
        string fakePngB64 = Convert.ToBase64String(fakePng);

        using var server = new LoopbackMockMediaServer(request =>
        {
            return request.Path switch
            {
                "/v1/images/generations" => (
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes($"{{\"created\":1,\"data\":[{{\"b64_json\":\"{fakePngB64}\"}}]}}")),
                "/v1/audio/speech" => (
                    200,
                    "audio/wav",
                    fakeWav),
                "/v1/audio/transcriptions" => (
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes("{\"text\":\"hello from glacier loopback\"}")),
                "/v1/embeddings" => (
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes("{\"data\":[{\"embedding\":[0.5,0.5,0.5,0.5],\"index\":0}]}")),
                _ => (404, "text/plain", Encoding.UTF8.GetBytes("not found"))
            };
        });

        using var suite = new LocalMediaToolSuite(new LocalMediaToolOptions
        {
            BaseUrl = server.BaseUrl,
            Timeout = TimeSpan.FromSeconds(10)
        });

        Assert.Equal(4, suite.AllTools.Count);
        foreach (ITool tool in suite.AllTools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Name));
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.NotNull(tool.GetParametersSchema());
        }

        // 1. generate_image
        string imgArgs = JsonSerializer.Serialize(
            new GenerateImageToolArgs { Prompt = "a snowy glacier peak", Size = "512x512" },
            AdkJsonContext.Default.GenerateImageToolArgs);
        string imgJson = await suite.GenerateImage.ExecuteAsync(imgArgs);
        LocalMediaToolResponse? imgResp = JsonSerializer.Deserialize(imgJson, AdkJsonContext.Default.LocalMediaToolResponse);
        Assert.NotNull(imgResp);
        Assert.Equal("ok", imgResp.Status);
        Assert.Equal("generate_image", imgResp.Tool);
        Assert.Equal("image/png", imgResp.MimeType);
        Assert.Equal(fakePng, Convert.FromBase64String(imgResp.Base64Data!));

        // 2. speak_text
        string ttsArgs = JsonSerializer.Serialize(
            new SpeakTextToolArgs { Input = "Glacier local speech test.", Voice = "af_heart", Speed = 1.1f },
            AdkJsonContext.Default.SpeakTextToolArgs);
        string ttsJson = await suite.SpeakText.ExecuteAsync(ttsArgs);
        LocalMediaToolResponse? ttsResp = JsonSerializer.Deserialize(ttsJson, AdkJsonContext.Default.LocalMediaToolResponse);
        Assert.NotNull(ttsResp);
        Assert.Equal("ok", ttsResp.Status);
        Assert.Equal("speak_text", ttsResp.Tool);
        Assert.Equal("audio/wav", ttsResp.MimeType);
        Assert.Equal(fakeWav, Convert.FromBase64String(ttsResp.Base64Data!));

        // 3. transcribe_audio
        string sttArgs = JsonSerializer.Serialize(
            new TranscribeAudioToolArgs { AudioBase64 = Convert.ToBase64String(fakeWav), Language = "en" },
            AdkJsonContext.Default.TranscribeAudioToolArgs);
        string sttJson = await suite.TranscribeAudio.ExecuteAsync(sttArgs);
        LocalMediaToolResponse? sttResp = JsonSerializer.Deserialize(sttJson, AdkJsonContext.Default.LocalMediaToolResponse);
        Assert.NotNull(sttResp);
        Assert.Equal("ok", sttResp.Status);
        Assert.Equal("transcribe_audio", sttResp.Tool);
        Assert.Equal("hello from glacier loopback", sttResp.Text);

        // 4. embed_media (multimodal Base64 data URI)
        string embArgs = JsonSerializer.Serialize(
            new EmbedMediaToolArgs { MediaBase64 = fakePngB64, MimeType = "image/png", Dimensions = 4 },
            AdkJsonContext.Default.EmbedMediaToolArgs);
        string embJson = await suite.EmbedMedia.ExecuteAsync(embArgs);
        LocalMediaToolResponse? embResp = JsonSerializer.Deserialize(embJson, AdkJsonContext.Default.LocalMediaToolResponse);
        Assert.NotNull(embResp);
        Assert.Equal("ok", embResp.Status);
        Assert.Equal("embed_media", embResp.Tool);
        Assert.Equal(4, embResp.Dimensions);
        Assert.NotNull(embResp.Embedding);
        Assert.Equal([0.5f, 0.5f, 0.5f, 0.5f], embResp.Embedding);

        // 5. Validation error path
        string badRespJson = await suite.GenerateImage.ExecuteAsync("{}");
        LocalMediaToolResponse? badResp = JsonSerializer.Deserialize(badRespJson, AdkJsonContext.Default.LocalMediaToolResponse);
        Assert.NotNull(badResp);
        Assert.Equal("error", badResp.Status);

        // Verify all 4 endpoints were actually hit directly over loopback
        Assert.Contains("/v1/images/generations", server.ReceivedPaths);
        Assert.Contains("/v1/audio/speech", server.ReceivedPaths);
        Assert.Contains("/v1/audio/transcriptions", server.ReceivedPaths);
        Assert.Contains("/v1/embeddings", server.ReceivedPaths);
    }

    private sealed class LoopbackMockMediaServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<(string Method, string Path, string Body), (int StatusCode, string ContentType, byte[] Body)> _handler;
        private readonly Task _acceptLoop;
        public readonly List<string> ReceivedPaths = new();

        public string BaseUrl { get; }

        public LoopbackMockMediaServer(
            Func<(string Method, string Path, string Body), (int StatusCode, string ContentType, byte[] Body)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (NetworkStream stream = client.GetStream())
            {
                try
                {
                    byte[] headerBuf = new byte[16384];
                    int totalRead = 0;
                    int headerEnd = -1;
                    while (totalRead < headerBuf.Length)
                    {
                        int n = await stream.ReadAsync(headerBuf.AsMemory(totalRead, headerBuf.Length - totalRead), _cts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        totalRead += n;
                        headerEnd = FindHeaderEnd(headerBuf.AsSpan(0, totalRead));
                        if (headerEnd >= 0) break;
                    }
                    if (headerEnd < 0) return;

                    string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                    string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    string[] reqLine = lines[0].Split(' ');
                    string method = reqLine[0];
                    string path = reqLine[1];

                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(lines[i]["Content-Length:".Length..].Trim(), out contentLength);
                        }
                    }

                    int bodyStart = headerEnd + 4;
                    int alreadyHave = totalRead - bodyStart;
                    byte[] bodyBytes = new byte[Math.Max(contentLength, alreadyHave)];
                    if (alreadyHave > 0)
                        Array.Copy(headerBuf, bodyStart, bodyBytes, 0, alreadyHave);

                    int bodyRead = alreadyHave;
                    while (bodyRead < contentLength)
                    {
                        int n = await stream.ReadAsync(bodyBytes.AsMemory(bodyRead, contentLength - bodyRead), _cts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        bodyRead += n;
                    }

                    lock (ReceivedPaths) ReceivedPaths.Add(path);
                    var (status, contentType, respBody) = _handler((method, path, Encoding.UTF8.GetString(bodyBytes, 0, bodyRead)));

                    string respHeader =
                        $"HTTP/1.1 {status} OK\r\n" +
                        $"Content-Type: {contentType}\r\n" +
                        $"Content-Length: {respBody.Length}\r\n" +
                        $"Connection: close\r\n\r\n";
                    byte[] respHeaderBytes = Encoding.ASCII.GetBytes(respHeader);
                    await stream.WriteAsync(respHeaderBytes, _cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(respBody, _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore client disconnect during teardown
                }
            }
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(1)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
