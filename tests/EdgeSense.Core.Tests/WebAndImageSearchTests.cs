using System.Net;
using System.Text;
using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Search;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class WebAndImageSearchTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private (EdgeSenseConfig Config, ConfigStore Store) CreateTestConfig(
        Action<EdgeSenseConfig, ConfigStore>? configure = null)
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "search-test-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);
        var config = new EdgeSenseConfig();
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

    [Theory]
    [InlineData(WebSearchEngine.Bing, "  C# 边缘搜索 & a+b=c  ", "https://www.bing.com/search?q=C%23%20%E8%BE%B9%E7%BC%98%E6%90%9C%E7%B4%A2%20%26%20a%2Bb%3Dc")]
    [InlineData(WebSearchEngine.Google, "  C# 边缘搜索 & a+b=c  ", "https://www.google.com/search?q=C%23%20%E8%BE%B9%E7%BC%98%E6%90%9C%E7%B4%A2%20%26%20a%2Bb%3Dc")]
    [InlineData(WebSearchEngine.Baidu, "  C# 边缘搜索 & a+b=c  ", "https://www.baidu.com/s?wd=C%23%20%E8%BE%B9%E7%BC%98%E6%90%9C%E7%B4%A2%20%26%20a%2Bb%3Dc")]
    public void BuildSearchUrl_AllEngines_TrimsAndEscapesCjkAndSymbols(
        WebSearchEngine engine,
        string query,
        string expectedUrl)
    {
        var actual = WebSearchService.BuildSearchUrl(engine, query);
        Assert.Equal(expectedUrl, actual);
    }

    [Fact]
    public async Task ReverseImageSearch_BuildsDirectUrlWhenConfigured_AndFallsBackToClipboardOnError()
    {
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        const string imgbbKey = "imgbb-secret-key-abc+123";

        // 1. Missing API key -> NO HTTP call, returns homepage for all 3 engines
        var httpCalls = 0;
        var noCallHandler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            throw new InvalidOperationException("HTTP should not be called when API key is empty.");
        });
        using var noCallClient = new HttpClient(noCallHandler);

        foreach (var (engine, expectedHomepage) in new[]
        {
            (VisualSearchEngine.GoogleLens, "https://lens.google.com/"),
            (VisualSearchEngine.BingVisual, "https://www.bing.com/visualsearch"),
            (VisualSearchEngine.BaiduShitu, "https://graph.baidu.com/pc/index")
        })
        {
            var (cfg, store) = CreateTestConfig((c, _) =>
            {
                c.ImageSearchEngine = engine;
                c.EncryptedImageHostApiKey = string.Empty;
            });

            var svc = new ImageSearchService(() => cfg, store, noCallClient);
            var res = await svc.PrepareVisualSearchAsync(pngBytes);
            Assert.False(res.UsedDirectUpload);
            Assert.Equal(expectedHomepage, res.TargetUrl);
            Assert.Equal("未配置临时图床 API Key，已复制截图到剪贴板。", res.FallbackReason);
        }
        Assert.Equal(0, httpCalls);

        // 2. Configured key -> uploads base64 PNG, clamps expiration, builds direct search URL for all 3 engines
        const string uploadedUrl = "https://i.ibb.co/demo/shot.png?token=1";
        var encodedUploadedUrl = Uri.EscapeDataString(uploadedUrl);

        foreach (var (engine, rawExpiration, expectedClampedExpiration, expectedTargetUrl) in new[]
        {
            (VisualSearchEngine.GoogleLens, 10, 60, $"https://lens.google.com/uploadbyurl?url={encodedUploadedUrl}"),
            (VisualSearchEngine.BingVisual, 99_999_999, 15_552_000, $"https://www.bing.com/images/search?view=detailv2&iss=sbi&q=imgurl:{encodedUploadedUrl}"),
            (VisualSearchEngine.BaiduShitu, 0, 600, $"https://graph.baidu.com/details?isfromtusoupc=1&tn=pc&carousel=0&image={encodedUploadedUrl}")
        })
        {
            Uri? capturedUri = null;
            string? capturedBody = null;

            var uploadHandler = new StubHttpMessageHandler(async (req, ct) =>
            {
                capturedUri = req.RequestUri;
                capturedBody = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"data\":{{\"url\":\"{uploadedUrl}\"}},\"success\":true,\"status\":200}}",
                        Encoding.UTF8,
                        "application/json")
                };
            });

            using var uploadClient = new HttpClient(uploadHandler);
            var (cfg, store) = CreateTestConfig((c, s) =>
            {
                c.ImageSearchEngine = engine;
                c.ImageHostExpirationSeconds = rawExpiration;
                c.EncryptedImageHostApiKey = s.ProtectSecret(imgbbKey);
            });

            var svc = new ImageSearchService(() => cfg, store, uploadClient);
            var res = await svc.PrepareVisualSearchAsync(pngBytes);

            Assert.True(res.UsedDirectUpload);
            Assert.Null(res.FallbackReason);
            Assert.Equal(expectedTargetUrl, res.TargetUrl);
            Assert.Equal(
                $"https://api.imgbb.com/1/upload?expiration={expectedClampedExpiration}&key={Uri.EscapeDataString(imgbbKey)}",
                capturedUri?.ToString());
            Assert.Contains(Convert.ToBase64String(pngBytes), capturedBody, StringComparison.Ordinal);
        }

        // 3. HTTP 502 fallback -> returns homepage & redacted fallback reason
        var (errCfg, errStore) = CreateTestConfig((c, s) =>
        {
            c.ImageSearchEngine = VisualSearchEngine.BingVisual;
            c.EncryptedImageHostApiKey = s.ProtectSecret(imgbbKey);
        });

        var badGatewayHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent($"Upstream error for key={imgbbKey}", Encoding.UTF8, "text/plain")
            }));
        using var badGatewayClient = new HttpClient(badGatewayHandler);
        var badGatewaySvc = new ImageSearchService(() => errCfg, errStore, badGatewayClient);
        var badGatewayRes = await badGatewaySvc.PrepareVisualSearchAsync(pngBytes);

        Assert.False(badGatewayRes.UsedDirectUpload);
        Assert.Equal("https://www.bing.com/visualsearch", badGatewayRes.TargetUrl);
        Assert.NotNull(badGatewayRes.FallbackReason);
        Assert.Contains("已复制截图到剪贴板", badGatewayRes.FallbackReason, StringComparison.Ordinal);
        Assert.DoesNotContain(imgbbKey, badGatewayRes.FallbackReason, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(imgbbKey), badGatewayRes.FallbackReason, StringComparison.Ordinal);

        // 4. Exception containing raw/escaped ImgBB key -> returns homepage & redacts key
        var throwHandler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException(
                $"Request to https://api.imgbb.com/1/upload?expiration=600&key={Uri.EscapeDataString(imgbbKey)} failed (raw {imgbbKey})"));
        using var throwClient = new HttpClient(throwHandler);
        var throwSvc = new ImageSearchService(() => errCfg, errStore, throwClient);
        var throwRes = await throwSvc.PrepareVisualSearchAsync(pngBytes);

        Assert.False(throwRes.UsedDirectUpload);
        Assert.Equal("https://www.bing.com/visualsearch", throwRes.TargetUrl);
        Assert.NotNull(throwRes.FallbackReason);
        Assert.Contains("已复制截图到剪贴板", throwRes.FallbackReason, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", throwRes.FallbackReason, StringComparison.Ordinal);
        Assert.DoesNotContain(imgbbKey, throwRes.FallbackReason, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(imgbbKey), throwRes.FallbackReason, StringComparison.Ordinal);

        // 5. display_url fallback when data.url is absent
        const string displayUrl = "https://ibb.co/display/only";
        var displayUrlHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"data\":{{\"display_url\":\"{displayUrl}\"}},\"success\":true}}",
                    Encoding.UTF8,
                    "application/json")
            }));
        using var displayUrlClient = new HttpClient(displayUrlHandler);
        var displayUrlSvc = new ImageSearchService(() => errCfg, errStore, displayUrlClient);
        var displayUrlRes = await displayUrlSvc.PrepareVisualSearchAsync(pngBytes);
        Assert.True(displayUrlRes.UsedDirectUpload);
        Assert.Equal(
            $"https://www.bing.com/images/search?view=detailv2&iss=sbi&q=imgurl:{Uri.EscapeDataString(displayUrl)}",
            displayUrlRes.TargetUrl);

        // 6. Malformed JSON fallback
        var badJsonHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not valid json", Encoding.UTF8, "application/json")
            }));
        using var badJsonClient = new HttpClient(badJsonHandler);
        var badJsonSvc = new ImageSearchService(() => errCfg, errStore, badJsonClient);
        var badJsonRes = await badJsonSvc.PrepareVisualSearchAsync(pngBytes);
        Assert.False(badJsonRes.UsedDirectUpload);
        Assert.Equal("https://www.bing.com/visualsearch", badJsonRes.TargetUrl);
        Assert.Contains("已复制截图到剪贴板", badJsonRes.FallbackReason, StringComparison.Ordinal);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
