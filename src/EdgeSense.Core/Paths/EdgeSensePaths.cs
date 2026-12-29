using System.Security.Cryptography;
using System.Text;

namespace EdgeSense.Core.Paths;

/// <summary>
/// Thrown when the EdgeSense portable root marker file (<c>edgesense.root</c>) cannot be located.
/// </summary>
public sealed class RootDirectoryNotFoundException : InvalidOperationException
{
    public RootDirectoryNotFoundException()
        : base($"Could not locate '{EdgeSensePaths.RootMarkerFileName}' in any parent directory.")
    {
    }

    public RootDirectoryNotFoundException(string message)
        : base(message)
    {
    }

    public RootDirectoryNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Resolves and enforces zero-C:-drive portable directory paths anchored at <c>edgesense.root</c>.
/// </summary>
public sealed class EdgeSensePaths
{
    public const string RootMarkerFileName = "edgesense.root";

    public EdgeSensePaths(string rootDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDir);

        RootDir = NormalizePath(rootDir);
        AppDir = Path.Combine(RootDir, "app");
        DataDir = Path.Combine(RootDir, "data");
        VaultDir = Path.Combine(DataDir, "vault");
        ClipboardDir = Path.Combine(DataDir, "clipboard");
        IndexDbPath = Path.Combine(DataDir, "index", "edgesense.db");
        ModelsDir = Path.Combine(DataDir, "models");
        LlmModelsDir = Path.Combine(ModelsDir, "llm");
        AudioModelsDir = Path.Combine(ModelsDir, "audio");
        EmbeddingModelsDir = Path.Combine(ModelsDir, "embedding");
        RuntimeDir = Path.Combine(RootDir, "runtime");
        LlamaRuntimeDir = Path.Combine(RuntimeDir, "llama");
        CacheDir = Path.Combine(DataDir, "cache");
        OpenVinoCacheDir = Path.Combine(CacheDir, "openvino");
        LogsDir = Path.Combine(DataDir, "logs");
        ConfigPath = Path.Combine(DataDir, "config.json");
    }

    public string RootDir { get; }
    public string AppDir { get; }
    public string DataDir { get; }
    public string VaultDir { get; }
    public string ClipboardDir { get; }
    public string IndexDbPath { get; }
    public string ModelsDir { get; }
    public string LlmModelsDir { get; }
    public string AudioModelsDir { get; }
    public string EmbeddingModelsDir { get; }
    public string RuntimeDir { get; }
    public string LlamaRuntimeDir { get; }
    public string CacheDir { get; }
    public string OpenVinoCacheDir { get; }
    public string LogsDir { get; }
    public string ConfigPath { get; }

    /// <summary>
    /// Returns a deterministic user-local Win32 Mutex name scoped to <see cref="RootDir"/>
    /// so duplicate launches from the same portable root are prevented while isolated test roots stay independent.
    /// </summary>
    public string GetSingleInstanceMutexName()
    {
        var normalized = NormalizePath(RootDir).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var shortHex = Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        return $@"Local\EdgeSense_SingleInstance_{shortHex}";
    }

    /// <summary>
    /// Ensures all runtime data directories exist under <see cref="DataDir"/> and <see cref="RuntimeDir"/>.
    /// </summary>
    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(VaultDir);
        Directory.CreateDirectory(ClipboardDir);
        Directory.CreateDirectory(Path.GetDirectoryName(IndexDbPath)!);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(LlmModelsDir);
        Directory.CreateDirectory(AudioModelsDir);
        Directory.CreateDirectory(EmbeddingModelsDir);
        Directory.CreateDirectory(RuntimeDir);
        Directory.CreateDirectory(LlamaRuntimeDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(OpenVinoCacheDir);
        Directory.CreateDirectory(LogsDir);
    }

    /// <summary>
    /// Resolves a path relative to <see cref="DataDir"/> and rejects rooted paths, parent traversal,
    /// and sibling-prefix escapes (for example <c>..\data-evil\x</c>).
    /// </summary>
    public string ResolveDataRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException("Relative path cannot be null or whitespace.");
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException($"Rooted or absolute paths are not permitted: '{relativePath}'.");
        }

        var normalizedDataDir = EnsureTrailingSeparator(DataDir);
        var candidate = Path.GetFullPath(Path.Combine(DataDir, relativePath));
        var normalizedCandidate = EnsureTrailingSeparator(candidate);

        if (!normalizedCandidate.StartsWith(normalizedDataDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Path '{relativePath}' resolves outside DataDir '{DataDir}'.");
        }

        return candidate;
    }

    /// <summary>
    /// Walks upward from <paramref name="baseDirectory"/> (or <see cref="AppContext.BaseDirectory"/>)
    /// looking strictly for <see cref="RootMarkerFileName"/>. Fails closed when missing.
    /// </summary>
    public static string DetectRootDir(string? baseDirectory = null, string? explicitRootDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRootDir))
        {
            var explicitNormalized = NormalizePath(explicitRootDir);
            if (!File.Exists(Path.Combine(explicitNormalized, RootMarkerFileName)))
            {
                throw new RootDirectoryNotFoundException(
                    $"Explicit root directory '{explicitNormalized}' does not contain '{RootMarkerFileName}'.");
            }

            return explicitNormalized;
        }

        var startDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;

        var current = new DirectoryInfo(Path.GetFullPath(startDir));
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, RootMarkerFileName)))
            {
                return NormalizePath(current.FullName);
            }

            current = current.Parent;
        }

        throw new RootDirectoryNotFoundException(
            $"Could not locate '{RootMarkerFileName}' starting from '{startDir}'.");
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string EnsureTrailingSeparator(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
}
