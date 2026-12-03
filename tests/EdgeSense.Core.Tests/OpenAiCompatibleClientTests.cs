using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EdgeSense.Core.Ai;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class OpenAiCompatibleClientTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private (EdgeSenseConfig Config, ConfigStore Store) CreateTestConfig(
        Action<EdgeSenseConfig, ConfigStore>? configure = null)
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "ai-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);
        var config = new EdgeSenseConfig
        {
            AiMode = AiMode.Hybrid,
            CloudBaseUrl = "https://api.example.com/v1",
            CloudModel = "gpt-4o-mini",
            CloudVisionEnabled = true,
            EncryptedCloudApiKey = store.ProtectSecret("sk-super-secret-cloud-key-98765")
        };
        configure?.Invoke(config, store);
        return (config, store);
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StreamsSseChunks_HandlesErrorsCleanly_AndNeverLeaksApiKey()
    {
        const string rawKey = "sk-live-secret-token-xyz123";
        var (config, store) = CreateTestConfig((cfg, st) =>
        {
            cfg.EncryptedCloudApiKey = st.ProtectSecret(rawKey);
        });

        string? capturedAuthHeader = null;
        string? capturedRequestJson = null;

        // 1. Multi-chunk UTF-8 SSE splitting across arbitrary read boundaries + data: vs data:{...}
        var ssePayload = string.Join("\n", new[]
        {
            ": ping",
            "data:{\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}",
            "data:{\"choices\":[{\"delta\":{\"content\":\"，世界！\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"完成\"}}]}",
            "data: [DONE]",
            ""
        });

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedAuthHeader = req.Headers.Authorization?.ToString();
            capturedRequestJson = await req.Content!.ReadAsStringAsync(ct);

            var bytes = Encoding.UTF8.GetBytes(ssePayload);
            var chunkedStream = new TrickleStream(bytes, maxBytesPerRead: 5); // splits mid-UTF8 & mid-line
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(chunkedStream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleClient(() => config, store, httpClient);
        var request = new AiChatRequest(
            Messages: [new AiChatMessage("user", "请翻译")],
            SystemPrompt: "你是助手",
            Temperature: 0.2);

        var chunks = new List<string>();
        await foreach (var chunk in client.StreamChatAsync(request))
        {
            chunks.Add(chunk);
        }

        Assert.Equal("你好，世界！完成", string.Concat(chunks));
        Assert.Equal($"Bearer {rawKey}", capturedAuthHeader);
        Assert.NotNull(capturedRequestJson);

        using (var reqDoc = JsonDocument.Parse(capturedRequestJson!))
        {
            var root = reqDoc.RootElement;
            Assert.Equal("gpt-4o-mini", root.GetProperty("model").GetString());
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.Equal(0.2, root.GetProperty("temperature").GetDouble(), 3);
            var msgs = root.GetProperty("messages");
            Assert.Equal(2, msgs.GetArrayLength());
            Assert.Equal("system", msgs[0].GetProperty("role").GetString());
            Assert.Equal("你是助手", msgs[0].GetProperty("content").GetString());
            Assert.Equal("user", msgs[1].GetProperty("role").GetString());
            Assert.Equal("请翻译", msgs[1].GetProperty("content").GetString());
        }

        // 2. SSE error payload containing raw API key must be redacted
        var sseErrorPayload = $"data: {{\"error\":{{\"message\":\"Invalid key {rawKey} at Bearer {rawKey}\"}}}}\n\n";
        var sseErrorHandler = new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseErrorPayload, Encoding.UTF8, "text/event-stream")
            };
            return Task.FromResult(response);
        });

        using var sseErrorClient = new HttpClient(sseErrorHandler);
        var clientSseErr = new OpenAiCompatibleClient(() => config, store, sseErrorClient);
        var sseEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in clientSseErr.StreamChatAsync(request))
            {
            }
        });
        Assert.DoesNotContain(rawKey, sseEx.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", sseEx.Message, StringComparison.Ordinal);

        // 3. HTTP 401 response echoing key must be redacted
        var httpErrHandler = new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    $"{{\"error\":\"Incorrect API key provided: {rawKey}\"}}",
                    Encoding.UTF8,
                    "application/json")
            };
            return Task.FromResult(response);
        });

        using var httpErrClient = new HttpClient(httpErrHandler);
        var clientHttpErr = new OpenAiCompatibleClient(() => config, store, httpErrClient);
        var httpEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in clientHttpErr.StreamChatAsync(request))
            {
            }
        });
        Assert.DoesNotContain(rawKey, httpEx.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", httpEx.Message, StringComparison.Ordinal);

        // 4. Transport exception mentioning key/query secret must be redacted
        var netErrHandler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException($"Connection failed for https://api.example.com/v1/chat/completions?api_key={rawKey} using {rawKey}"));

        using var netErrClient = new HttpClient(netErrHandler);
        var clientNetErr = new OpenAiCompatibleClient(() => config, store, netErrClient);
        var netEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in clientNetErr.StreamChatAsync(request))
            {
            }
        });
        Assert.DoesNotContain(rawKey, netEx.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", netEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VisionPayload_RespectsCloudVisionEnabledFlag()
    {
        var (config, store) = CreateTestConfig();
        var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var expectedBase64 = Convert.ToBase64String(fakePng);

        string? jsonWithVision = null;
        string? jsonWithoutVision = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (jsonWithVision is null)
            {
                jsonWithVision = body;
            }
            else
            {
                jsonWithoutVision = body;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleClient(() => config, store, httpClient);
        var req = new AiChatRequest([new AiChatMessage("user", "看图说话", fakePng)]);

        config.CloudVisionEnabled = true;
        await foreach (var _ in client.StreamChatAsync(req)) { }

        config.CloudVisionEnabled = false;
        await foreach (var _ in client.StreamChatAsync(req)) { }

        using (var doc = JsonDocument.Parse(jsonWithVision!))
        {
            var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
            Assert.Equal(JsonValueKind.Array, content.ValueKind);
            Assert.Equal(2, content.GetArrayLength());
            Assert.Equal("text", content[0].GetProperty("type").GetString());
            Assert.Equal("看图说话", content[0].GetProperty("text").GetString());
            Assert.Equal("image_url", content[1].GetProperty("type").GetString());
            Assert.Equal($"data:image/png;base64,{expectedBase64}", content[1].GetProperty("image_url").GetProperty("url").GetString());
        }

        using (var doc = JsonDocument.Parse(jsonWithoutVision!))
        {
            var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
            Assert.Equal(JsonValueKind.String, content.ValueKind);
            Assert.Equal("看图说话", content.GetString());
        }
    }

    [Theory]
    [InlineData("https://api.openai.com", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.openai.com/", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.openai.com/v1/", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://proxy.example.com/openai/v1", "https://proxy.example.com/openai/v1/chat/completions")]
    [InlineData("https://proxy.example.com/openai/v1/chat/completions", "https://proxy.example.com/openai/v1/chat/completions")]
    [InlineData("https://proxy.example.com/openai/v1/chat/completions/", "https://proxy.example.com/openai/v1/chat/completions")]
    public async Task BaseUrlNormalization_HandlesRootV1AndFullEndpoints(string configuredBaseUrl, string expectedRequestUrl)
    {
        var (config, store) = CreateTestConfig((cfg, _) => cfg.CloudBaseUrl = configuredBaseUrl);
        Uri? actualUri = null;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            actualUri = req.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: [DONE]\n", Encoding.UTF8, "text/event-stream")
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new OpenAiCompatibleClient(() => config, store, httpClient);
        await foreach (var _ in client.StreamChatAsync(new AiChatRequest([new AiChatMessage("user", "hi")]))) { }

        Assert.Equal(expectedRequestUrl, actualUri?.ToString());
    }

    [Fact]
    public async Task NonStreamJsonFallback_AndConfigValidation_WorkCorrectly()
    {
        var (config, store) = CreateTestConfig();

        var jsonHandler = new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"非流式响应\"}}]}",
                    Encoding.UTF8,
                    "application/json")
            };
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(jsonHandler);
        var client = new OpenAiCompatibleClient(() => config, store, httpClient);
        var chunks = new List<string>();
        await foreach (var c in client.StreamChatAsync(new AiChatRequest([new AiChatMessage("user", "hi")])))
        {
            chunks.Add(c);
        }

        Assert.Equal(["非流式响应"], chunks);

        // LocalOnly mode check
        config.AiMode = AiMode.LocalOnly;
        var localEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new AiChatRequest([new AiChatMessage("user", "hi")]))) { }
        });
        Assert.Contains("llama-server", localEx.Message, StringComparison.OrdinalIgnoreCase);

        // Missing URL / Key / Model checks
        config.AiMode = AiMode.Hybrid;
        config.CloudBaseUrl = " ";
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new AiChatRequest([new AiChatMessage("user", "hi")]))) { }
        });

        config.CloudBaseUrl = "https://api.example.com/v1";
        config.EncryptedCloudApiKey = string.Empty;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new AiChatRequest([new AiChatMessage("user", "hi")]))) { }
        });

        config.EncryptedCloudApiKey = store.ProtectSecret("sk-valid");
        config.CloudModel = string.Empty;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new AiChatRequest([new AiChatMessage("user", "hi")]))) { }
        });
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class TrickleStream(byte[] payload, int maxBytesPerRead) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(Math.Min(count, maxBytesPerRead), payload.Length - _offset);
            if (toCopy <= 0)
            {
                return 0;
            }

            Array.Copy(payload, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toCopy = Math.Min(Math.Min(buffer.Length, maxBytesPerRead), payload.Length - _offset);
            if (toCopy <= 0)
            {
                return ValueTask.FromResult(0);
            }

            payload.AsMemory(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
