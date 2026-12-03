using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EdgeSense.Core.Paths;

namespace EdgeSense.Core.Clipboard;

/// <summary>
/// Coordinates privacy filtering, deduplication, self-write anti-loopback suppression,
/// in-place text editing, and FIFO eviction for the editable clipboard history.
/// </summary>
public sealed class ClipboardCoordinator
{
    private const int MaxPreviewLength = 160;
    private static readonly TimeSpan DefaultSelfWriteWindow = TimeSpan.FromSeconds(2);
    private static readonly Regex HorizontalWhitespaceRunRegex = new(@"[ \t]+", RegexOptions.Compiled);
    private static readonly Regex AnyWhitespaceRunRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ExcessNewlinesRegex = new(@"\n{3,}", RegexOptions.Compiled);

    private readonly EdgeSensePaths _paths;
    private readonly ClipboardRepository _repo;
    private readonly Func<int> _maxUnpinnedItems;
    private readonly Func<long> _maxImageBytes;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _suppressionLock = new();
    private readonly Dictionary<string, DateTimeOffset> _suppressedHashes = new(StringComparer.OrdinalIgnoreCase);

    public ClipboardCoordinator(
        EdgeSensePaths paths,
        ClipboardRepository repo,
        Func<int> maxUnpinnedItems,
        Func<long> maxImageBytes)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(maxUnpinnedItems);
        ArgumentNullException.ThrowIfNull(maxImageBytes);

