using EdgeSense.Core.Config;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Storage;
using Xunit;

namespace EdgeSense.Core.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateTempRoot()
    {
        var root = Path.Combine(@"E:\Project\temp-builds", "cfg-test-" + Guid.NewGuid().ToString("N"));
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
    public void Defaults_MatchSpec_AndSecretsUseDpapiWithoutPlaintextOnDisk()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);

        var cfg = store.Load();
        Assert.Equal(AiMode.Hybrid, cfg.AiMode);
        Assert.Equal(120, cfg.HoverDwellMs);
        Assert.Equal(200, cfg.MaxUnpinnedClipboardItems);
        Assert.Equal(500L * 1024 * 1024, cfg.MaxClipboardImageBytes);
        Assert.Equal(90, cfg.AiWorkerIdleTimeoutSeconds);
        Assert.Equal("Win+Alt+A", cfg.ScreenshotHotkey);
        Assert.Equal("Win+Alt+S", cfg.DrawerHotkey);
        Assert.Equal(WebSearchEngine.Bing, cfg.WebSearchEngine);
        Assert.Equal(OcrDevicePreference.Auto, cfg.OcrDevicePreference);
        Assert.Equal(600, cfg.ImageHostExpirationSeconds);

        cfg.EncryptedCloudApiKey = store.ProtectSecret("sk-test-secret-12345");
        store.Save(cfg);

        var rawJson = File.ReadAllText(paths.ConfigPath);
        Assert.DoesNotContain("sk-test-secret-12345", rawJson);
        Assert.Equal("sk-test-secret-12345", store.UnprotectSecret(store.Load().EncryptedCloudApiKey));
    }

    [Fact]
    public void CorruptConfig_AndOutOfBoundsValues_RecoverSafely()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        File.WriteAllText(paths.ConfigPath, "{ invalid json !!!");

        var store = new ConfigStore(paths);
        var recovered = store.Load();
        Assert.Equal(AiMode.Hybrid, recovered.AiMode);

        recovered.HandleYRatio = 1.9;
        recovered.HoverDwellMs = -50;
        recovered.MaxUnpinnedClipboardItems = 0;
        store.Save(recovered);

        var clamped = store.Load();
        Assert.InRange(clamped.HandleYRatio, 0.05, 0.95);
        Assert.InRange(clamped.HoverDwellMs, 0, 500);
        Assert.True(clamped.MaxUnpinnedClipboardItems >= 20);
    }

    [Fact]
    public void EdgeSenseDb_InitializesWalMode_AndFts5Table()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var db = new EdgeSenseDb(paths);
        db.Initialize();

        using var conn = db.CreateConnection();
        conn.Open();
        using var modeCmd = conn.CreateCommand();
        modeCmd.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", modeCmd.ExecuteScalar()?.ToString()?.ToLowerInvariant());

        using var ftsCmd = conn.CreateCommand();
        ftsCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='vault_fts';";
        Assert.Equal("vault_fts", ftsCmd.ExecuteScalar()?.ToString());

        using var syncCmd = conn.CreateCommand();
        syncCmd.CommandText = "PRAGMA synchronous;";
        Assert.Equal(1L, syncCmd.ExecuteScalar());

        using var tempStoreCmd = conn.CreateCommand();
        tempStoreCmd.CommandText = "PRAGMA temp_store;";
        Assert.Equal(2L, tempStoreCmd.ExecuteScalar());
    }

    [Fact]
    public void AdditionalEdgeCases_CorruptBackup_NaNClamp_InvalidSecret_AndAllSchemaTables()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        paths.EnsureCreated();
        File.WriteAllText(paths.ConfigPath, "{ bad json");

        var store = new ConfigStore(paths);
        var recovered = store.Load();
        var backups = Directory.GetFiles(paths.DataDir, "config.corrupt.*.json");
        Assert.Single(backups);

        recovered.HandleYRatio = double.NaN;
        recovered.HoverDwellMs = 9999;
        recovered.ScreenshotHotkey = "   ";
        store.Save(recovered);

        var clamped = store.Load();
        Assert.InRange(clamped.HandleYRatio, 0.05, 0.95);
        Assert.Equal(500, clamped.HoverDwellMs);
        Assert.Equal("Win+Alt+A", clamped.ScreenshotHotkey);

        Assert.Equal(string.Empty, store.ProtectSecret(string.Empty));
        Assert.Equal(string.Empty, store.UnprotectSecret(string.Empty));
        Assert.Equal(string.Empty, store.UnprotectSecret("not-valid-base64!!!"));

        var db = new EdgeSenseDb(paths);
        db.Initialize();
        using var conn = db.CreateConnection();
        conn.Open();
        using var tablesCmd = conn.CreateCommand();
        tablesCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('clipboard_items', 'vault_items', 'vault_fts');";
        Assert.Equal(3L, tablesCmd.ExecuteScalar());

        using var insertFts = conn.CreateCommand();
        insertFts.CommandText = "INSERT INTO vault_fts(rowid, title, text_content, tags, url) VALUES (1, 'Invoice', 'Cloud vendor receipt', 'finance', '');";
        insertFts.ExecuteNonQuery();

        using var searchFts = conn.CreateCommand();
        searchFts.CommandText = "SELECT rowid FROM vault_fts WHERE vault_fts MATCH 'receipt';";
        Assert.Equal(1L, searchFts.ExecuteScalar());
    }

    [Fact]
    public void Phase2ConfigFields_PersistAllEnums_AndClampInvalidOrOutOfRangeValues()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);

        foreach (var devicePref in new[]
        {
            OcrDevicePreference.Auto,
            OcrDevicePreference.AcRtx5060BatteryArc,
            OcrDevicePreference.ForceRtx5060,
            OcrDevicePreference.IntelArc140T,
            OcrDevicePreference.Cpu
        })
        {
            var cfg = store.Load();
            cfg.OcrDevicePreference = devicePref;
            cfg.WebSearchEngine = WebSearchEngine.Baidu;
            cfg.ImageHostExpirationSeconds = 3600;
            store.Save(cfg);

            var loaded = store.Load();
            Assert.Equal(devicePref, loaded.OcrDevicePreference);
            Assert.Equal(WebSearchEngine.Baidu, loaded.WebSearchEngine);
            Assert.Equal(3600, loaded.ImageHostExpirationSeconds);
        }

        var googleCfg = store.Load();
        googleCfg.WebSearchEngine = WebSearchEngine.Google;
        googleCfg.ImageHostExpirationSeconds = 10;
        store.Save(googleCfg);
        var lowClamped = store.Load();
        Assert.Equal(WebSearchEngine.Google, lowClamped.WebSearchEngine);
        Assert.Equal(60, lowClamped.ImageHostExpirationSeconds);

        lowClamped.WebSearchEngine = (WebSearchEngine)999;
        lowClamped.OcrDevicePreference = (OcrDevicePreference)999;
        lowClamped.ImageHostExpirationSeconds = 99_999_999;
        store.Save(lowClamped);

        var clamped = store.Load();
        Assert.Equal(WebSearchEngine.Bing, clamped.WebSearchEngine);
        Assert.Equal(OcrDevicePreference.Auto, clamped.OcrDevicePreference);
        Assert.Equal(15_552_000, clamped.ImageHostExpirationSeconds);
    }

    [Fact]
    public void Phase3AConfigFields_DefaultsAndClamping()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);

        var defaults = store.Load();
        Assert.Equal(AiMode.Hybrid, defaults.AiMode);
        Assert.False(defaults.CloudApiEnabled);
        Assert.True(defaults.FallbackToLocalOnCloudError);
        Assert.Equal(string.Empty, defaults.LocalMmprojPath);
        Assert.True(defaults.LocalVisionEnabled);
        Assert.Equal(8192, defaults.LocalLlmContextSize);
        Assert.Equal(LocalLlmBackend.Auto, defaults.LocalLlmBackend);

        foreach (var backend in new[]
        {
            LocalLlmBackend.Auto,
            LocalLlmBackend.Cuda,
            LocalLlmBackend.Vulkan,
            LocalLlmBackend.Cpu
        })
        {
            var cfg = store.Load();
            cfg.CloudApiEnabled = true;
            cfg.FallbackToLocalOnCloudError = false;
            cfg.LocalMmprojPath = @"E:\models\mmproj.gguf";
            cfg.LocalVisionEnabled = false;
            cfg.LocalLlmContextSize = 4096;
            cfg.LocalLlmBackend = backend;
            store.Save(cfg);

            var loaded = store.Load();
            Assert.True(loaded.CloudApiEnabled);
            Assert.False(loaded.FallbackToLocalOnCloudError);
            Assert.Equal(@"E:\models\mmproj.gguf", loaded.LocalMmprojPath);
            Assert.False(loaded.LocalVisionEnabled);
            Assert.Equal(4096, loaded.LocalLlmContextSize);
            Assert.Equal(backend, loaded.LocalLlmBackend);
        }

        var lowCfg = store.Load();
        lowCfg.LocalLlmContextSize = 512;
        lowCfg.LocalLlmBackend = (LocalLlmBackend)999;
        lowCfg.LocalMmprojPath = null!;
        store.Save(lowCfg);

        var lowClamped = store.Load();
        Assert.Equal(2048, lowClamped.LocalLlmContextSize);
        Assert.Equal(LocalLlmBackend.Auto, lowClamped.LocalLlmBackend);
        Assert.Equal(string.Empty, lowClamped.LocalMmprojPath);

        lowClamped.LocalLlmContextSize = 65536;
        store.Save(lowClamped);

        var highClamped = store.Load();
        Assert.Equal(16384, highClamped.LocalLlmContextSize);
    }

    [Fact]
    public void Phase3BConfigFields_DefaultsClampingAndV1Compatibility()
    {
        var root = CreateTempRoot();
        var paths = new EdgeSensePaths(root);
        var store = new ConfigStore(paths);

        var defaults = store.Load();
        Assert.Equal(EmbeddingDevicePreference.AutoNpuFirst, defaults.EmbeddingDevicePreference);
        Assert.Equal(OcrDevicePreference.Auto, defaults.BgmDevicePreference);
        Assert.True(defaults.BgmVocalSeparationEnabled);
        Assert.Equal(8, defaults.BgmCaptureDurationSeconds);
        Assert.Equal(string.Empty, defaults.BgmAcrHost);
        Assert.Equal(string.Empty, defaults.BgmAcrAccessKey);
        Assert.True(defaults.SemanticIndexingEnabled);

        foreach (var embPref in new[]
        {
            EmbeddingDevicePreference.AutoNpuFirst,
            EmbeddingDevicePreference.IntelArc140T,
            EmbeddingDevicePreference.Cpu
        })
        {
            var cfg = store.Load();
            cfg.EmbeddingDevicePreference = embPref;
            cfg.BgmDevicePreference = OcrDevicePreference.IntelArc140T;
            cfg.BgmVocalSeparationEnabled = false;
            cfg.BgmCaptureDurationSeconds = 10;
            cfg.BgmAcrHost = "  identify-ap-southeast-1.acrcloud.com  ";
            cfg.BgmAcrAccessKey = "  acr-key-123  ";
            cfg.SemanticIndexingEnabled = false;
            store.Save(cfg);

            var loaded = store.Load();
            Assert.Equal(embPref, loaded.EmbeddingDevicePreference);
            Assert.Equal(OcrDevicePreference.IntelArc140T, loaded.BgmDevicePreference);
            Assert.False(loaded.BgmVocalSeparationEnabled);
            Assert.Equal(10, loaded.BgmCaptureDurationSeconds);
            Assert.Equal("identify-ap-southeast-1.acrcloud.com", loaded.BgmAcrHost);
            Assert.Equal("acr-key-123", loaded.BgmAcrAccessKey);
            Assert.False(loaded.SemanticIndexingEnabled);
        }

        // Clamping out-of-range values and invalid enums
        var bad = store.Load();
        bad.EmbeddingDevicePreference = (EmbeddingDevicePreference)999;
        bad.BgmDevicePreference = (OcrDevicePreference)999;
        bad.BgmCaptureDurationSeconds = 1;
        bad.BgmAcrHost = null!;
        bad.BgmAcrAccessKey = null!;
        store.Save(bad);

        var lowClamped = store.Load();
        Assert.Equal(EmbeddingDevicePreference.AutoNpuFirst, lowClamped.EmbeddingDevicePreference);
        Assert.Equal(OcrDevicePreference.Auto, lowClamped.BgmDevicePreference);
        Assert.Equal(4, lowClamped.BgmCaptureDurationSeconds);
        Assert.Equal(string.Empty, lowClamped.BgmAcrHost);
        Assert.Equal(string.Empty, lowClamped.BgmAcrAccessKey);

        lowClamped.BgmCaptureDurationSeconds = 99;
        store.Save(lowClamped);
        Assert.Equal(12, store.Load().BgmCaptureDurationSeconds);

        // V1 backward compatibility: loading legacy config.json without Phase 3B fields
        paths.EnsureCreated();
        File.WriteAllText(paths.ConfigPath, """
            {
              "AiMode": "LocalOnly",
              "HoverDwellMs": 250
            }
            """);

        var legacyLoaded = store.Load();
        Assert.Equal(AiMode.LocalOnly, legacyLoaded.AiMode);
        Assert.Equal(250, legacyLoaded.HoverDwellMs);
        Assert.Equal(EmbeddingDevicePreference.AutoNpuFirst, legacyLoaded.EmbeddingDevicePreference);
        Assert.Equal(OcrDevicePreference.Auto, legacyLoaded.BgmDevicePreference);
        Assert.True(legacyLoaded.BgmVocalSeparationEnabled);
        Assert.Equal(8, legacyLoaded.BgmCaptureDurationSeconds);
        Assert.Equal(string.Empty, legacyLoaded.BgmAcrHost);
        Assert.Equal(string.Empty, legacyLoaded.BgmAcrAccessKey);
        Assert.True(legacyLoaded.SemanticIndexingEnabled);
    }
}
