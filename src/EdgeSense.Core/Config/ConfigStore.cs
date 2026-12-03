using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Config;

/// <summary>
/// Loads and atomically saves <see cref="EdgeSenseConfig"/> inside <see cref="EdgeSensePaths.DataDir"/>,
/// protecting API secrets with Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>).
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EdgeSensePaths _paths;

    public ConfigStore(EdgeSensePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    public EdgeSenseConfig Load()
    {
        if (!File.Exists(_paths.ConfigPath))
        {
            var fresh = new EdgeSenseConfig();
            fresh.Clamp();
            return fresh;
        }

        try
        {
            var json = File.ReadAllText(_paths.ConfigPath, Encoding.UTF8);
            var config = JsonSerializer.Deserialize<EdgeSenseConfig>(json, JsonOptions);
            if (config is null)
            {
                BackupCorruptConfig();
                return new EdgeSenseConfig();
            }

            config.Clamp();
            return config;
        }
        catch (JsonException)
        {
            BackupCorruptConfig();
            return new EdgeSenseConfig();
        }
    }

    public void Save(EdgeSenseConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();

        var dataDir = Path.GetDirectoryName(_paths.ConfigPath)!;
        Directory.CreateDirectory(dataDir);

        var tempPath = Path.Combine(dataDir, $"config.json.tmp.{Guid.NewGuid():N}");
        try
        {
            var json = JsonSerializer.Serialize(config, JsonOptions);
            using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
            }

            File.Move(tempPath, _paths.ConfigPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file inside DataDir.
                }
            }
        }
    }

    public string ProtectSecret(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var protectedBytes = ProtectedData.Protect(plainBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public string UnprotectSecret(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return string.Empty;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(protectedBase64);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (FormatException)
        {
            return string.Empty;
        }
        catch (CryptographicException)
        {
            return string.Empty;
        }
    }

    private void BackupCorruptConfig()
    {
        if (!File.Exists(_paths.ConfigPath))
        {
            return;
        }

        var backupName = $"config.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.{Guid.NewGuid():N}.json";
        var backupPath = Path.Combine(_paths.DataDir, backupName);
        try
        {
            File.Move(_paths.ConfigPath, backupPath, overwrite: true);
        }
        catch (IOException)
        {
            // If backup move fails (for instance file lock), still recover cleanly in memory.
        }
    }
}