        _paths = paths;
        _repo = repo;
        _maxUnpinnedItems = maxUnpinnedItems;
        _maxImageBytes = maxImageBytes;
    }

    public void BeginSelfWriteSuppression(string contentHash, TimeSpan? window = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);

        var duration = window ?? DefaultSelfWriteWindow;
        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var expiresAt = now + duration;

        lock (_suppressionLock)
        {
            PruneExpiredSuppressionsLocked(now);
            if (_suppressedHashes.TryGetValue(contentHash, out var existingExpiry) && existingExpiry > expiresAt)
            {
                expiresAt = existingExpiry;
            }

            _suppressedHashes[contentHash] = expiresAt;
        }
    }

    public async Task<ClipboardEntry?> HandleIncomingAsync(ClipboardPayload payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(payload.Privacy);

        if (payload.Privacy.ExcludeFromMonitoring || !payload.Privacy.CanIncludeInHistory)
        {
            return null;
        }

        var normalized = NormalizePayload(payload);
        if (normalized is null)
        {
            return null;
        }

        if (IsSuppressed(normalized.ContentHash))
        {
            return null;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSuppressed(normalized.ContentHash))
            {
                return null;
            }

            var latest = await _repo.GetLatestCapturedAsync(ct).ConfigureAwait(false);
            if (latest is not null &&
                string.Equals(latest.ContentHash, normalized.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            string? imageRelativePath = null;
            long imageSizeBytes = 0;

            ClipboardEntry inserted;
            try
            {
                if (normalized.Kind == ClipboardKind.Image)
                {
                    _paths.EnsureCreated();
                    var fileName = $"{now:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}.png";
                    imageRelativePath = Path.Combine("clipboard", fileName);
                    var imageFullPath = _paths.ResolveDataRelativePath(imageRelativePath);
                    await File.WriteAllBytesAsync(imageFullPath, normalized.PngBytes!, ct).ConfigureAwait(false);
                    imageSizeBytes = normalized.PngBytes!.LongLength;
                }

                var draft = new ClipboardEntry(
                    Id: 0,
                    Kind: normalized.Kind,
                    ContentPreview: normalized.Preview,
                    TextContent: normalized.Text,
                    ImageRelativePath: imageRelativePath,
                    ImageSizeBytes: imageSizeBytes,
                    FilePaths: normalized.FilePaths,
                    IsPinned: false,
                    ContentHash: normalized.ContentHash,
                    CreatedAtUtc: now,
                    UpdatedAtUtc: now);

                inserted = await _repo.InsertAsync(draft, ct).ConfigureAwait(false);
            }
            catch
            {
                DeleteImageFileIfExists(imageRelativePath);
                throw;
            }

            var evictedImagePaths = await _repo.EvictExcessUnpinnedAsync(
                _maxUnpinnedItems(),
                _maxImageBytes(),
                ct).ConfigureAwait(false);

            foreach (var evictedPath in evictedImagePaths)
            {
                DeleteImageFileIfExists(evictedPath);
            }

            return inserted;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<ClipboardEntry?> EditTextAsync(
        long id,
        string newText,
        bool stripFormatting = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(newText);

        var finalText = stripFormatting
            ? StripFormattingPreservingNewlines(newText)
            : newText;
        var preview = BuildTextPreview(finalText);
        var contentHash = ComputeTextHash(finalText);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _repo.UpdateTextAsync(
                id,
                finalText,
                preview,
                contentHash,
                DateTimeOffset.UtcNow,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SetPinnedAsync(long id, bool pinned, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _repo.SetPinnedAsync(id, pinned, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var imageRelativePath = await _repo.DeleteAsync(id, ct).ConfigureAwait(false);
            DeleteImageFileIfExists(imageRelativePath);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<IReadOnlyList<ClipboardEntry>> ListAsync(string? query = null, CancellationToken ct = default) =>
        _repo.ListAsync(query, ct);

    private bool IsSuppressed(string contentHash)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_suppressionLock)
        {
            PruneExpiredSuppressionsLocked(now);
            return _suppressedHashes.TryGetValue(contentHash, out var expiresAt) && expiresAt > now;
        }
    }

    private void PruneExpiredSuppressionsLocked(DateTimeOffset now)
    {
        if (_suppressedHashes.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (var pair in _suppressedHashes)
        {
            if (pair.Value <= now)
            {
                expired ??= new List<string>();
                expired.Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _suppressedHashes.Remove(key);
            }
        }
    }

    private void DeleteImageFileIfExists(string? imageRelativePath)
    {
        if (string.IsNullOrWhiteSpace(imageRelativePath))
        {
            return;
        }

        try
        {
            var fullPath = _paths.ResolveDataRelativePath(imageRelativePath);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static NormalizedPayload? NormalizePayload(ClipboardPayload payload)
    {
        switch (payload.Kind)
        {
            case ClipboardKind.Text:
                if (string.IsNullOrEmpty(payload.Text))
                {
                    return null;
                }

                return new NormalizedPayload(
                    ClipboardKind.Text,
                    BuildTextPreview(payload.Text),
                    payload.Text,
                    null,
                    Array.Empty<string>(),
                    ComputeTextHash(payload.Text));

            case ClipboardKind.Image:
                if (payload.PngBytes is null || payload.PngBytes.Length == 0)
                {
                    return null;
                }

                return new NormalizedPayload(
                    ClipboardKind.Image,
                    $"[Image {payload.PngBytes.Length} bytes]",
                    null,
                    payload.PngBytes,
                    Array.Empty<string>(),
                    ComputeImageHash(payload.PngBytes));

            case ClipboardKind.FileList:
                if (payload.FilePaths is null || payload.FilePaths.Count == 0)
                {
                    return null;
                }

                var files = payload.FilePaths
                    .Where(static p => !string.IsNullOrWhiteSpace(p))
                    .ToArray();
                if (files.Length == 0)
                {
                    return null;
                }

                return new NormalizedPayload(
                    ClipboardKind.FileList,
                    BuildFileListPreview(files),
                    null,
                    null,
                    files,
                    ComputeFileListHash(files));

            default:
                throw new ArgumentOutOfRangeException(nameof(payload), payload.Kind, "Unsupported clipboard payload kind.");
        }
    }

    private static string StripFormattingPreservingNewlines(string input)
    {
        var unix = input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = unix.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim(' ', '\t');
            lines[i] = HorizontalWhitespaceRunRegex.Replace(trimmed, " ");
        }

        var joined = string.Join('\n', lines);
        return ExcessNewlinesRegex.Replace(joined, "\n\n");
    }

    private static string BuildTextPreview(string text)
    {
        var collapsed = AnyWhitespaceRunRegex.Replace(text, " ").Trim();
        if (collapsed.Length == 0)
        {
            return "[Whitespace]";
        }

        return collapsed.Length <= MaxPreviewLength
            ? collapsed
            : string.Concat(collapsed.AsSpan(0, MaxPreviewLength - 3), "...");
    }

    private static string BuildFileListPreview(IReadOnlyList<string> files)
    {
        var firstName = Path.GetFileName(files[0]);
        if (string.IsNullOrEmpty(firstName))
        {
            firstName = files[0];
        }

        var preview = files.Count == 1
            ? firstName
            : $"{firstName} (+{files.Count - 1} more)";

        return preview.Length <= MaxPreviewLength
            ? preview
            : string.Concat(preview.AsSpan(0, MaxPreviewLength - 3), "...");
    }

    private static string ComputeTextHash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes("text:" + text);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string ComputeImageHash(byte[] pngBytes)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData("image:"u8);
        hasher.AppendData(pngBytes);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static string ComputeFileListHash(IReadOnlyList<string> files)
    {
        var joined = string.Join('\0', files);
        var bytes = Encoding.UTF8.GetBytes("files:" + joined);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private sealed record NormalizedPayload(
        ClipboardKind Kind,
        string Preview,
        string? Text,
        byte[]? PngBytes,
        IReadOnlyList<string> FilePaths,
        string ContentHash);
}
