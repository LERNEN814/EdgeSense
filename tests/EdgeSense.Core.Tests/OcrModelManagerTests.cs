using System.Net;
using System.Security.Cryptography;
using System.Text;
using EdgeSense.Core.Config;
using EdgeSense.Core.Ipc;
using EdgeSense.Core.Ocr;
using EdgeSense.Core.Paths;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class OcrModelManagerTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "ocr-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        return root;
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
    public void GetOcrModelsDir_IsStrictlyUnderModelsDirOcr()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var manager = new OcrModelManager(paths);

        var expected = Path.Combine(paths.ModelsDir, "ocr");
        Assert.Equal(expected, manager.GetOcrModelsDir());
        Assert.StartsWith(paths.RootDir, manager.GetOcrModelsDir(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AreAllModelsPresent_AndGetStatus_ReflectMissingAndPresentModels()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var payload = "dummy-onnx-weights-payload"u8.ToArray();
        var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var catalog = new[]
        {
            new OcrModelArtifact("det", "det.onnx", "https://example.test/det.onnx", expectedSha, payload.Length)
        };
        var manager = new OcrModelManager(paths, catalog: catalog);

        Assert.False(manager.AreAllModelsPresent());
        var initialStatus = Assert.Single(manager.GetStatus());
        Assert.False(initialStatus.IsPresent);
        Assert.Equal(0, initialStatus.ActualBytes);
        Assert.False(initialStatus.Sha256Verified);

        Directory.CreateDirectory(manager.GetOcrModelsDir());
        var targetPath = Path.Combine(manager.GetOcrModelsDir(), "det.onnx");

        // Too small / wrong content -> not present.
        File.WriteAllBytes(targetPath, "small"u8.ToArray());
        Assert.False(manager.AreAllModelsPresent());

        // Correct content -> present and SHA-256 verified (even with lowercase expected hex).
        File.WriteAllBytes(targetPath, payload);
        Assert.True(manager.AreAllModelsPresent());
        var verifiedStatus = Assert.Single(manager.GetStatus());
        Assert.True(verifiedStatus.IsPresent);
        Assert.Equal(payload.Length, verifiedStatus.ActualBytes);
        Assert.True(verifiedStatus.Sha256Verified);
    }

    [Fact]
    public async Task DownloadModel_VerifiesSha256Atomically_AndCleansPartOnMismatch()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);

        var goodBytes = Encoding.UTF8.GetBytes(new string('A', 256));
        var goodShaLower = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();
        var badBytes = Encoding.UTF8.GetBytes(new string('B', 256));

        var handler = new StubHttpMessageHandler(new Dictionary<string, byte[]>
        {
            ["https://example.test/good.onnx"] = goodBytes,
            ["https://example.test/bad.onnx"] = badBytes
        });
        using var httpClient = new HttpClient(handler);

        // 1. Valid SHA-256 writes target file atomically and leaves no .part.* files.
        var goodCatalog = new[]
        {
            new OcrModelArtifact("det", "good.onnx", "https://example.test/good.onnx", goodShaLower, 128)
        };
        var goodManager = new OcrModelManager(paths, httpClient, goodCatalog);
        await goodManager.EnsureModelsDownloadedAsync();

        var goodPath = Path.Combine(goodManager.GetOcrModelsDir(), "good.onnx");
        Assert.True(File.Exists(goodPath));
        Assert.Equal(goodBytes, File.ReadAllBytes(goodPath));
        Assert.Empty(Directory.GetFiles(goodManager.GetOcrModelsDir(), "*.part.*"));

        // 2. SHA-256 mismatch throws, does NOT write target file, and cleans up .part.* temp files.
        var badCatalog = new[]
        {
            new OcrModelArtifact("rec", "bad.onnx", "https://example.test/bad.onnx", goodShaLower, 128)
        };
        var badManager = new OcrModelManager(paths, httpClient, badCatalog);
        await Assert.ThrowsAsync<InvalidDataException>(() => badManager.EnsureModelsDownloadedAsync());

        var badPath = Path.Combine(badManager.GetOcrModelsDir(), "bad.onnx");
        Assert.False(File.Exists(badPath));
        Assert.Empty(Directory.GetFiles(badManager.GetOcrModelsDir(), "*.part.*"));
    }

    [Fact]
    public async Task EnsureModelsDownloadedAsync_ReportsProgress_AndCleansPartOnCancellation()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var bytes = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(bytes));

        var handler = new StubHttpMessageHandler(new Dictionary<string, byte[]>
        {
            ["https://example.test/model.onnx"] = bytes
        });
        using var httpClient = new HttpClient(handler);

        var catalog = new[]
        {
            new OcrModelArtifact("det", "model.onnx", "https://example.test/model.onnx", sha, bytes.Length)
        };
        var manager = new OcrModelManager(paths, httpClient, catalog);

        var reports = new List<OcrDownloadProgress>();
        IProgress<OcrDownloadProgress> progress = new SynchronousProgress<OcrDownloadProgress>(reports.Add);
        await manager.EnsureModelsDownloadedAsync(progress);

        Assert.NotEmpty(reports);
        Assert.All(reports, r =>
        {
            Assert.Equal("det", r.ModelId);
            Assert.Equal("model.onnx", r.FileName);
            Assert.Equal(bytes.Length, r.TotalBytes);
        });
        Assert.Equal(bytes.Length, reports[^1].BytesDownloaded);

        // Verify cancellation cleans up partial files.
        using var cts = new CancellationTokenSource();
        var cancelCatalog = new[]
        {
            new OcrModelArtifact("rec", "cancel.onnx", "https://example.test/cancel.onnx", sha, 10)
        };
        var cancelHandler = new CancelingHttpMessageHandler(cts);
        using var cancelClient = new HttpClient(cancelHandler);
        var cancelManager = new OcrModelManager(paths, cancelClient, cancelCatalog);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelManager.EnsureModelsDownloadedAsync(ct: cts.Token));
        Assert.False(File.Exists(Path.Combine(cancelManager.GetOcrModelsDir(), "cancel.onnx")));
        Assert.Empty(Directory.GetFiles(cancelManager.GetOcrModelsDir(), "*.part.*"));
    }

    [Theory]
    [InlineData("../evil.onnx")]
    [InlineData(@"..\evil.onnx")]
    [InlineData("sub/evil.onnx")]
    [InlineData(@"sub\evil.onnx")]
    [InlineData(@"C:\evil.onnx")]
    [InlineData("..")]
    [InlineData("")]
    public async Task PathTraversal_InArtifactFileName_IsRejected(string badFileName)
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var catalog = new[]
        {
            new OcrModelArtifact("bad", badFileName, "https://example.test/evil.onnx", string.Empty, 1)
        };
        var manager = new OcrModelManager(paths, catalog: catalog);

        Assert.Throws<InvalidOperationException>(() => manager.GetStatus());
        Assert.Throws<InvalidOperationException>(() => manager.AreAllModelsPresent());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.EnsureModelsDownloadedAsync());
    }

    [Fact]
    public async Task WorkerProtocol_RoundTripsOcrFrameAndResult_JsonWithLengthPrefix()
    {
        var request = new WorkerRequest(
            RequestId: "req-42",
            Command: WorkerCommand.RunOcr,
            OcrFrame: new OcrFrameTransport(
                SharedMemoryName: @"Local\EdgeSense_Ocr_42",
                WidthPx: 1920,
                HeightPx: 1080,
                StrideBytes: 1920 * 4,
                PixelFormat: WorkerProtocol.PixelFormatBgra32,
                ByteLength: 1920L * 1080 * 4,
                DevicePreference: OcrDevicePreference.AcRtx5060BatteryArc));

        var requestJson = WorkerProtocol.SerializeRequest(request);
        var roundTrippedRequest = WorkerProtocol.DeserializeRequest(requestJson);
        Assert.NotNull(roundTrippedRequest);
        Assert.Equal("req-42", roundTrippedRequest.RequestId);
        Assert.Equal(WorkerCommand.RunOcr, roundTrippedRequest.Command);
        Assert.NotNull(roundTrippedRequest.OcrFrame);
        Assert.Equal(WorkerProtocol.PixelFormatBgra32, roundTrippedRequest.OcrFrame.PixelFormat);
        Assert.Equal(OcrDevicePreference.AcRtx5060BatteryArc, roundTrippedRequest.OcrFrame.DevicePreference);

        var response = new WorkerResponse(
            RequestId: "req-42",
            Success: true,
            OcrResult: new OcrDocumentResult(
                ImageWidthPx: 1920,
                ImageHeightPx: 1080,
                DeviceUsed: "RTX5060-DirectML",
                ElapsedMs: 18.4,
                Lines:
                [
                    new OcrLineResult(
                        Text: "Hello",
                        Confidence: 0.98f,
                        Bounds: new OcrNormalizedRect(0.1, 0.2, 0.3, 0.05),
                        Chars:
                        [
                            new OcrCharBox("H", new OcrNormalizedRect(0.1, 0.2, 0.06, 0.05)),
                            new OcrCharBox("e", new OcrNormalizedRect(0.16, 0.2, 0.06, 0.05))
                        ])
                ]),
            Error: null);

        using var pipeBuffer = new MemoryStream();
        await WorkerProtocol.WriteMessageAsync(pipeBuffer, WorkerProtocol.SerializeResponseToUtf8Bytes(response));
        pipeBuffer.Position = 0;

        var rawBytes = await WorkerProtocol.ReadMessageAsync(pipeBuffer);
        Assert.NotNull(rawBytes);
        var roundTrippedResponse = WorkerProtocol.DeserializeResponse(rawBytes);
        Assert.NotNull(roundTrippedResponse);
        Assert.True(roundTrippedResponse.Success);
        Assert.NotNull(roundTrippedResponse.OcrResult);
        Assert.Equal("RTX5060-DirectML", roundTrippedResponse.OcrResult.DeviceUsed);
        var line = Assert.Single(roundTrippedResponse.OcrResult.Lines);
        Assert.Equal("Hello", line.Text);
        Assert.Equal(2, line.Chars.Count);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class StubHttpMessageHandler(IReadOnlyDictionary<string, byte[]> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (!responses.TryGetValue(url, out var payload))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var content = new ByteArrayContent(payload);
            content.Headers.ContentLength = payload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class CancelingHttpMessageHandler(CancellationTokenSource cts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var stream = new CancelingStream(cts);
            var content = new StreamContent(stream);
            content.Headers.ContentLength = 8192;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class CancelingStream(CancellationTokenSource cts) : Stream
        {
            private int _calls;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 8192;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_calls++ == 0)
                {
                    buffer.Span[..Math.Min(16, buffer.Length)].Fill(0x42);
                    return ValueTask.FromResult(Math.Min(16, buffer.Length));
                }

                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(0);
            }
        }
    }
}
