namespace EdgeSense.Core.Vault;

public enum VaultItemKind
{
    Image,
    FileRef,
    Url,
    Text
}

public sealed record VaultItem(
    long Id,
    VaultItemKind Kind,
    string Title,
    string? TextContent,
    string? StoredRelativePath,
    string? ExternalSourcePath,
    string? Url,
    string? Sha256Prefix,
    long ByteSize,
    string Tags,
    bool IsLockedCopy,
    bool IsMissing,
    DateTimeOffset CreatedAtUtc);

public sealed record DragOutDescriptor(
    VaultItemKind Kind,
    string? FilePath,
    string? TextOrUrl);

public enum VaultSearchMatchKind
{
    Keyword,
    Semantic,
    Hybrid
}

public sealed record VaultSearchHit(
    VaultItem Item,
    VaultSearchMatchKind MatchKind,
    double Score,
    double? CosineSimilarity = null);
