namespace EdgeSense.Core.Clipboard;

public enum ClipboardKind
{
    Text,
    Image,
    FileList
}

public sealed record ClipboardPrivacyFlags(
    bool ExcludeFromMonitoring,
    bool CanIncludeInHistory);

public sealed record ClipboardPayload(
    ClipboardKind Kind,
    string? Text,
    byte[]? PngBytes,
    IReadOnlyList<string>? FilePaths,
    ClipboardPrivacyFlags Privacy);

public sealed record ClipboardEntry(
    long Id,
    ClipboardKind Kind,
    string ContentPreview,
    string? TextContent,
    string? ImageRelativePath,
    long ImageSizeBytes,
    IReadOnlyList<string> FilePaths,
    bool IsPinned,
    string ContentHash,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);
